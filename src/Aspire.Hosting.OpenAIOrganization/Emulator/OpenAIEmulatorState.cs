using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace Aspire.Hosting.OpenAIOrganization.Emulator;

public sealed class OpenAIServiceAccount
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Role { get; set; } = "member";
    public long CreatedAt { get; set; }
}

/// <summary>A model policy as it stood: <c>allow_list</c>, <c>deny_list</c>, or no policy (null mode: every model).</summary>
public sealed record OpenAIModelPolicy(string? Mode, List<string> Models)
{
    public static OpenAIModelPolicy None { get; } = new(null, []);

    public bool Allows(string model) => Mode switch
    {
        "allow_list" => Models.Contains(model),
        "deny_list" => !Models.Contains(model),
        _ => true,
    };
}

public sealed class OpenAIKey
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Value { get; set; } = "";
    /// <summary>Null for a user-owned project key (a seeded one).</summary>
    public string? ServiceAccountId { get; set; }
    public long CreatedAt { get; set; }
    public long? ExpiresAt { get; set; }
    public long? LastUsedAt { get; set; }
    public List<string>? Scopes { get; set; }
    /// <summary>The key's monthly hard spend limit in US cents (<c>spend_limit.threshold_amount</c>), or null.</summary>
    public long? SpendLimitCents { get; set; }
    /// <summary>What the key has cost this month, in millionths of a US dollar.</summary>
    public long SpentMicroUsd { get; set; }
    public long? DeletedAt { get; set; }
    /// <summary>The project's model policy when the key was minted. Measured: an allow-list set later did not reach a
    /// key that already existed (80 s, 20 calls), while a key minted after it was refused at once.</summary>
    public OpenAIModelPolicy PolicyAtMint { get; set; } = OpenAIModelPolicy.None;
    public bool Enforcing => SpendLimitCents is { } cents && SpentMicroUsd >= cents * 10_000;
}

public sealed class OpenAIProject
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public long CreatedAt { get; set; }
    /// <summary>When it shows in <c>GET /projects</c>: measured ~5.7 s after the create; by id at once.</summary>
    public long ListedFromMs { get; set; }
    public long? ArchivedAt { get; set; }
    public string Residency { get; set; } = "GLOBAL";
    public bool Protected { get; set; }
    public OpenAIModelPolicy Policy { get; set; } = OpenAIModelPolicy.None;
    /// <summary>model → [tokens per minute, requests per minute].</summary>
    public Dictionary<string, long[]> RateLimits { get; set; } = new(StringComparer.Ordinal);
    public Dictionary<string, OpenAIServiceAccount> ServiceAccounts { get; set; } = new(StringComparer.Ordinal);
    public Dictionary<string, OpenAIKey> Keys { get; set; } = new(StringComparer.Ordinal);
}

/// <summary>One metered request, as the usage and costs APIs report it later.</summary>
public sealed record OpenAIUsage(long At, string Api, string ProjectId, string KeyId, string Model, long Input, long Cached, long Output, long MicroUsdInput, long MicroUsdOutput);

/// <summary>A write the Admin API received for a protected project.</summary>
public sealed record OpenAIProtectedWrite(long At, string Method, string Path, string ProjectId, bool Refused);

/// <summary>What a data-plane request carried, for tests: never the key itself, only its id.</summary>
public sealed record OpenAISeenRequest(string Path, string? KeyId, string? ProjectId, string Body);

/// <summary>
/// The whole organisation, behind one lock. Persisted as <c>state.json</c> in <c>OPENAI_DATA_DIR</c> when that is set.
/// </summary>
public sealed partial class OpenAIEmulatorState
{
    private static readonly JsonSerializerOptions FileJson = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private readonly string? _file;
    private readonly ILogger? _logger;

    public OpenAIEmulatorState(OpenAIEmulatorSeed seed, TimeProvider time, string? dataDir = null, ILogger? logger = null)
    {
        Time = time;
        _logger = logger;
        Behaviour = seed.Behaviour ?? new OpenAIBehaviour();
        AdminKeys = seed.AdminKeys is { Count: > 0 } a ? [.. a] : [];
        foreach (var m in Behaviour.Models is { Count: > 0 } ms ? ms : OpenAIBehaviour.DefaultModels) Models[m.Id] = m;
        Retired = [.. Behaviour.RetiredModels ?? OpenAIBehaviour.DefaultRetiredModels];
        CreditMicroUsd = Behaviour.CreditUsd is { } credit ? (long)(credit * 1_000_000m) : null;
        ProtectedIds = new HashSet<string>(StringComparer.Ordinal);

        if (dataDir is { Length: > 0 })
        {
            Directory.CreateDirectory(dataDir);
            _file = Path.Combine(dataDir, "state.json");
            if (File.Exists(_file))
            {
                try
                {
                    var stored = JsonSerializer.Deserialize<Stored>(File.ReadAllText(_file), FileJson);
                    if (stored is not null)
                    {
                        foreach (var p in stored.Projects) Projects[p.Id] = p;
                        Usage.AddRange(stored.Usage);
                        _workspace = stored.Workspace ?? new();
                    }
                }
                catch (JsonException) { /* a broken file starts the organisation afresh */ }
            }
        }

        SeedSeats(seed.SeatPlan ?? _workspace.Plan);

        // Seeded projects are (re)applied every start: the seed is the AppHost's truth, the file only adds to it.
        foreach (var s in seed.Projects ?? [])
        {
            if (!Projects.TryGetValue(s.Id, out var project))
            {
                project = new OpenAIProject { Id = s.Id, Name = s.Name, CreatedAt = Now, Residency = s.Residency ?? "GLOBAL" };
                ResetRateLimits(project);
                Projects[s.Id] = project;
            }
            project.Protected = s.Protected;
            if (s.AllowList is { } allow) project.Policy = new OpenAIModelPolicy("allow_list", [.. allow]);
            foreach (var k in s.Keys ?? [])
            {
                var existing = project.Keys.Values.FirstOrDefault(x => x.Value == k.Value);
                if (existing is null)
                {
                    existing = new OpenAIKey { Id = NewId("key_", 16), Name = k.Name, Value = k.Value, CreatedAt = Now, PolicyAtMint = project.Policy };
                    project.Keys[existing.Id] = existing;
                }
                existing.SpendLimitCents = k.SpendLimitCents;
            }
        }
        foreach (var p in Projects.Values.Where(p => p.Protected)) ProtectedIds.Add(p.Id);
        Save();
    }

