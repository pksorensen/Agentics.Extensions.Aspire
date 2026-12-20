using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Aspire.Hosting.OpenAIOrganization.Emulator;

internal sealed record SeatCall(DateTimeOffset At, Guid WorkspaceId, string UserId, string? Model, string? ClientRequestId,
    string? ConversationId, string? SessionId, string? ThreadId, int Status, long InputTokens, long OutputTokens,
    decimal WeightedTokens = 0);

internal sealed record SeatWindow(decimal Percent, int Minutes, long Reset);

internal sealed record ManagedFile(string Id, string Name, string Contents);
internal sealed record ManagedFiles([property: JsonPropertyName("enterprise_managed")] ManagedFile[] EnterpriseManaged);
internal sealed record CodexBundle(
    [property: JsonPropertyName("config_toml")] ManagedFiles ConfigToml,
    [property: JsonPropertyName("requirements_toml")] ManagedFiles RequirementsToml);

public sealed partial class OpenAIEmulatorState
{
    private sealed record SeatToken(string Fingerprint, long ExpiresAt);

    private sealed class Workspace
    {
        public OpenAISeatPlan Plan { get; set; } = new();
        public List<OpenAISeatSeed> Seats { get; init; } = [];
        public List<SeatCall> Calls { get; init; } = [];
        public Dictionary<string, SeatToken> Tokens { get; init; } = [];
        public byte[]? SigningKey { get; set; }
        public CodexBundle Bundle { get; set; } = new(new([]), new([]));
    }

    private readonly Workspace _workspace = new();
    internal OpenAISeatPlan SeatPlan => _workspace.Plan;
    internal IReadOnlyList<OpenAISeatSeed> Seats { get { lock (Gate) return _workspace.Seats.ToList(); } }
    internal IReadOnlyList<SeatCall> SeatCalls { get { lock (Gate) return _workspace.Calls.ToList(); } }
    internal int BundleFetches { get; private set; }

    internal CodexBundle? FetchBundle()
    {
        lock (Gate)
        {
            BundleFetches++;
            return SeatPlan.PlanType == "team" ? null : _workspace.Bundle;
        }
    }

    internal void SetBundle(CodexBundle bundle)
    {
        lock (Gate)
        {
            _workspace.Bundle = bundle;
            Save();
        }
    }

    internal static string? PlanProblem(OpenAISeatPlan plan)
    {
        if (plan.PlanType is not ("team" or "business" or "enterprise") || string.IsNullOrWhiteSpace(plan.WorkspaceName) ||
            plan.Primary5h <= 0 || plan.Secondary7d <= 0 || plan.ModelWeights?.Values.Any(w => w < 0) == true)
            return "Expected a named team, business or enterprise workspace, positive capacities and non-negative model weights.";
        var emails = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var ids = new HashSet<string>();
        foreach (var seat in plan.Seats ?? [])
        {
            if (SeatProblem(seat) is { } problem) return problem;
            if (!emails.Add(seat.Email) || (seat.UserId.Length > 0 && !ids.Add(seat.UserId)))
                return "Seat emails and user ids must be unique";
        }
        return null;
    }

