using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Configuration;

namespace Aspire.Hosting.AnthropicOrganization.Emulator;

/// <summary>An API key, as the emulator keeps it. The secret is kept in full: the emulator has to recognise it, and
/// nothing it guards is real.</summary>
internal sealed class AnthropicKey
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Secret { get; set; } = "";
    public string Status { get; set; } = "active";
    public string Role { get; set; } = "developer";
    public string? WorkspaceId { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? ExpiresAt { get; set; }

    /// <summary>The live API's hint: the first 14 characters, <c>...</c>, the last 4.</summary>
    [JsonIgnore] public string Hint => Secret.Length >= 18 ? Secret[..14] + "..." + Secret[^4..] : Secret;
}

/// <summary>A user profile. A deleted one is kept (flagged): the live API still accepts a deleted profile's id in
/// <c>anthropic-user-profile-id</c>, measured 2026-12-13.</summary>
internal sealed class AnthropicProfile
{
    public string Id { get; set; } = "";
    public string AccessType { get; set; } = "application";
    public string? Name { get; set; }
    public JsonObject ExternalUserDetails { get; set; } = [];
    public JsonObject Metadata { get; set; } = [];
    public string EnforcementStatus { get; set; } = "unrestricted";
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public bool Deleted { get; set; }
}

/// <summary>One served request, as the analytics endpoints aggregate it. <see cref="CostCents"/> is the list price.</summary>
internal sealed record AnthropicUsageRecord(
    DateTimeOffset At,
    string ApiKeyId,
    string WorkspaceId,
    string Model,
    string? UserProfileId,
    long UncachedInputTokens,
    long CacheReadInputTokens,
    long CacheCreation5mInputTokens,
    long OutputTokens,
    decimal CostCents);

/// <summary>A failure the next matching data-plane requests get instead of an answer (<c>POST /_emulator/faults</c>).</summary>
/// <param name="Status">HTTP status, e.g. 429, 500 or 529.</param>
/// <param name="Type">The error <c>type</c>; default from the status (<c>rate_limit_error</c>, <c>api_error</c>, <c>overloaded_error</c>, …).</param>
/// <param name="Message">The error message; default from the status.</param>
/// <param name="Path">Only requests whose path starts with this, e.g. <c>/v1/messages</c>. Null: every data-plane request.</param>
/// <param name="Model">Only requests for this model. Null: any.</param>
/// <param name="Count">How many requests fail before the fault is used up.</param>
/// <param name="RetryAfterSeconds">A <c>retry-after</c> header on the failure.</param>
public sealed record AnthropicFault(int Status = 529, string? Type = null, string? Message = null, string? Path = null, string? Model = null,
    int Count = 1, int? RetryAfterSeconds = null);

/// <summary>
/// The emulator's organisation: its API keys and admin keys, user profiles, the usage ledger the analytics endpoints
/// read, the credit balance and injected faults. Persisted to <c>{ANTHROPIC_DATA_DIR}/state.json</c> when a data
/// directory is given, in memory otherwise.
/// </summary>
internal sealed partial class AnthropicState
{
    private const string IdAlphabet = "123456789ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz";
    private static readonly JsonSerializerOptions FileJson = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private readonly object _gate = new();
    private readonly string? _file;
    private readonly TimeProvider _time;
    private Document _doc = new();
    private readonly List<AnthropicFault> _faults = [];

    private sealed class Document
    {
        public List<AnthropicKey> Keys { get; set; } = [];
        public List<AnthropicProfile> Profiles { get; set; } = [];
        public List<AnthropicUsageRecord> Ledger { get; set; } = [];
        public List<AnthropicSeatSeed> Seats { get; set; } = [];
        public Dictionary<Guid, string> SeatTokens { get; set; } = [];
        public List<SeatCall> SeatCalls { get; set; } = [];
    }