    public static OpenAIEmulatorState FromConfiguration(IConfiguration configuration, TimeProvider time, ILogger? logger)
    {
        var json = configuration[OpenAIEmulatorExtensions.SeedKey];
        var seed = string.IsNullOrWhiteSpace(json) ? new OpenAIEmulatorSeed() : JsonSerializer.Deserialize<OpenAIEmulatorSeed>(json) ?? new OpenAIEmulatorSeed();
        return new OpenAIEmulatorState(seed, time, configuration["OPENAI_DATA_DIR"], logger);
    }

    public object Gate { get; } = new();
    public TimeProvider Time { get; }
    public OpenAIBehaviour Behaviour { get; }
    public List<string> AdminKeys { get; }
    public Dictionary<string, OpenAIModelSeed> Models { get; } = new(StringComparer.Ordinal);
    public HashSet<string> Retired { get; }
    public HashSet<string> ProtectedIds { get; }
    public Dictionary<string, OpenAIProject> Projects { get; } = new(StringComparer.Ordinal);
    public List<OpenAIUsage> Usage { get; } = [];
    public List<OpenAIProtectedWrite> ProtectedWrites { get; } = [];
    public List<string> AdminCalls { get; } = [];
    public List<OpenAISeenRequest> Seen { get; } = [];
    /// <summary>Per project: the last minute's requests (ms, model, tokens), for the rate limits. Not persisted.</summary>
    public Dictionary<string, List<(long AtMs, string Model, long Tokens)>> Windows { get; } = new(StringComparer.Ordinal);
    /// <summary>Per key: the month (yyyy-MM, UTC) its spend counts for. Not persisted.</summary>
    public Dictionary<string, string> SpendMonths { get; } = new(StringComparer.Ordinal);
    /// <summary>The organisation's prepaid credit in millionths of a dollar; null = unlimited.</summary>
    public long? CreditMicroUsd { get; set; }
    public bool OutOfCredit => CreditMicroUsd is { } credit && Usage.Sum(u => u.MicroUsdInput + u.MicroUsdOutput) >= credit;

    public long Now => Time.GetUtcNow().ToUnixTimeSeconds();
    public long NowMs => Time.GetUtcNow().ToUnixTimeMilliseconds();

    public IEnumerable<(OpenAIProject Project, OpenAIKey Key)> AllKeys => Projects.Values.SelectMany(p => p.Keys.Values.Select(k => (p, k)));

    public void ResetRateLimits(OpenAIProject project)
    {
        project.RateLimits.Clear();
        foreach (var (id, model) in Models) project.RateLimits[id] = [model.TokensPerMinute, model.RequestsPerMinute];
    }

    public void LogProtectedWrite(string method, string path, string projectId, bool refused)
    {
        ProtectedWrites.Add(new OpenAIProtectedWrite(Now, method, path, projectId, refused));
        _logger?.LogWarning("Write to protected project {ProjectId}: {Method} {Path}{Refused}", projectId, method, path, refused ? " (refused)" : "");
    }

    public void Remember(OpenAISeenRequest seen)
    {
        Seen.Add(seen);
        if (Seen.Count > 200) Seen.RemoveRange(0, Seen.Count - 200);
    }

    /// <summary>Writes <c>state.json</c>; call under <see cref="Gate"/>. Usage older than the previous month is dropped.</summary>
    public void Save()
    {
        if (_file is null) return;
        var now = Time.GetUtcNow();
        var cutoff = new DateTimeOffset(now.Year, now.Month, 1, 0, 0, 0, TimeSpan.Zero).AddMonths(-1).ToUnixTimeSeconds();
        Usage.RemoveAll(u => u.At < cutoff);
        var tmp = _file + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(new Stored([.. Projects.Values], Usage, _workspace), FileJson));
        File.Move(tmp, _file, overwrite: true);
    }

    private sealed record Stored(List<OpenAIProject> Projects, List<OpenAIUsage> Usage, Workspace? Workspace = null);

    private const string Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789";

    public static string NewId(string prefix, int length) => prefix + RandomNumberGenerator.GetString(Alphabet, length);

    /// <summary>A service-account key: <c>sk-svcacct-</c> and 64 characters. Made up locally.</summary>
    public static string NewServiceAccountKey() => "sk-svcacct-" + RandomNumberGenerator.GetString(Alphabet, 64);

    /// <summary>A user-owned project key: <c>sk-proj-</c> and 64 characters. Made up locally.</summary>
    public static string NewProjectKey() => "sk-proj-" + RandomNumberGenerator.GetString(Alphabet, 64);

    /// <summary>An organisation admin key: <c>sk-admin-</c> and 64 characters. Made up locally.</summary>
    public static string NewAdminKey() => "sk-admin-" + RandomNumberGenerator.GetString(Alphabet, 64);

    /// <summary>OpenAI's masked form of a presented key: the first 8 characters, asterisks, the last 4.</summary>
    public static string Mask(string presented) => presented.Length > 12 ? presented[..8] + "*********" + presented[^4..] : "*********";
}