    internal static string? SeatProblem(OpenAISeatSeed seat)
    {
        if (seat is null || !System.Net.Mail.MailAddress.TryCreate(seat.Email, out var address) ||
            address.Address != seat.Email || !address.Host.EndsWith(".test", StringComparison.OrdinalIgnoreCase))
            return "A .test email is required";
        if (string.IsNullOrWhiteSpace(seat.Name)) return "name is required";
        if (seat.UserId is null || seat.UserId.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_')))
            return "userId may contain letters, digits, hyphens and underscores";
        return null;
    }

    internal bool ConfigureWorkspace(OpenAISeatPlan plan)
    {
        lock (Gate)
        {
            if (_workspace.Seats.Count > 0) return false;
            SeedSeats(plan);
            Save();
            return true;
        }
    }

    private void SeedSeats(OpenAISeatPlan plan)
    {
        if (PlanProblem(plan) is { } problem) throw new ArgumentException(problem);
        var id = plan.WorkspaceId == default ? SeatPlan.WorkspaceId : plan.WorkspaceId;
        if (id == default) id = Guid.NewGuid();
        if (id != SeatPlan.WorkspaceId || plan.PlanType != SeatPlan.PlanType) _workspace.Tokens.Clear();
        _workspace.Plan = plan with { WorkspaceId = id, Seats = null };
        foreach (var seed in plan.Seats ?? [])
        {
            var index = _workspace.Seats.FindIndex(s => seed.UserId.Length == 0
                ? s.Email.Equals(seed.Email, StringComparison.OrdinalIgnoreCase) : s.UserId == seed.UserId);
            if (index < 0) _workspace.Seats.Add(WithUserId(seed));
            else
            {
                var old = _workspace.Seats[index];
                var updated = seed with { UserId = old.UserId };
                if (old != updated) _workspace.Tokens.Remove(old.UserId);
                _workspace.Seats[index] = updated;
            }
        }
    }

    private static OpenAISeatSeed WithUserId(OpenAISeatSeed seed) =>
        seed.UserId.Length == 0 ? seed with { UserId = NewId("user-emu-", 16) } : seed;

    internal OpenAISeatSeed? CreateSeat(OpenAISeatSeed seed)
    {
        lock (Gate)
        {
            if (_workspace.Seats.Any(s => s.UserId == seed.UserId || s.Email.Equals(seed.Email, StringComparison.OrdinalIgnoreCase))) return null;
            var seat = WithUserId(seed);
            _workspace.Seats.Add(seat);
            Save();
            return seat;
        }
    }

    // Only the issuer needs the private key. Generate it lazily for hosts that only use /v1.
    private RSA SigningKey()
    {
        var key = RSA.Create(2048);
        if (_workspace.SigningKey is { } stored) key.ImportPkcs8PrivateKey(stored, out _);
        else
        {
            _workspace.SigningKey = key.ExportPkcs8PrivateKey();
            Save();
        }
        return key;
    }

    private static string KeyId(RSA key) => Base64Url.EncodeToString(SHA256.HashData(key.ExportSubjectPublicKeyInfo()));

    internal object Jwks()
    {
        lock (Gate)
        {
            using var key = SigningKey();
            var rsa = key.ExportParameters(false);
            return new { keys = new[] { new { kty = "RSA", use = "sig", alg = "RS256", kid = KeyId(key),
                n = Base64Url.EncodeToString(rsa.Modulus!), e = Base64Url.EncodeToString(rsa.Exponent!) } } };
        }
    }

    internal object IssueToken(OpenAISeatSeed seat)
    {
        lock (Gate)
        {
            using var key = SigningKey();
            var now = Time.GetUtcNow();
            var exp = now.AddDays(31).ToUnixTimeSeconds();
            var header = Base64Url.EncodeToString(JsonSerializer.SerializeToUtf8Bytes(new { alg = "RS256", typ = "JWT", kid = KeyId(key) }));
            string Sign(string audience)
            {
                var claims = new Dictionary<string, object>
                {
                    ["iss"] = "https://auth.openai.com", ["sub"] = seat.UserId, ["aud"] = audience,
                    ["iat"] = now.ToUnixTimeSeconds(), ["exp"] = exp, ["jti"] = Guid.NewGuid(),
                    ["email"] = seat.Email, ["email_verified"] = true, ["name"] = seat.Name,
                    ["https://api.openai.com/profile"] = new { email = seat.Email, email_verified = true, name = seat.Name },
                    ["https://api.openai.com/auth"] = new
                    {
                        user_id = seat.UserId, chatgpt_user_id = seat.UserId, chatgpt_account_id = SeatPlan.WorkspaceId,
                        chatgpt_account_user_id = $"{seat.UserId}__{SeatPlan.WorkspaceId}", chatgpt_plan_type = SeatPlan.PlanType,
                        groups = Array.Empty<string>(), organizations = Array.Empty<string>(),
                    },
                };
                var input = header + "." + Base64Url.EncodeToString(JsonSerializer.SerializeToUtf8Bytes(claims));
                var signature = key.SignData(Encoding.ASCII.GetBytes(input), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
                return input + "." + Base64Url.EncodeToString(signature);
            }

            var access = Sign("https://api.openai.com/v1");
            var tokens = new { id_token = Sign("codex-emulator"), access_token = access,
                refresh_token = NewId("refresh-emu-", 32), account_id = SeatPlan.WorkspaceId };
            _workspace.Tokens[seat.UserId] = new(Fingerprint(access), exp);
            Save();
            return new { auth_mode = "chatgpt", tokens, last_refresh = now };
        }
    }

    internal bool RevokeToken(string userId)
    {
        lock (Gate)
        {
            if (!_workspace.Tokens.Remove(userId)) return false;
            Save();
            return true;
        }
    }

    // Match only the exact access token issued, never an id token or claims supplied by the caller.
    private static string Fingerprint(string token) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    internal OpenAISeatSeed? FindSeat(string token)
    {
        var fingerprint = Fingerprint(token);
        lock (Gate) return _workspace.Seats.FirstOrDefault(s => _workspace.Tokens.TryGetValue(s.UserId, out var current)
            && current.ExpiresAt > Now && current.Fingerprint == fingerprint);
    }

    // Test the attempted charge and book it under the same lock. Refusals never spend quota.
    internal (SeatWindow Primary, SeatWindow Secondary, SeatWindow? Limited) RecordSeat(SeatCall call)
    {
        lock (Gate)
        {
            var weight = call.Model is null ? 0m : SeatPlan.ModelWeights?.GetValueOrDefault(call.Model, 1m) ?? 1m;
            var charge = call.Status == 200 ? weight * (call.OutputTokens + call.InputTokens / 5m) : 0m;
            SeatWindow Window(int minutes, decimal capacity)
            {
                var used = charge;
                var oldest = call.At;
                var cutoff = call.At.AddMinutes(-minutes);
                foreach (var item in _workspace.Calls)
                {
                    if (item.UserId != call.UserId || item.WorkspaceId != call.WorkspaceId || item.At <= cutoff || item.WeightedTokens == 0) continue;
                    used += item.WeightedTokens;
                    if (item.At < oldest) oldest = item.At;
                }
                return new(decimal.Floor(100 * used / capacity), minutes, oldest.AddMinutes(minutes).ToUnixTimeSeconds());
            }

            var primary = Window(300, SeatPlan.Primary5h);
            var secondary = Window(10080, SeatPlan.Secondary7d);
            var limited = call.Status != 200 ? null : secondary.Percent >= 100 ? secondary : primary.Percent >= 100 ? primary : null;
            _workspace.Calls.Add(limited is null ? call with { WeightedTokens = charge }
                : call with { Status = 429, InputTokens = 0, OutputTokens = 0 });
            Save();
            return (primary, secondary, limited);
        }
    }
}