    public AnthropicState(AnthropicSeed seed, string? dataDir, TimeProvider time)
    {
        _time = time;
        Behaviour = seed.Behaviour ?? new AnthropicBehaviour();
        AdminKeys = (seed.AdminKeys ?? []).Where(k => !string.IsNullOrWhiteSpace(k)).ToHashSet(StringComparer.Ordinal);
        Models = (seed.Models is { Count: > 0 } m ? m : AnthropicCatalogDefaults.Models).ToList();
        CreditBalanceCents = Behaviour.CreditBalanceCents;
        if (!string.IsNullOrWhiteSpace(dataDir))
        {
            Directory.CreateDirectory(dataDir);
            _file = Path.Combine(dataDir, "state.json");
            if (File.Exists(_file))
            {
                try { _doc = JsonSerializer.Deserialize<Document>(File.ReadAllText(_file), FileJson) ?? new(); }
                catch (JsonException) { _doc = new(); }
            }
        }
        SeatPlan = seed.SeatPlan ?? new();
        SeedSeats(SeatPlan);
        foreach (var k in seed.Keys ?? []) SeedKey(k);
        foreach (var p in seed.Profiles ?? [])
            if (!_doc.Profiles.Any(x => !x.Deleted && (string?)x.ExternalUserDetails["reference_id"] == p.ReferenceId))
                CreateProfile(p.AccessType, null, new JsonObject { ["reference_id"] = p.ReferenceId },
                    new JsonObject((p.Metadata ?? new Dictionary<string, string>()).Select(kv => KeyValuePair.Create(kv.Key, (JsonNode?)kv.Value))));
        Save();
    }

    public static AnthropicState FromConfiguration(IConfiguration configuration, TimeProvider time)
    {
        var json = configuration[AnthropicEmulatorExtensions.SeedKey];
        var seed = string.IsNullOrWhiteSpace(json)
            ? new AnthropicSeed()
            : JsonSerializer.Deserialize<AnthropicSeed>(json) ?? throw new InvalidOperationException($"{AnthropicEmulatorExtensions.SeedKey} is invalid.");
        return new AnthropicState(seed, configuration["ANTHROPIC_DATA_DIR"], time);
    }

    public AnthropicBehaviour Behaviour { get; }
    public IReadOnlySet<string> AdminKeys { get; }
    public IReadOnlyList<AnthropicModelSeed> Models { get; }
    public long? CreditBalanceCents { get; set; }
    public DateTimeOffset Now => _time.GetUtcNow();
    public string WorkspaceOf(AnthropicKey key) => key.WorkspaceId ?? Behaviour.WorkspaceId;

    public AnthropicModelSeed? Model(string? id) => id is null ? null : Models.FirstOrDefault(m => m.Id == id);

    // ------------------------------------------------------------------ ids and keys

    public static string NewId(string prefix) => prefix + RandomNumberGenerator.GetString(IdAlphabet, 22);

    /// <summary>What every key the emulator makes begins with: the real prefix, so clients and secret scrubbers treat it
    /// as an Anthropic key, then <c>emu</c>, which no real key has, so it cannot be mistaken for one.</summary>
    public const string KeyPrefix = "sk-ant-api03-emu";

    /// <summary>The same for admin keys.</summary>
    public const string AdminKeyPrefix = "sk-ant-admin01-emu";

    /// <summary>A key in the emulator's own shape. Random at the end, so the <c>partial_key_hint</c> (first 14 and last
    /// 4 characters) tells keys apart as it does real ones.</summary>
    public static string NewKey() => KeyPrefix + RandomNumberGenerator.GetString(IdAlphabet, 64);

    /// <summary>An admin key in the emulator's own shape.</summary>
    public static string NewAdminKey() => AdminKeyPrefix + RandomNumberGenerator.GetString(IdAlphabet, 64);

    public IReadOnlyList<AnthropicKey> Keys { get { lock (_gate) return _doc.Keys.ToList(); } }

    public AnthropicKey? FindKey(string id) { lock (_gate) return _doc.Keys.FirstOrDefault(k => k.Id == id); }

