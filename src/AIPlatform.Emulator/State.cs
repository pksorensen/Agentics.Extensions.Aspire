using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AIPlatform.Emulator;

public sealed class ProjectRecord
{
    public string Id { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public string Tier { get; set; } = "";
    /// <summary>username → <c>owner</c> or <c>member</c>.</summary>
    public Dictionary<string, string> Members { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, JsonNode?> RoleMapping { get; set; } = [];
    public DateTimeOffset CreatedAt { get; set; }
    /// <summary>The project's repo on the git host; null when the project has none.</summary>
    public RepoRecord? Repo { get; set; }
    /// <summary>DEMO → PROD bookkeeping (port contract P§4.3); null until something happened.</summary>
    public PipelineRecord? Pipeline { get; set; }
    /// <summary><c>extensions["agentics.project"]</c> as stored (P§4.6): department, purpose, riskLevel,
    /// humanApproval, status, blueprintId, initiativeId, suggestedPrompt, and anything else a client sent.</summary>
    public JsonObject? Attributes { get; set; }
}

/// <summary>A project may read a data product (P§4.8): from seed or an approved access request.</summary>
public sealed class DataGrantRecord
{
    public string Project { get; set; } = "";
    public string DataProduct { get; set; } = "";
    public DateTimeOffset GrantedAt { get; set; }
    public string? GrantedBy { get; set; }
}

public sealed class AccessRequestRecord
{
    public string Id { get; set; } = "";
    public string DataProduct { get; set; } = "";
    public string? Project { get; set; }
    public string Username { get; set; } = "";
    public string? Reason { get; set; }
    /// <summary><c>pending</c>, <c>approved</c> or <c>denied</c>.</summary>
    public string Status { get; set; } = "pending";
    public DateTimeOffset CreatedAt { get; set; }
    public string? DecidedBy { get; set; }
    public DateTimeOffset? DecidedAt { get; set; }
    public string? Note { get; set; }
}

/// <summary>What the platform remembers about a project's pipeline. DEMO itself is always the newest
/// commit on the branch, read from the git host; only reports and the PROD approval are stored.</summary>
public sealed class PipelineRecord
{
    public ProdApproval? Prod { get; set; }
    /// <summary>The sha a deployer last reported running on DEMO, and when.</summary>
    public string? DemoReported { get; set; }
    public DateTimeOffset? DemoReportedAt { get; set; }
    public string? ProdReported { get; set; }
    public DateTimeOffset? ProdReportedAt { get; set; }
    /// <summary>The newest commit already announced as <c>pipeline.commit</c>, so a restart, a webhook and
    /// the poll never announce it twice.</summary>
    public string? LastHead { get; set; }
}

public sealed class ProdApproval
{
    public string Commit { get; set; } = "";
    public string Message { get; set; } = "";
    public string ApprovedBy { get; set; } = "";
    public string ApprovedByUsername { get; set; } = "";
    public DateTimeOffset ApprovedOn { get; set; }
    public string? Reason { get; set; }
}

/// <summary>One line of <c>activity.jsonl</c> (port contract P§4.9): append-only, newest last.</summary>
public sealed class ActivityRecord
{
    public string Id { get; set; } = "";
    public DateTimeOffset At { get; set; }
    public string Actor { get; set; } = "";
    public string Kind { get; set; } = "";
    public string? Project { get; set; }
    public string Text { get; set; } = "";
    public string? Link { get; set; }
}

/// <summary>A project's repo. <see cref="Token"/> is the git host's per-repo token: platform state only.</summary>
public sealed class RepoRecord
{
    /// <summary><c>ready</c> or <c>pending</c> (the git host was down or refused; the reconcile loop retries).</summary>
    public string State { get; set; } = "pending";
    public string? Token { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

public sealed class AppRecord
{
    public string Project { get; set; } = "";
    public string Id { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public JsonObject? Source { get; set; }
    public string Owner { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }
}

public sealed class GrantedRole
{
    public string Model { get; set; } = "";
    public List<string> Geography { get; set; } = [];
    public string Attestation { get; set; } = "";
    public List<string> Protocols { get; set; } = [];
}

public sealed class Reason
{
    public string Code { get; set; } = "";
    public string Message { get; set; } = "";
}

public sealed class Limits
{
    public long TokensPerMinute { get; set; }
    public long TokensPerMonth { get; set; }
    /// <summary>0: none (spec §9.7 [D9.7-4]).</summary>
    public long RequestsPerMinute { get; set; }
    /// <summary>Limits that apply but that no platform component counts at the request, so their overshoot has no
    /// bound (spec §9.7 [D9.7-7]): left out of the grant's <c>limits</c> with <c>limits.unsupported</c> (§8.7 rule 6).
    /// Their values stay here, for the upstream credentials that mirror them as a backstop.</summary>
    public List<string>? Unsupported { get; set; }

    public bool Granted(string limit) => Unsupported is null || !Unsupported.Contains(limit);

    /// <summary>The grant's <c>limits</c>: every limit that is set and enforced, and nothing else.</summary>
    public JsonObject Render()
    {
        var o = new JsonObject();
        if (Granted("tokensPerMinute")) o["tokensPerMinute"] = TokensPerMinute;
        if (Granted("tokensPerMonth")) o["tokensPerMonth"] = TokensPerMonth;
        if (RequestsPerMinute > 0 && Granted("requestsPerMinute")) o["requestsPerMinute"] = RequestsPerMinute;
        return o;
    }
}

/// <summary>One (project, app, stage): the stored request and the grant computed from it.</summary>
public sealed class RegistrationRecord
{
    public string Project { get; set; } = "";
    public string App { get; set; } = "";
    public string Stage { get; set; } = "";
    public JsonObject Request { get; set; } = [];
    public string Status { get; set; } = "active";
    public List<Reason> Reasons { get; set; } = [];
    public Dictionary<string, GrantedRole> Roles { get; set; } = [];
    public Limits Limits { get; set; } = new();
    public List<string> Boundary { get; set; } = [];
    public Dictionary<string, string> Context { get; set; } = [];
    public bool Suspended { get; set; }
    public string? SuspendReason { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }

    public string Key => $"{Project}/{App}/{Stage}";
}

public sealed class CredentialRecord
{
    public string Id { get; set; } = "";
    public string Project { get; set; } = "";
    public string App { get; set; } = "";
    public string Stage { get; set; } = "";
    public string Hash { get; set; } = "";
    public string Prefix { get; set; } = "";
    public string Last4 { get; set; } = "";
    public string Holder { get; set; } = "developer";
    public string? Developer { get; set; }
    public string? Label { get; set; }
    public string State { get; set; } = "live";
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
    public DateTimeOffset? RevokedAt { get; set; }
    public DateTimeOffset? LastUsedAt { get; set; }
    /// <summary>Set once the upstream key has been deleted for a revoked or expired credential.</summary>
    public bool UpstreamRemoved { get; set; }
    /// <summary>The credential's native keys, by upstream id (<see cref="Native.NativeKeys"/>). Null when no
    /// upstream keeps keys of its own.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, NativeKeyState>? Native { get; set; }

    public string RegistrationKey => $"{Project}/{App}/{Stage}";
    public string Masked => $"{Prefix}…{Last4}";
    public bool IsLive(DateTimeOffset now) => RevokedAt is null && ExpiresAt > now;
}

/// <summary>One native key of a credential at one upstream.</summary>
public sealed class NativeKeyState
{
    /// <summary>The upstream's id for the key.</summary>
    public string KeyId { get; set; } = "";
    /// <summary>The key value, only when the upstream chose it. A derived value and a caller's own key are not stored.</summary>
    public string? Secret { get; set; }
    public bool Blocked { get; set; }
    /// <summary>The native key was deleted after the credential was revoked or expired.</summary>
    public bool Removed { get; set; }
    /// <summary>Usage already copied into the ledger, per upstream model: requests, input, output, cached input.</summary>
    public Dictionary<string, long[]>? UsageSeen { get; set; }
    /// <summary>The upstream would not issue a key (<see cref="Native.NativeKeyUnavailableException"/>): the reason,
    /// told to the caller on the data plane until a later attempt succeeds.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Unavailable { get; set; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? UnavailableAt { get; set; }
    /// <summary>When the upstream starts accepting the key (<see cref="Native.NativeKey.ReadyAt"/>); null: at once.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? ReadyAt { get; set; }
    /// <summary>The provider's own bookkeeping for this key (e.g. what earlier keys of the registration spent this
    /// period). Never a secret.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, string>? Notes { get; set; }
}

public sealed class RefreshTokenRecord
{
    public string Hash { get; set; } = "";
    public string Username { get; set; } = "";
    public string ClientId { get; set; } = "";
    public string Scope { get; set; } = "";
    public DateTimeOffset ExpiresAt { get; set; }
}

public sealed class StateDocument
{
    public int Version { get; set; } = 1;
    public List<ProjectRecord> Projects { get; set; } = [];
    public List<AppRecord> Apps { get; set; } = [];
    public List<RegistrationRecord> Registrations { get; set; } = [];
    public List<CredentialRecord> Credentials { get; set; } = [];
    public List<RefreshTokenRecord> RefreshTokens { get; set; } = [];
    public Dictionary<string, JsonArray> Deployers { get; set; } = [];
    public List<DataGrantRecord> DataGrants { get; set; } = [];
    public List<AccessRequestRecord> AccessRequests { get; set; } = [];
    /// <summary>Set once <c>seedActivity</c> was written, so it is written into a fresh state only once.</summary>
    public bool SeedActivityWritten { get; set; }

    /// <summary>username (lower case) → the last observed tool-catalog claims of that person (toolgate contract
    /// T§5.2). Only with a tool catalog wired; left out of the file otherwise.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, ObservedClaimsRecord>? PersonClaims { get; set; }

    /// <summary>upstream id → keys a native provider owns for the platform as a whole, not per credential (a pool).
    /// The values are upstream secrets: this file is the platform's own state and never served.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, List<PooledKeyRecord>>? NativePools { get; set; }

    /// <summary>upstream id → registration key (project/app/stage) → the id the upstream attributes that
    /// registration's requests to (e.g. an Anthropic user profile). Not a secret; never served to a caller.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, Dictionary<string, AttributionRecord>>? NativeAttribution { get; set; }

    /// <summary>upstream id → objects a native provider created at the upstream (projects, service accounts): its
    /// proof of ownership. A provider changes or deletes only what is recorded here (or what it can otherwise prove
    /// is its own), never what it merely finds by name. No secrets.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, List<NativeObjectRecord>>? NativeObjects { get; set; }
}

/// <summary>One registration's attribution id at one upstream (<see cref="StateDocument.NativeAttribution"/>).</summary>
public sealed class AttributionRecord
{
    /// <summary>The upstream's id, e.g. <c>uprof_…</c>.</summary>
    public string Id { get; set; } = "";
    /// <summary>The opaque reference the platform gave the upstream for the registration (no name, no email).</summary>
    public string Reference { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>One object a native provider created at an upstream (<see cref="StateDocument.NativeObjects"/>).</summary>
public sealed class NativeObjectRecord
{
    /// <summary>What it is at the upstream, e.g. <c>project</c> or <c>service_account</c>.</summary>
    public string Kind { get; set; } = "";
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    /// <summary>The object it lives in (a service account's project), when it has one.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Parent { get; set; }
    /// <summary>The provider's key mode it was made for, e.g. <c>pool</c>.</summary>
    public string Mode { get; set; } = "";
    /// <summary>The registration (project/app/stage) it was made for, when it was made for one.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Registration { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    /// <summary>Gone at the upstream (deleted, or archived where that is all the upstream allows).</summary>
    public bool Gone { get; set; }
    /// <summary>Taken over from state written before the platform recorded what it created: proof enough to manage the
    /// keys the platform's own state refers to, never enough for an irreversible change such as archiving.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool Adopted { get; set; }
}

/// <summary>One key of a provider-owned pool (<see cref="StateDocument.NativePools"/>).</summary>
public sealed class PooledKeyRecord
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Secret { get; set; } = "";
    /// <summary>The upstream object the key belongs to, when the upstream keeps keys under one (a service account).</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Account { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    /// <summary>Set when rotated out: no longer picked, deleted upstream after this time.</summary>
    public DateTimeOffset? RetireAt { get; set; }
    /// <summary>The upstream refused it for its cost cap: not picked before this time.</summary>
    public DateTimeOffset? CappedUntil { get; set; }
}

/// <summary>The configured claims of a person token the platform validated, and when (T§5.2). A developer key
/// carries these into the tool catalog; removing a person at the identity provider is not revocation.</summary>
public sealed class ObservedClaimsRecord
{
    public JsonObject Claims { get; set; } = [];
    public bool Overage { get; set; }
    public string? Subject { get; set; }
    public DateTimeOffset ObservedAt { get; set; }
}

public sealed class UsageRecord
{
    public DateTimeOffset Ts { get; set; }
    public string Project { get; set; } = "";
    public string App { get; set; } = "";
    public string Stage { get; set; } = "";
    public string? Developer { get; set; }
    public string CredentialId { get; set; } = "";
    public string PlatformModel { get; set; } = "";
    public string Geography { get; set; } = "";
    public long Requests { get; set; } = 1;
    public long InputTokens { get; set; }
    public long OutputTokens { get; set; }
    public long CachedInputTokens { get; set; }
    public bool UsageMissing { get; set; }
    /// <summary>Tokens counted against the registration's limits when they are not <see cref="InputTokens"/> plus
    /// <see cref="OutputTokens"/>: an unmetered request (<see cref="UsageMissing"/>) reports no tokens (spec §14.2:
    /// its tokens are not included), but what the platform saw of it, or its reservation, still counts toward the
    /// month (spec §9.7). Null: the reported tokens.</summary>
    public long? ChargedTokens { get; set; }

    /// <summary>What this record counts against the registration's token limits.</summary>
    public long LimitTokens => ChargedTokens ?? InputTokens + OutputTokens;

    public string RegistrationKey => $"{Project}/{App}/{Stage}";
}

/// <summary>
/// Everything the platform remembers. One lock: this is a demo-scale twin, and a single lock keeps
/// the persisted snapshot consistent. State survives restarts under <c>DataDir</c> (contracts C§3.2).
/// </summary>
public sealed class PlatformStore
{
    private static readonly JsonSerializerOptions BaseFileJson = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    /// <summary>Per store: the upstream credentials in it are sealed with this store's key (<see cref="StateSecrets"/>).</summary>
    private readonly JsonSerializerOptions FileJson;
    private static readonly JsonSerializerOptions LineJson = new(JsonSerializerDefaults.Web);

    private readonly object _gate = new();
    private readonly string _dir;
    private readonly ILogger<PlatformStore> _log;
    private readonly StateDocument _doc;
    private readonly List<UsageRecord> _usage = [];

    public PlatformStore(EmulatorConfig config, ILogger<PlatformStore> log)
    {
        _log = log;
        _dir = config.DataDir!;
        Directory.CreateDirectory(_dir);
        UpstreamSecret = LoadOrCreateSecret();
        Secrets = new StateSecrets(config.StateKey, UpstreamSecret, config.SealState);
        FileJson = Secrets.Options(BaseFileJson);
        _doc = LoadState();
        LoadUsage();
        // A state written before its secrets were sealed, or sealed under the other key: written back sealed now.
        if (Secrets.NeedsRewrite)
        {
            lock (_gate) Save();
            _log.LogInformation(config.SealState
                ? "state.json: upstream credentials re-sealed under the current key"
                : "state.json: upstream credentials written in plain ({Variable}=off)", StateSecrets.SealVariable);
        }
    }

    public StateSecrets Secrets { get; }

    public object Gate => _gate;
    public StateDocument Doc => _doc;
    public byte[] UpstreamSecret { get; }
    public string DataDir => _dir;

    private string StatePath => Path.Combine(_dir, "state.json");
    private string UsagePath => Path.Combine(_dir, "usage.jsonl");
    private string ActivityPath => Path.Combine(_dir, "activity.jsonl");

    private StateDocument LoadState()
    {
        if (!File.Exists(StatePath)) return new StateDocument();
        try
        {
            return JsonSerializer.Deserialize<StateDocument>(File.ReadAllText(StatePath), FileJson) ?? new StateDocument();
        }
        catch (JsonException e)
        {
            // Never silently drop a person's state: keep the broken file aside and start clean.
            var aside = StatePath + ".broken-" + DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            File.Move(StatePath, aside);
            _log.LogWarning("state.json could not be read ({Message}); moved to {Aside}", e.Message, aside);
            return new StateDocument();
        }
    }

    private void LoadUsage()
    {
        if (!File.Exists(UsagePath)) return;
        foreach (var line in File.ReadLines(UsagePath))
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            try
            {
                if (JsonSerializer.Deserialize<UsageRecord>(line, FileJson) is { } record) _usage.Add(record);
            }
            catch (JsonException) { /* a torn last line after a crash */ }
        }
    }

    private byte[] LoadOrCreateSecret()
    {
        var path = Path.Combine(_dir, "upstream-secret");
        if (File.Exists(path))
        {
            var bytes = File.ReadAllBytes(path);
            if (bytes.Length == 32) return bytes;
        }
        var secret = RandomNumberGenerator.GetBytes(32);
        WriteAtomic(path, secret);
        return secret;
    }

    /// <summary>Writes the snapshot with temp + rename. Call with <see cref="Gate"/> held.</summary>
    public void Save()
    {
        var json = JsonSerializer.SerializeToUtf8Bytes(_doc, FileJson);
        WriteAtomic(StatePath, json);
    }

    public static void WriteAtomic(string path, byte[] bytes)
    {
        var tmp = path + ".tmp";
        File.WriteAllBytes(tmp, bytes);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(tmp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        File.Move(tmp, path, overwrite: true);
    }

    // ---- lookups (call with Gate held) ----

    public ProjectRecord? Project(string id) => _doc.Projects.FirstOrDefault(p => p.Id == id);

    public AppRecord? App(string project, string id) => _doc.Apps.FirstOrDefault(a => a.Project == project && a.Id == id);

    public RegistrationRecord? Registration(string project, string app, string stage) =>
        _doc.Registrations.FirstOrDefault(r => r.Project == project && r.App == app && r.Stage == stage);

    public RegistrationRecord? Registration(string key) => _doc.Registrations.FirstOrDefault(r => r.Key == key);

    public CredentialRecord? CredentialByHash(string hash) => _doc.Credentials.FirstOrDefault(c => c.Hash == hash);

    public CredentialRecord? Credential(string id) => _doc.Credentials.FirstOrDefault(c => c.Id == id);

    // ---- usage ----

    public void AppendUsage(UsageRecord record)
    {
        var line = JsonSerializer.Serialize(record, LineJson) + "\n";
        lock (_gate)
        {
            _usage.Add(record);
            File.AppendAllText(UsagePath, line, Encoding.UTF8);
        }
    }

    // ---- activity ----

    /// <summary>Appends one activity line (read by <c>GET /x/agentics/activity</c>).</summary>
    public void AppendActivity(ActivityRecord record)
    {
        if (string.IsNullOrEmpty(record.Id)) record.Id = "act_" + Convert.ToHexString(RandomNumberGenerator.GetBytes(8)).ToLowerInvariant();
        var line = JsonSerializer.Serialize(record, LineJson) + "\n";
        // No BOM: every line of a .jsonl must parse on its own.
        lock (_gate) File.AppendAllText(ActivityPath, line, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
    }

    public List<ActivityRecord> ActivitySnapshot()
    {
        lock (_gate)
        {
            if (!File.Exists(ActivityPath)) return [];
            var list = new List<ActivityRecord>();
            foreach (var line in File.ReadLines(ActivityPath))
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                try
                {
                    if (JsonSerializer.Deserialize<ActivityRecord>(line, FileJson) is { } r) list.Add(r);
                }
                catch (JsonException) { /* a torn last line after a crash */ }
            }
            return list;
        }
    }

    public List<UsageRecord> UsageSnapshot()
    {
        lock (_gate) return [.. _usage];
    }

    /// <summary>Tokens a registration used this calendar month (UTC), from the ledger.</summary>
    public long MonthTokens(string registrationKey, DateTimeOffset now)
    {
        var start = Time.MonthStart(now);
        lock (_gate)
            return _usage.Where(u => u.Ts >= start && u.RegistrationKey == registrationKey).Sum(u => u.LimitTokens);
    }
}