    public AnthropicKey? FindKeyBySecret(string secret)
    {
        var presented = Encoding.UTF8.GetBytes(secret);
        lock (_gate) return _doc.Keys.FirstOrDefault(k => CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(k.Secret), presented));
    }

    /// <summary>A key that may serve: active and not expired.</summary>
    public bool Serves(AnthropicKey key) => key.Status == "active" && (key.ExpiresAt is null || key.ExpiresAt > Now);

    public bool IsAdminKey(string secret) => AdminKeys.Contains(secret);

    public AnthropicKey SeedKey(AnthropicKeySeed seed)
    {
        lock (_gate)
        {
            var key = _doc.Keys.FirstOrDefault(k => k.Name == seed.Name);
            if (key is null)
            {
                key = new AnthropicKey { Id = NewId("apikey_01"), Name = seed.Name, CreatedAt = Truncate(Now), Status = seed.Status };
                _doc.Keys.Add(key);
            }
            key.Secret = seed.Secret;
            key.Role = seed.Role;
            key.WorkspaceId = seed.WorkspaceId;
            key.ExpiresAt = seed.ExpiresAt;
            Save();
            return key;
        }
    }

    public void SetKey(AnthropicKey key, string? status, string? name)
    {
        lock (_gate)
        {
            if (status is not null) key.Status = status;
            if (name is not null) key.Name = name;
            Save();
        }
    }

    // ------------------------------------------------------------------ user profiles

    public IReadOnlyList<AnthropicProfile> Profiles { get { lock (_gate) return _doc.Profiles.Where(p => !p.Deleted).ToList(); } }

    public AnthropicProfile? FindProfile(string id, bool includeDeleted = false)
    {
        lock (_gate) return _doc.Profiles.FirstOrDefault(p => p.Id == id && (includeDeleted || !p.Deleted));
    }

    /// <summary>Not idempotent, as measured: the same reference id twice is two profiles.</summary>
    public AnthropicProfile CreateProfile(string accessType, string? name, JsonObject? external, JsonObject? metadata)
    {
        lock (_gate)
        {
            var now = Now;
            var profile = new AnthropicProfile
            {
                Id = NewId("uprof_01"), AccessType = accessType, Name = name,
                ExternalUserDetails = external ?? [], Metadata = metadata ?? [], CreatedAt = now, UpdatedAt = now,
            };
            _doc.Profiles.Add(profile);
            Save();
            return profile;
        }
    }

    public bool DeleteProfile(string id)
    {
        lock (_gate)
        {
            var p = _doc.Profiles.FirstOrDefault(x => x.Id == id && !x.Deleted);
            if (p is null) return false;
            p.Deleted = true;
            p.UpdatedAt = Now;
            Save();
            return true;
        }
    }

    // ------------------------------------------------------------------ usage

    public static decimal CostCents(AnthropicModelSeed model, long uncached, long cacheRead, long cacheWrite5m, long output) =>
        (uncached * model.InputUsdPerMTok + cacheRead * model.CacheReadUsdPerMTok + cacheWrite5m * model.InputUsdPerMTok * 1.25m
         + output * model.OutputUsdPerMTok) / 1_000_000m * 100m;

    public AnthropicUsageRecord Record(AnthropicKey key, AnthropicModelSeed model, string? profile, long uncached, long output,
        long cacheRead = 0, long cacheWrite5m = 0, DateTimeOffset? at = null)
    {
        var record = new AnthropicUsageRecord(at ?? Now, key.Id, WorkspaceOf(key), model.Id, profile, uncached, cacheRead, cacheWrite5m, output,
            CostCents(model, uncached, cacheRead, cacheWrite5m, output));
        lock (_gate)
        {
            _doc.Ledger.Add(record);
            Save();
        }
        return record;
    }

    public IReadOnlyList<AnthropicUsageRecord> Ledger { get { lock (_gate) return _doc.Ledger.ToList(); } }

    public decimal SpentCents { get { lock (_gate) return _doc.Ledger.Sum(r => r.CostCents); } }

    /// <summary>The organisation has spent its prepaid credit (account-wide, whatever key asks).</summary>
    public bool OutOfCredit => CreditBalanceCents is { } balance && SpentCents >= balance;

    /// <summary>The moment up to which reports include usage: now minus the reporting lag.</summary>
    public DateTimeOffset RefreshedAt => Now.AddSeconds(-Behaviour.ReportingLagSeconds);

    // ------------------------------------------------------------------ faults

    public IReadOnlyList<AnthropicFault> Faults { get { lock (_gate) return _faults.ToList(); } }
    public void AddFault(AnthropicFault fault) { lock (_gate) _faults.Add(fault); }
    public void ClearFaults() { lock (_gate) _faults.Clear(); }

    public AnthropicFault? TakeFault(string path, string? model)
    {
        lock (_gate)
        {
            var i = _faults.FindIndex(f => (f.Path is null || path.StartsWith(f.Path, StringComparison.Ordinal)) && (f.Model is null || f.Model == model));
            if (i < 0) return null;
            var fault = _faults[i];
            if (fault.Count <= 1) _faults.RemoveAt(i);
            else _faults[i] = fault with { Count = fault.Count - 1 };
            return fault;
        }
    }

    // ------------------------------------------------------------------

    public static string Iso(DateTimeOffset at) => at.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    public static DateTimeOffset Truncate(DateTimeOffset at) => new(at.Ticks - at.Ticks % TimeSpan.TicksPerSecond, at.Offset);

    private void Save()
    {
        if (_file is null) return;
        lock (_gate)
        {
            var tmp = _file + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(_doc, FileJson));
            File.Move(tmp, _file, overwrite: true);
        }
    }
}
