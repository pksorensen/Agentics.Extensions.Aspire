using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace AIPlatform.Emulator.Native;

/// <summary>
/// OpenAI (<c>https://api.openai.com/v1</c>: Chat Completions, Responses, Embeddings, Models) as an upstream, with its
/// keys managed through the organisation Admin API (<c>{baseUrl}/organization</c>, an admin key <c>sk-admin-…</c>).
/// Endpoint shapes checked against the reference on 2026-12-13:
/// https://developers.openai.com/api/reference/resources/admin/subresources/organization/subresources/projects.md and
/// …/usage.md (usage and <c>/organization/costs</c>).
/// <para>
/// <b>How upstream keys are made is a feature toggle of this provider</b> (<c>settings.upstreamKeys</c>):
/// </para>
/// <list type="bullet">
/// <item><c>shared</c> (default): one project key the operator made (<c>apiKeyVariable</c>). No admin key needed;
/// nothing is minted. With an admin key, the platform deletes the service accounts it made in an earlier mode.</item>
/// <item><c>pool</c>: <c>poolSize</c> service accounts, each with one key, in one platform project; requests are
/// spread over them, a key at its spend limit or rate limit is skipped, and the keys are rotated (mint the new one,
/// switch, delete the old one after <c>graceSeconds</c>) every <c>rotateMinutes</c> or on demand.</item>
/// <item><c>registration</c> (1:1): one service account and key per registration (project, app, stage), shared by
/// its credentials, in the platform project, with a monthly hard spend limit from <c>usdPerMillionTokens</c> × the
/// registration's monthly token limit, else <c>spendLimitUsd</c> (default 10.00). OpenAI cannot disable a key (the
/// key-update API takes scopes, expiry and spend limit only), so suspending deletes the account and its key and
/// resuming mints new ones. The last revoked credential deletes them.</item>
/// <item><c>project</c>: one OpenAI project per registration, one service account and key per credential; the
/// project's model allowlist is the grant and its per-model rate limits the registration's. See
/// <c>OpenAIProvider.Projects.cs</c>. Projects cannot be deleted, only archived: each registration leaves an archived
/// project behind when its last credential is revoked.</item>
/// </list>
/// <para>
/// <b>Flipping the toggle</b> strands nothing: every mode runs a maintenance pass (<see cref="ReconcileAsync"/>) that
/// deletes what another mode left in the platform project and revokes or clears credentials holding another mode's key,
/// and a revoke goes by the shape of the key's id, not by the current mode.
/// </para>
/// <para>
/// <b>HARD RULE: an OpenAI key never reaches a consumer.</b> Not in a mint, discovery, an error body, a log line or a
/// header. Consumers only ever hold the platform's <c>aip_</c> keys. Whether a platform may hand out upstream keys is
/// an open question for spec Draft 3 and is deliberately NOT implemented. Logs name ids and names only; error bodies
/// are scrubbed of anything key-shaped (<c>sk-…</c>, including OpenAI's own masked form) and of project and
/// organisation ids.
/// </para>
/// <para>
/// <b>Ownership.</b> OpenAI projects and service accounts carry no labels. The platform therefore records every
/// object it creates in its own state (<see cref="StateDocument.NativeObjects"/>) and names it
/// <c>{projectName}…</c> / <c>aipp-{instance}-{upstream}-…</c>, where the instance id is derived from the platform's
/// data directory. It changes or deletes a project only when it is recorded AND its name still matches (and archives
/// one only when it created it, not when it adopted it from older state), and a service account only when it is
/// recorded, carries this instance's name prefix inside a project the platform itself created (the crash between a
/// create and the save), or is named by a credential's own key reference (the platform minted that account and key). It never adopts an object by name alone, never touches users,
/// invites, admin keys or organisation settings, and in an operator's project (<c>projectId</c>) it never changes the
/// model permissions or rate limits.
/// </para>
/// <para>Config:</para>
/// <code>
/// { "id": "openai", "kind": "openai-compatible", "baseUrl": "https://api.openai.com/v1", "apiKeyVariable": "OPENAI_KEY",
///   "native": { "kind": "openai", "adminKeyVariable": "OPENAI_ADMIN_KEY",
///     "settings": { "upstreamKeys": "registration", "usdPerMillionTokens": "2.00", "projectName": "aipp-tangkraft" } } }
/// </code>
/// <para>Settings: <c>upstreamKeys</c> (<c>shared</c> | <c>pool</c> | <c>registration</c> | <c>project</c>; absent means
/// <c>project</c> with the old project prefix <c>aip</c> when there is an admin key, as before the toggle, else <c>shared</c>),
/// <c>poolSize</c> (default 2), <c>rotateMinutes</c> (0 = on demand), <c>graceSeconds</c> (60), <c>spendLimitUsd</c>
/// (per key and month; pool default none, registration default 10.00), <c>usdPerMillionTokens</c>, <c>projectId</c>
/// (an operator's existing project to mint in), <c>projectName</c> (default <c>aipp-{instance}-{upstream}</c>; in
/// <c>project</c> mode the prefix of each registration's project), <c>instance</c>, <c>residency</c>,
/// <c>reconcileSeconds</c> (300), <c>usageIntervalSeconds</c> (60), <c>projectPrefix</c> (old name of projectName).
/// <c>adminUrl</c> defaults to <c>{baseUrl}</c>; the Admin API is under its <c>/organization</c>.</para>
/// </summary>
public sealed partial class OpenAIProvider : INativeKeyProvider, INativeKeyAdmin
{
    public const string ProviderKind = "openai";

    /// <summary>The longest lifetime the key API accepts (<c>expires_in_seconds</c>, maximum 31536000).</summary>
    private const long MaxKeySeconds = 31_536_000;

    public enum KeyMode { Shared, Pool, Registration, Project }

    /// <summary>Response headers by which OpenAI names the organisation, project and its edge (spec §9.8). The built-in
    /// list also keeps <c>openai-*</c> (organisation, project) from the caller's request.</summary>
    private static readonly string[] UpstreamHeaders = ["openai-", "x-openai-", "cf-"];

    private static readonly NativeCapabilities SharedCaps = new(BearerOnly: true, UpstreamOnlyHeaderPrefixes: UpstreamHeaders);
    private static readonly NativeCapabilities SharedCleanupCaps = SharedCaps with { Maintained = true };
    private static readonly NativeCapabilities PoolCaps = SharedCaps with { ProviderPicksKey = true, Maintained = true };
    private static readonly NativeCapabilities RegistrationCaps = SharedCaps with { PerCredentialKeys = true, Limits = true, Maintained = true };
    // No Suspend: the platform then calls EnsureAsync with Blocked, which is where the key is deleted and re-minted.
    // Maintained in project mode too: that pass deletes what an earlier mode left in the platform project.
    private static readonly NativeCapabilities ProjectCaps = SharedCaps with { PerCredentialKeys = true, ModelScope = true, Limits = true, Usage = true, Maintained = true };

    private readonly IHttpClientFactory _http;
    private readonly EmulatorConfig _config;
    private readonly PlatformStore _store;
    private readonly ILogger<OpenAIProvider> _log;
    private readonly Dictionary<string, Settings> _settings = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _locks = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, (string Id, string Secret)> _registrations = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _rateLimited = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _reconciled = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _maintainFailed = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _confirmed = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _usageRead = new(StringComparer.Ordinal);
    private int _next;

    /// <summary>How long after a maintenance pass that failed the next one waits, whoever asks (see Hetzner).</summary>
    internal static TimeSpan MaintainBackoff { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>How long a key the Admin API confirmed to be active is not looked up again after a 401.</summary>
    internal static TimeSpan ConfirmedFor { get; set; } = TimeSpan.FromSeconds(60);

    public OpenAIProvider(IHttpClientFactory http, EmulatorConfig config, PlatformStore store, ILogger<OpenAIProvider> log)
    {
        (_http, _config, _store, _log) = (http, config, store, log);
        foreach (var upstream in config.Upstreams)
            if (string.Equals(upstream.Native?.Kind, ProviderKind, StringComparison.OrdinalIgnoreCase))
                _settings[upstream.Id] = Settings.Read(upstream, store);
    }

    public string Kind => ProviderKind;

    public NativeCapabilities Capabilities => SharedCaps;

    public NativeCapabilities CapabilitiesFor(UpstreamConfig upstream) => ModeOf(upstream) switch
    {
        KeyMode.Pool => PoolCaps,
        KeyMode.Registration => RegistrationCaps,
        KeyMode.Project => ProjectCaps,
        _ => _settings.TryGetValue(upstream.Id, out var s) && s.HasAdmin ? SharedCleanupCaps : SharedCaps,
    };

    /// <summary>Prompt caching at OpenAI. Without the member an organisation that is not enrolled in zero data
    /// retention caches for 24 hours, keeping the prompt's key/value tensors at the service: the platform sends
    /// <c>in_memory</c> when the caller sent nothing, and the baseline refuses <c>24h</c>. A model that only caches for
    /// 24 hours (gpt-5.5, gpt-5.5-pro) takes no <c>in_memory</c>: its requests go as sent when the model's declared
    /// geography is the EU or the US (where OpenAI keeps the cache in region) and are refused otherwise.</summary>
    public IReadOnlyList<FieldRule> RequestFields(UpstreamConfig upstream, string protocol, ModelConfig model)
    {
        if (protocol is not ("openai.chat" or "openai.responses")) return [];
        if (!CachesOnlyForADay(model.Deployment))
            return [FieldRule.Pin("prompt_cache_retention", "in_memory", "a 24-hour prompt cache keeps the prompt's key/value tensors at the model service, possibly outside the region")];
        if (model.Geography.Count > 0 && model.Geography.All(g => g.Equals("EU", StringComparison.OrdinalIgnoreCase) || g.Equals("US", StringComparison.OrdinalIgnoreCase)))
            return [FieldRule.Allow("prompt_cache_retention", "this model caches prompts for 24 hours only", "24h")];
        return [FieldRule.Refuse("model", $"{model.Id} caches every prompt at the model service for 24 hours, and its declared geography is not one where that cache stays in region", locked: true)];
    }

    private static readonly System.Text.RegularExpressions.Regex DayCacheModels =
        new(@"^gpt-5\.5(-pro)?(-[0-9]{4}-[0-9]{2}-[0-9]{2})?$", System.Text.RegularExpressions.RegexOptions.CultureInvariant | System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    internal static bool CachesOnlyForADay(string deployment) => DayCacheModels.IsMatch(deployment);

    public KeyMode ModeOf(UpstreamConfig upstream) => _settings.TryGetValue(upstream.Id, out var s) ? s.Mode : KeyMode.Shared;

    /// <summary>The settings of one upstream, read and checked once at start.</summary>
    internal sealed record Settings(KeyMode Mode, int PoolSize, TimeSpan Rotate, TimeSpan Grace, long? PoolSpendCents, long RegistrationSpendCents,
        decimal? UsdPerMillionTokens, string Instance, string? ProjectId, string ProjectName, string? Residency, TimeSpan Reconcile, int UsageInterval,
        string AdminUrl, bool HasAdmin)
    {
        /// <summary>Every service account this instance makes for this upstream starts with this.</summary>
        public string Prefix(UpstreamConfig upstream) => $"aipp-{Instance}-{Safe(upstream.Id)}-";

        public static Settings Read(UpstreamConfig upstream, PlatformStore store)
        {
            var native = upstream.Native!;
            var s = native.Settings;
            string? Get(string name) => s.GetValueOrDefault(name) is { Length: > 0 } v ? v.Trim() : null;
            int Int(string name, int fallback, int min)
            {
                if (Get(name) is not { } raw) return fallback;
                if (!int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) || n < min)
                    throw new InvalidOperationException($"Upstream '{upstream.Id}': native.settings.{name} must be a whole number ≥ {min}.");
                return n;
            }
            decimal? Money(string name)
            {
                if (Get(name) is not { } raw) return null;
                if (!decimal.TryParse(raw, NumberStyles.Number, CultureInfo.InvariantCulture, out var d) || d <= 0)
                    throw new InvalidOperationException($"Upstream '{upstream.Id}': native.settings.{name} must be a positive amount in USD like 10.00.");
                return d;
            }
            // Without upstreamKeys, an admin key means what it meant before the toggle existed (WithOpenAIProjects up
            // to this version wrote no mode): a project per registration, named "aip:{project}/{app}/{stage}".
            var legacy = Get("upstreamKeys") is null && !string.IsNullOrEmpty(native.AdminKey);
            var mode = (Get("upstreamKeys") ?? (legacy ? "project" : "shared")).ToLowerInvariant() switch
            {
                "shared" => KeyMode.Shared,
                "pool" => KeyMode.Pool,
                "registration" or "per-registration" or "1:1" => KeyMode.Registration,
                "project" or "project-per-registration" => KeyMode.Project,
                var other => throw new InvalidOperationException($"Upstream '{upstream.Id}': native.settings.upstreamKeys '{other}'. Use shared, pool, registration or project."),
            };
            if (native.IsCaller)
                throw new InvalidOperationException($"Upstream '{upstream.Id}': OpenAI chooses its key values, so native.keys cannot be 'caller'.");
            if (mode != KeyMode.Shared && string.IsNullOrEmpty(native.AdminKey))
                throw new InvalidOperationException(
                    $"Upstream '{upstream.Id}': upstreamKeys '{Get("upstreamKeys")}' mints OpenAI keys and needs an admin key in {native.AdminKeyVariable ?? "native.adminKeyVariable"}.");
            if (mode == KeyMode.Shared && string.IsNullOrEmpty(upstream.ApiKeyVariable))
                throw new InvalidOperationException($"Upstream '{upstream.Id}': upstreamKeys 'shared' needs the OpenAI project key in apiKeyVariable.");
            var projectId = Get("projectId");
            if (projectId is not null && mode == KeyMode.Project)
                throw new InvalidOperationException($"Upstream '{upstream.Id}': upstreamKeys 'project' makes a project per registration and cannot use projectId.");
            if (projectId is not null && !projectId.StartsWith("proj_", StringComparison.Ordinal))
                throw new InvalidOperationException($"Upstream '{upstream.Id}': native.settings.projectId '{projectId}' is not an OpenAI project id (proj_…).");
            var instance = Get("instance") is { } i ? Safe(i)
                : Convert.ToHexStringLower(HMACSHA256.HashData(store.UpstreamSecret, Encoding.UTF8.GetBytes("openai-instance")))[..10];
            var projectName = Get("projectName") ?? Get("projectPrefix") ?? (legacy ? "aip" : $"aipp-{instance}-{Safe(upstream.Id)}");
            var adminUrl = (native.AdminUrl ?? upstream.BaseUrl).TrimEnd('/') + "/organization";
            return new Settings(mode, Int("poolSize", 2, 1), TimeSpan.FromMinutes(Int("rotateMinutes", 0, 0)), TimeSpan.FromSeconds(Int("graceSeconds", 60, 0)),
                Money("spendLimitUsd") is { } pool ? Cents(pool) : null, Cents(Money("spendLimitUsd") ?? 10.00m), Money("usdPerMillionTokens"),
                instance, projectId, projectName, Get("residency"), TimeSpan.FromSeconds(Int("reconcileSeconds", 300, 0)), Int("usageIntervalSeconds", 60, 0),
                adminUrl, !string.IsNullOrEmpty(native.AdminKey));
        }
    }

    private Settings S(UpstreamConfig upstream) => _settings[upstream.Id];

    // =============================================================================================
    // the per-credential seam: registration mode here, project mode in OpenAIProvider.Projects.cs
    // =============================================================================================

    public Task<NativeKey> EnsureAsync(NativeKeyRequest request, CancellationToken ct) => ModeOf(request.Upstream) switch
    {
        KeyMode.Registration => EnsureRegistrationAsync(request, ct),
        KeyMode.Project => EnsureProjectAsync(request, ct),
        _ => Task.FromResult(new NativeKey("", request.Upstream.ApiKey ?? "")),   // never called: no per-credential keys
    };

    public Task SuspendAsync(NativeKeyRef key, CancellationToken ct) => throw new NotSupportedException("OpenAI cannot disable a key; the platform re-scopes with Blocked instead.");
    public Task ResumeAsync(NativeKeyRef key, CancellationToken ct) => throw new NotSupportedException("OpenAI cannot enable a key; the platform re-scopes instead.");

    /// <summary>By the shape of the key's id, not by the current mode: a credential minted before the toggle was
    /// flipped still holds the other mode's key, and that key must still go.</summary>
    public Task RevokeAsync(NativeKeyRef key, CancellationToken ct) =>
        NativeId.Parse(key.KeyId) is not null ? RevokeProjectAsync(key, ct)
        : RefOf(key.KeyId) is not null ? RevokeRegistrationAsync(key, ct)
        : Task.CompletedTask;

    /// <summary>Only in project mode, where a key belongs to one credential; a registration key is shared by its
    /// credentials and would be counted once per credential. See <see cref="ReportAsync"/>.</summary>
    public Task<IReadOnlyList<NativeUsage>?> UsageAsync(NativeKeyRef key, DateTimeOffset since, CancellationToken ct) =>
        ModeOf(key.Upstream) == KeyMode.Project ? ProjectUsageAsync(key, since, ct) : Task.FromResult<IReadOnlyList<NativeUsage>?>(null);

    private async Task<NativeKey> EnsureRegistrationAsync(NativeKeyRequest request, CancellationToken ct)
    {
        var upstream = request.Upstream;
        var registration = $"{request.Project}/{request.App}/{request.Stage}";
        var slot = upstream.Id + "\n" + registration;
        var gate = _locks.GetOrAdd(slot, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            var current = Current(upstream, registration, request);
            if (request.Blocked)
            {
                // Suspended or not approved (spec §8.10): OpenAI cannot disable a key, so the account and its key go;
                // resume mints new ones. The platform refuses the registration itself anyway.
                if (current is { } gone && RefOf(gone.Id) is { } old)
                {
                    await DeleteAccountAsync(upstream, old.Account, old.Key, ct);
                    _log.LogInformation("OpenAI {Upstream}: deleted service account {Account} of suspended {Registration}", upstream.Id, old.Account, registration);
                }
                _registrations.TryRemove(slot, out _);
                return new NativeKey("", "");
            }
            var cents = SpendFor(upstream, request);
            if (current is { } known && RefOf(known.Id) is { } id)
            {
                var key = await GetKeyAsync(upstream, await PlatformProjectAsync(upstream, false, ct) ?? "", id.Key, ct);
                if (key is not null && (string?)key["status"] is null or "active" && Owned(upstream, "service_account", id.Account) is not null)
                {
                    if (SpendOf(key) != cents) await UpdateSpendAsync(upstream, id.Key, cents, ct);
                    _registrations[slot] = known;
                    return new NativeKey(known.Id, known.Secret);
                }
                _log.LogInformation("OpenAI {Upstream}: the key of {Registration} is gone or inactive; minting a new one", upstream.Id, registration);
                _registrations.TryRemove(slot, out _);
                if (Owned(upstream, "service_account", id.Account) is not null) await DeleteAccountAsync(upstream, id.Account, id.Key, ct);
            }
            var project = await PlatformProjectAsync(upstream, true, ct) ?? throw new HttpRequestException("OpenAI: no platform project.");
            var name = S(upstream).Prefix(upstream) + "reg-" + Safe(registration.Replace('/', '.'));
            var (account, keyId, value) = await CreateAccountAsync(upstream, project, name, "registration", registration, cents, ct);
            var native = (Id: $"{account}/{keyId}", Secret: value);
            _registrations[slot] = native;
            _log.LogInformation("OpenAI {Upstream}: service account {Account} with key {Key} for {Registration}, spend limit {Cents} US cents a month",
                upstream.Id, account, keyId, registration, cents);
            return new NativeKey(native.Id, native.Secret);
        }
        finally { gate.Release(); }
    }

    /// <summary>The registration's key as the platform knows it: from memory, a sibling credential, or the asking one.</summary>
    private (string Id, string Secret)? Current(UpstreamConfig upstream, string registration, NativeKeyRequest request)
    {
        if (_registrations.TryGetValue(upstream.Id + "\n" + registration, out var cached)) return cached;
        var now = DateTimeOffset.UtcNow;
        lock (_store.Gate)
            foreach (var c in _store.Doc.Credentials)
            {
                if (c.RegistrationKey != registration || !c.IsLive(now)) continue;
                if (c.Native?.GetValueOrDefault(upstream.Id) is { KeyId.Length: > 0, Secret.Length: > 0, Removed: false } s) return (s.KeyId, s.Secret!);
            }
        return request.KeyId is { Length: > 0 } id && request.Key.StartsWith("sk-", StringComparison.Ordinal) ? (id, request.Key) : null;
    }

    /// <summary>A registration key's id: <c>{service account}/{key}</c>.</summary>
    private static (string Account, string Key)? RefOf(string? id) =>
        id?.Split('/') is [{ Length: > 0 } account, { Length: > 0 } key] ? (account, key) : null;

    /// <summary>The monthly hard spend limit in US cents (OpenAI's unit) for one registration key.</summary>
    private long SpendFor(UpstreamConfig upstream, NativeKeyRequest request)
    {
        var s = S(upstream);
        if (s.UsdPerMillionTokens is { } rate && request.TokensPerMonth > 0) return Cents(request.TokensPerMonth / 1_000_000m * rate);
        return s.RegistrationSpendCents;
    }

    public async Task<bool> ShouldRepairAsync(UpstreamConfig upstream, string? keyId, CancellationToken ct)
    {
        var mode = ModeOf(upstream);
        if (mode == KeyMode.Project) return true;
        if (mode != KeyMode.Registration || RefOf(keyId) is not { } id) return true;
        var now = DateTimeOffset.UtcNow;
        if (_confirmed.TryGetValue(id.Key, out var at) && now - at < ConfirmedFor) return false;
        JsonObject? key;
        try { key = await GetKeyAsync(upstream, await PlatformProjectAsync(upstream, false, ct) ?? "", id.Key, ct); }
        catch (HttpRequestException e)
        {
            _log.LogWarning("OpenAI {Upstream}: could not read key {Key} after a 401: {Message}", upstream.Id, id.Key, e.Message);
            return false;
        }
        if (key is null || (string?)key["status"] is "inactive") return true;
        _confirmed[id.Key] = now;
        return false;
    }

    private async Task RevokeRegistrationAsync(NativeKeyRef key, CancellationToken ct)
    {
        var upstream = key.Upstream;
        if (RefOf(key.KeyId) is not { } id) return;
        string? registration;
        lock (_store.Gate) registration = _store.Doc.Credentials.FirstOrDefault(c => c.Id == key.CredentialId)?.RegistrationKey;
        if (registration is null) return;
        var slot = upstream.Id + "\n" + registration;
        var gate = _locks.GetOrAdd(slot, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            var now = DateTimeOffset.UtcNow;
            bool shared;
            lock (_store.Gate)
                shared = _store.Doc.Credentials.Any(c => c.Id != key.CredentialId && c.RegistrationKey == registration && c.IsLive(now)
                    && c.Native?.GetValueOrDefault(upstream.Id) is { Removed: false } s && s.KeyId == key.KeyId);
            if (shared) return;
            await DeleteAccountAsync(upstream, id.Account, id.Key, ct);
            _registrations.TryRemove(slot, out _);
            _log.LogInformation("OpenAI {Upstream}: deleted service account {Account}; {Registration} has no live credential left", upstream.Id, id.Account, registration);
        }
        finally { gate.Release(); }
    }

    // =============================================================================================
    // pool mode
    // =============================================================================================

    private List<PooledKeyRecord> Pool(UpstreamConfig upstream)
    {
        var pools = _store.Doc.NativePools ??= new(StringComparer.Ordinal);
        return pools.TryGetValue(upstream.Id, out var list) ? list : pools[upstream.Id] = [];
    }

    public string? PickKey(UpstreamConfig upstream, CredentialRecord credential)
    {
        if (ModeOf(upstream) != KeyMode.Pool) return upstream.ApiKey;
        var now = DateTimeOffset.UtcNow;
        lock (_store.Gate)
        {
            var members = Pool(upstream).Where(k => k.RetireAt is null && k.Secret.Length > 0).ToList();
            if (members.Count == 0) return null;
            var open = members.Where(k => (k.CappedUntil is null || k.CappedUntil <= now)
                && !(_rateLimited.TryGetValue(k.Id, out var until) && until > now)).ToList();
            // Every member capped or limited: present one anyway, so the caller gets OpenAI's own verdict.
            var from = open.Count > 0 ? open : members;
            return from[(int)((uint)Interlocked.Increment(ref _next) % (uint)from.Count)].Secret;
        }
    }

    public async Task<bool> KeyRefusedAsync(UpstreamConfig upstream, string key, UpstreamRefusal refusal, CancellationToken ct)
    {
        if (ModeOf(upstream) != KeyMode.Pool) return false;
        PooledKeyRecord? record;
        var now = DateTimeOffset.UtcNow;
        lock (_store.Gate) record = Pool(upstream).FirstOrDefault(k => k.Secret == key);
        if (record is null) return false;
        switch (refusal.Kind)
        {
            case UpstreamRefusalKind.ModelNotServed:
                return false;   // the key is fine; another key would get the same answer
            case UpstreamRefusalKind.CostCap:
                if (record.CappedUntil is { } parked && parked > now) break;
                // Parked for the month only when OpenAI says the key's own spend limit is enforcing: a 429
                // insufficient_quota can also mean the organisation itself is out of credit, where no key helps.
                JsonObject? capped = null;
                try { capped = await GetKeyAsync(upstream, await PlatformProjectAsync(upstream, false, ct) ?? "", record.Id, ct); }
                catch (HttpRequestException e) { _log.LogWarning("OpenAI {Upstream}: could not read pool key {Key}: {Message}", upstream.Id, record.Id, e.Message); }
                if (capped is not null && Enforcing(capped))
                {
                    lock (_store.Gate) { record.CappedUntil = now.AddSeconds(UpstreamExchange.SecondsToMonthEnd(now)); _store.Save(); }
                    _log.LogWarning("OpenAI {Upstream}: pool key {Key} reached its spend limit; skipped until the month ends or the limit is raised", upstream.Id, record.Id);
                }
                else
                {
                    _rateLimited[record.Id] = now.AddSeconds(refusal.RetryAfterSeconds ?? 60);
                    _log.LogInformation("OpenAI {Upstream}: pool key {Key} got a quota 429 but its spend limit is not enforcing; skipped for a while", upstream.Id, record.Id);
                }
                break;
            case UpstreamRefusalKind.RateLimit:
                _rateLimited[record.Id] = now.AddSeconds(refusal.RetryAfterSeconds ?? 60);
                break;
            case UpstreamRefusalKind.KeyRejected:
                if (_confirmed.TryGetValue(record.Id, out var seen) && now - seen < ConfirmedFor) return false;
                JsonObject? found;
                try { found = await GetKeyAsync(upstream, await PlatformProjectAsync(upstream, false, ct) ?? "", record.Id, ct); }
                catch (HttpRequestException e)
                {
                    _log.LogWarning("OpenAI {Upstream}: could not read pool key {Key} after a 401: {Message}", upstream.Id, record.Id, e.Message);
                    return false;
                }
                if (found is not null && (string?)found["status"] is null or "active") { _confirmed[record.Id] = now; return false; }
                _log.LogWarning("OpenAI {Upstream}: pool key {Key} was deleted or disabled outside the platform; replacing it", upstream.Id, record.Id);
                lock (_store.Gate) { Pool(upstream).Remove(record); _store.Save(); }
                if (record.Account is { } account && Owned(upstream, "service_account", account) is not null)
                    try { await DeleteAccountAsync(upstream, account, record.Id, ct); }
                    catch (HttpRequestException e) { _log.LogWarning("OpenAI {Upstream}: could not delete service account {Account}: {Message}", upstream.Id, account, e.Message); }
                await MaintainAsync(upstream, ct);
                break;
        }
        lock (_store.Gate)
            return Pool(upstream).Any(k => k.RetireAt is null && k.Id != record.Id && (k.CappedUntil is null || k.CappedUntil <= now)
                && !(_rateLimited.TryGetValue(k.Id, out var until) && until > now));
    }

    // =============================================================================================
    // maintenance: platform project, model allowlist, reconcile, top up, rotate, retire
    // =============================================================================================

    public async Task MaintainAsync(UpstreamConfig upstream, CancellationToken ct)
    {
        var mode = ModeOf(upstream);
        var s = S(upstream);
        if (mode == KeyMode.Shared && !s.HasAdmin) return;
        var gate = _locks.GetOrAdd(upstream.Id + "\n#maintain", _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            var now = DateTimeOffset.UtcNow;
            if (_maintainFailed.TryGetValue(upstream.Id, out var failed) && now - failed < MaintainBackoff) return;
            var healthy = false;
            try
            {
                var due = !_reconciled.TryGetValue(upstream.Id, out var last) || now - last >= s.Reconcile;
                if (due) await ReconcileAsync(upstream, mode, ct);
                if (mode != KeyMode.Pool)
                {
                    healthy = true;
                    return;
                }
                await RetireAsync(upstream, now, ct);
                TrimSurplus(upstream, now);
                if (s.Rotate > TimeSpan.Zero)
                {
                    PooledKeyRecord? oldest;
                    lock (_store.Gate) oldest = Pool(upstream).Where(k => k.RetireAt is null).OrderBy(k => k.CreatedAt).FirstOrDefault();
                    if (oldest is not null && now - oldest.CreatedAt >= s.Rotate) await RotateOneAsync(upstream, oldest, ct);
                }
                healthy = await TopUpAsync(upstream, ct);
            }
            finally
            {
                if (healthy) _maintainFailed.TryRemove(upstream.Id, out _);
                else _maintainFailed[upstream.Id] = DateTimeOffset.UtcNow;
            }
        }
        finally { gate.Release(); }
    }

    private void TrimSurplus(UpstreamConfig upstream, DateTimeOffset now)
    {
        var s = S(upstream);
        List<string> trimmed;
        lock (_store.Gate)
        {
            var live = Pool(upstream).Where(k => k.RetireAt is null).OrderBy(k => k.CreatedAt).ToList();
            var surplus = live.Take(Math.Max(0, live.Count - s.PoolSize)).ToList();
            if (surplus.Count == 0) return;
            foreach (var k in surplus) k.RetireAt = now + s.Grace;
            _store.Save();
            trimmed = surplus.Select(k => k.Id).ToList();
        }
        _log.LogInformation("OpenAI {Upstream}: {Count} pool key(s) beyond poolSize {Size} retired: {Ids}", upstream.Id, trimmed.Count, s.PoolSize, string.Join(", ", trimmed));
    }

    /// <summary>Rotates every pool member now, one at a time: mint the new one, switch to it, retire the old one for
    /// <c>graceSeconds</c>. Returns how many were rotated. Not for <c>shared</c>: that key is the operator's.</summary>
    public async Task<int> RotateAsync(UpstreamConfig upstream, CancellationToken ct)
    {
        if (ModeOf(upstream) != KeyMode.Pool) return 0;
        var gate = _locks.GetOrAdd(upstream.Id + "\n#maintain", _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            List<PooledKeyRecord> members;
            lock (_store.Gate) members = Pool(upstream).Where(k => k.RetireAt is null).ToList();
            var rotated = 0;
            foreach (var member in members)
            {
                if (!await RotateOneAsync(upstream, member, ct)) break;
                rotated++;
            }
            await TopUpAsync(upstream, ct);
            return rotated;
        }
        finally { gate.Release(); }
    }

    private async Task<bool> RotateOneAsync(UpstreamConfig upstream, PooledKeyRecord old, CancellationToken ct)
    {
        // n+1 keys for a moment: the new one first, so there is never a request without a working key.
        var fresh = await MintPoolMemberAsync(upstream, ct);
        if (fresh is null) return false;
        lock (_store.Gate) { old.RetireAt = DateTimeOffset.UtcNow + S(upstream).Grace; _store.Save(); }
        _log.LogInformation("OpenAI {Upstream}: rotated pool key {Old} → {New}; {Old} is deleted after the grace period", upstream.Id, old.Id, fresh.Id, old.Id);
        return true;
    }

    private async Task RetireAsync(UpstreamConfig upstream, DateTimeOffset now, CancellationToken ct)
    {
        List<PooledKeyRecord> retired;
        lock (_store.Gate) retired = Pool(upstream).Where(k => k.RetireAt is { } at && at <= now).ToList();
        foreach (var r in retired)
        {
            if (r.Account is { } account) await DeleteAccountAsync(upstream, account, r.Id, ct);
            lock (_store.Gate) { Pool(upstream).Remove(r); _store.Save(); }
            _log.LogInformation("OpenAI {Upstream}: deleted retired pool key {Key} and its service account", upstream.Id, r.Id);
        }
    }

    private async Task<bool> TopUpAsync(UpstreamConfig upstream, CancellationToken ct)
    {
        while (true)
        {
            int members;
            lock (_store.Gate) members = Pool(upstream).Count(k => k.RetireAt is null);
            if (members >= S(upstream).PoolSize) return true;
            if (await MintPoolMemberAsync(upstream, ct) is null) return false;
        }
    }

    private async Task<PooledKeyRecord?> MintPoolMemberAsync(UpstreamConfig upstream, CancellationToken ct)
    {
        try
        {
            var project = await PlatformProjectAsync(upstream, true, ct) ?? throw new HttpRequestException("OpenAI: no platform project.");
            var name = NameFor(upstream, "pool");
            var (account, keyId, value) = await CreateAccountAsync(upstream, project, name, "pool", null, S(upstream).PoolSpendCents, ct);
            var record = new PooledKeyRecord { Id = keyId, Name = name, Secret = value, Account = account, CreatedAt = DateTimeOffset.UtcNow };
            lock (_store.Gate) { Pool(upstream).Add(record); _store.Save(); }
            _log.LogInformation("OpenAI {Upstream}: minted pool key {Key} (service account {Account})", upstream.Id, keyId, account);
            return record;
        }
        catch (NativeKeyUnavailableException e)
        {
            _log.LogWarning("OpenAI {Upstream}: no pool key could be minted: {Message}", upstream.Id, e.Message);
            return null;
        }
    }

    /// <summary>
    /// The service accounts this instance made in the platform project, against what the current mode uses: pool
    /// members whose key the platform holds (pool), registration accounts a credential refers to (registration),
    /// none (shared, project). The rest of its own goes, including everything from another mode, so flipping the
    /// toggle strands nothing. An account counts as its own when it is recorded in the platform's state, or, in a
    /// project the platform created, when it carries this instance's prefix (a crash between create and save). An
    /// account recorded for another mode goes at once; any other account younger than two minutes may be a mint in
    /// flight and is left for a pass that runs as soon as it is two minutes old. Then every credential holding a key
    /// of another mode: a project-mode key is revoked (key, account, and the project when it was the last), and the
    /// credential's state is cleared so the current mode mints afresh. Also sets the model allowlist of a project the
    /// platform owns to the catalogue (pool and registration).
    /// </summary>
    private async Task ReconcileAsync(UpstreamConfig upstream, KeyMode mode, CancellationToken ct)
    {
        var s = S(upstream);
        var minting = mode is KeyMode.Pool or KeyMode.Registration;
        // Shared and project mode never create the platform project: they only clean up one an earlier mode made.
        var project = await PlatformProjectAsync(upstream, minting, ct);
        var now = DateTimeOffset.UtcNow;
        DateTimeOffset? retryAt = null;
        var atUpstream = new HashSet<string>(StringComparer.Ordinal);
        List<JsonObject> keys = [];
        if (project is not null)
        {
            var ownProject = s.ProjectId is null;
            if (ownProject && minting) await AllowCatalogueAsync(upstream, project, ct);

            var referenced = new HashSet<string>(StringComparer.Ordinal);
            lock (_store.Gate)
            {
                if (mode == KeyMode.Pool) referenced.UnionWith(Pool(upstream).Select(k => k.Account ?? ""));
                if (mode == KeyMode.Registration)
                {
                    referenced.UnionWith(_store.Doc.Credentials.Select(c => c.Native?.GetValueOrDefault(upstream.Id))
                        .Where(st => st is { Removed: false }).Select(st => RefOf(st!.KeyId)?.Account ?? ""));
                    foreach (var (_, value) in _registrations) referenced.Add(RefOf(value.Id)?.Account ?? "");
                }
            }
            var prefix = s.Prefix(upstream);
            keys = await ListAsync(upstream, $"/projects/{project}/api_keys", ct, "&owner_project_access=any");
            foreach (var account in await ListAsync(upstream, $"/projects/{project}/service_accounts", ct))
            {
                var id = (string?)account["id"] ?? "";
                var name = (string?)account["name"] ?? "";
                var record = Owned(upstream, "service_account", id);
                if (!name.StartsWith(prefix, StringComparison.Ordinal)) continue;            // never anyone else's
                if (record is null && !ownProject)
                {
                    _log.LogWarning("OpenAI {Upstream}: service account {Account} carries this platform's name but is not recorded, in the operator's project; left alone", upstream.Id, id);
                    continue;
                }
                atUpstream.Add(id);
                var thisMode = (record?.Mode ?? ModeName(mode)) == ModeName(mode);
                if (referenced.Contains(id) && thisMode) continue;
                var created = DateTimeOffset.FromUnixTimeSeconds(N(account["created_at"]));
                if (thisMode && now - created < Young)
                {
                    var ripe = created + Young;
                    if (retryAt is null || ripe < retryAt) retryAt = ripe;
                    continue;
                }
                var keyIds = keys.Where(k => (string?)k["owner"]?["service_account"]?["id"] == id).Select(k => (string)k["id"]!).ToList();
                foreach (var k in keyIds) await DeleteAsync(upstream, $"/projects/{project}/api_keys/{k}", ct);
                await DeleteAsync(upstream, $"/projects/{project}/service_accounts/{id}", ct);
                atUpstream.Remove(id);
                Forget(upstream, id);
                _log.LogInformation("OpenAI {Upstream}: deleted service account {Account} ({Mode}), which the current mode {Current} does not use",
                    upstream.Id, id, record?.Mode ?? "unrecorded", ModeName(mode));
            }
        }

        await ClearOtherModesAsync(upstream, mode, ct);

        var respend = new List<string>();
        lock (_store.Gate)
        {
            if (mode == KeyMode.Pool)
            {
                // Missing from the list: deleted outside the platform, unless it is so new the list has not caught up.
                var lost = Pool(upstream).RemoveAll(k => (k.Account is not { } a || !atUpstream.Contains(a)) && now - k.CreatedAt >= Young);
                if (lost > 0) _log.LogInformation("OpenAI {Upstream}: {Count} pool key(s) were deleted outside the platform", upstream.Id, lost);
                foreach (var k in Pool(upstream))
                {
                    var key = keys.FirstOrDefault(x => (string?)x["id"] == k.Id);
                    if (k.CappedUntil is { } until && until > now && key is not null && !Enforcing(key))
                    {
                        k.CappedUntil = null;
                        _log.LogInformation("OpenAI {Upstream}: pool key {Key} is under its spend limit again and is used again", upstream.Id, k.Id);
                    }
                    // A changed spendLimitUsd reaches the keys already minted, not only the next ones.
                    if (k.RetireAt is null && s.PoolSpendCents is { } cents && key is not null && SpendOf(key) != cents) respend.Add(k.Id);
                }
            }
            else if (_store.Doc.NativePools?.Remove(upstream.Id) == true)
                _log.LogInformation("OpenAI {Upstream}: forgot the pool of an earlier key mode", upstream.Id);
            _store.Save();
        }
        foreach (var k in respend) await UpdateSpendAsync(upstream, k, s.PoolSpendCents!.Value, ct);
        // Not reconciled while an account was too young to judge: the next pass runs as soon as it is old enough.
        _reconciled[upstream.Id] = retryAt is { } r ? r - s.Reconcile : DateTimeOffset.UtcNow;
    }

    /// <summary>Two minutes: an account or pool key younger than this may be a mint whose save has not landed, or one
    /// OpenAI's lists do not show yet (measured: several seconds).</summary>
    private static readonly TimeSpan Young = TimeSpan.FromMinutes(2);

    /// <summary>Does a credential's key id belong to the current mode? Pool and shared hold no per-credential key.</summary>
    private static bool Fits(KeyMode mode, NativeKeyState state) => mode switch
    {
        KeyMode.Project => state.KeyId.Length == 0 || NativeId.Parse(state.KeyId) is not null,
        KeyMode.Registration => state.KeyId.Length == 0 || RefOf(state.KeyId) is not null,
        _ => state.Removed && state.Secret is null,
    };

    /// <summary>Credentials still holding a key of another mode. A project-mode key (its own project, account and
    /// key) is revoked first and kept when that fails, so the next pass can try again; a registration-mode key's
    /// account was deleted with the platform project's other leftovers above. The state is then cleared: in
    /// registration and project mode removed, so the next sync mints in the current mode at once.</summary>
    private async Task ClearOtherModesAsync(UpstreamConfig upstream, KeyMode mode, CancellationToken ct)
    {
        List<(CredentialRecord Credential, NativeKeyState State)> stale;
        lock (_store.Gate)
            stale = _store.Doc.Credentials
                .Select(c => (Credential: c, State: c.Native?.GetValueOrDefault(upstream.Id)))
                .Where(x => x.State is not null && !Fits(mode, x.State))
                .Select(x => (x.Credential, x.State!)).ToList();
        foreach (var (credential, state) in stale)
        {
            if (!state.Removed && NativeId.Parse(state.KeyId) is not null)
                try { await RevokeProjectAsync(new NativeKeyRef(upstream, credential.Id, state.KeyId, ""), ct); }
                catch (Exception e) when (e is HttpRequestException or InvalidOperationException)
                {
                    _log.LogWarning("OpenAI {Upstream}: the project-mode key of credential {Credential} could not be revoked yet: {Message}",
                        upstream.Id, credential.Id, RedactText(e.Message));
                    continue;
                }
            lock (_store.Gate)
            {
                if (mode is KeyMode.Project or KeyMode.Registration) credential.Native!.Remove(upstream.Id);
                else { state.Secret = null; state.Removed = true; }
                _store.Save();
            }
            _log.LogInformation("OpenAI {Upstream}: credential {Credential} held a key of another mode; cleared for {Mode}", upstream.Id, credential.Id, ModeName(mode));
        }
    }

    private static string ModeName(KeyMode mode) => mode switch
    {
        KeyMode.Pool => "pool", KeyMode.Registration => "registration", KeyMode.Project => "project", _ => "shared",
    };

    /// <summary>The catalogue's OpenAI model ids for this upstream: exactly what the platform project may call.</summary>
    private List<string> CatalogueModels(UpstreamConfig upstream) => _config.Models
        .Where(m => _config.FindUpstream(m.Upstream) == upstream).Select(m => m.Deployment).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();

    private async Task AllowCatalogueAsync(UpstreamConfig upstream, string project, CancellationToken ct)
    {
        var wanted = CatalogueModels(upstream);
        using (var current = await SendAsync(upstream, HttpMethod.Get, $"/projects/{project}/model_permissions", null, ct))
            if (current.IsSuccessStatusCode && await ReadAsync(current, ct) is { } p && (string?)p["mode"] == "allow_list"
                && (p["model_ids"] as JsonArray)?.Select(x => (string?)x).Order(StringComparer.Ordinal).SequenceEqual(wanted) == true)
                return;
        await SetAllowListAsync(upstream, project, wanted, ct);
    }

    private async Task SetAllowListAsync(UpstreamConfig upstream, string project, IReadOnlyList<string> models, CancellationToken ct)
    {
        await AssertOwnedProjectAsync(upstream, project, ct);
        using var response = await SendAsync(upstream, HttpMethod.Post, $"/projects/{project}/model_permissions",
            new JsonObject { ["mode"] = "allow_list", ["model_ids"] = new JsonArray(models.Order(StringComparer.Ordinal).Select(m => (JsonNode)m).ToArray()) }, ct);
        if (!response.IsSuccessStatusCode) await ThrowAsync(response, "set the model allowlist", ct);
    }

    // =============================================================================================
    // the platform project and ownership
    // =============================================================================================

    /// <summary>The project pool and registration keys live in: the operator's (<c>projectId</c>), or one the
    /// platform created and recorded. Never one found by name. Null when <paramref name="create"/> is false and there
    /// is none yet.</summary>
    private async Task<string?> PlatformProjectAsync(UpstreamConfig upstream, bool create, CancellationToken ct)
    {
        var s = S(upstream);
        if (s.ProjectId is { } given) return given;
        if (!create) return await FindOrCreateProjectAsync(upstream, s, false, ct);
        // One creator at a time: the maintenance loop and a registration's first mint (another lock) both get here,
        // and OpenAI does not refuse a second project of the same name.
        var gate = _locks.GetOrAdd(upstream.Id + "\n#project", _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try { return await FindOrCreateProjectAsync(upstream, s, true, ct); }
        finally { gate.Release(); }
    }

    private async Task<string?> FindOrCreateProjectAsync(UpstreamConfig upstream, Settings s, bool create, CancellationToken ct)
    {
        NativeObjectRecord? record;
        lock (_store.Gate) record = Objects(upstream).FirstOrDefault(o => o is { Kind: "project", Gone: false, Registration: null } && o.Name == s.ProjectName);
        if (record is not null)
        {
            var project = await GetProjectAsync(upstream, record.Id, ct);
            if (project is not null && (string?)project["status"] is null or "active" && project["archived_at"] is null or JsonValue { } && N(project["archived_at"]) == 0)
            {
                if ((string?)project["name"] != record.Name)
                    throw new HttpRequestException($"OpenAI: project {record.Id} was renamed outside the platform; it is not used until its name is {record.Name} again.");
                return record.Id;
            }
            ProjectGone(upstream, record.Id);
            _log.LogWarning("OpenAI {Upstream}: platform project {Project} is gone or archived; a new one is made", upstream.Id, record.Id);
        }
        if (!create) return null;
        return await CreateProjectAsync(upstream, s.ProjectName, null, ModeName(s.Mode), ct);
    }

    private async Task<string> CreateProjectAsync(UpstreamConfig upstream, string name, string? registration, string mode, CancellationToken ct)
    {
        var body = new JsonObject { ["name"] = name };
        if (S(upstream).Residency is { } residency) body["residency"] = residency;
        using var response = await SendAsync(upstream, HttpMethod.Post, "/projects", body, ct);
        if (!response.IsSuccessStatusCode) await ThrowAsync(response, "create a project", ct);
        var id = (string?)(await ReadAsync(response, ct))["id"] ?? throw new HttpRequestException("OpenAI: a created project without an id.");
        Record(upstream, new NativeObjectRecord { Kind = "project", Id = id, Name = name, Mode = mode, Registration = registration, CreatedAt = DateTimeOffset.UtcNow });
        _log.LogInformation("OpenAI {Upstream}: created project {Project} ({Name})", upstream.Id, id, name);
        if (registration is null) await SetAllowListAsync(upstream, id, CatalogueModels(upstream), ct);
        return id;
    }

    /// <summary>Re-reads a project before the platform changes it: it must be recorded as the platform's, with the
    /// recorded name. The operator's project (<c>projectId</c>) never passes.</summary>
    private async Task AssertOwnedProjectAsync(UpstreamConfig upstream, string project, CancellationToken ct)
    {
        var record = Owned(upstream, "project", project)
            ?? throw new InvalidOperationException($"OpenAI: project {project} is not one this platform created; it is not changed.");
        var found = await GetProjectAsync(upstream, project, ct);
        if (found is null || (string?)found["name"] != record.Name)
            throw new InvalidOperationException($"OpenAI: project {project} no longer carries the platform's name; it is not changed.");
    }

    private List<NativeObjectRecord> Objects(UpstreamConfig upstream)
    {
        var all = _store.Doc.NativeObjects ??= new(StringComparer.Ordinal);
        return all.TryGetValue(upstream.Id, out var list) ? list : all[upstream.Id] = [];
    }

    private NativeObjectRecord? Owned(UpstreamConfig upstream, string kind, string id)
    {
        lock (_store.Gate) return Objects(upstream).FirstOrDefault(o => o.Kind == kind && o.Id == id && !o.Gone);
    }

    private void Record(UpstreamConfig upstream, NativeObjectRecord record)
    {
        lock (_store.Gate) { Objects(upstream).Add(record); _store.Save(); }
    }

    /// <summary>A project archived or deleted outside the platform: it and every account recorded in it are gone, so
    /// nothing later tries to delete an account inside it (OpenAI answers 400 <c>project_archived</c> there).</summary>
    private void ProjectGone(UpstreamConfig upstream, string project)
    {
        lock (_store.Gate)
        {
            foreach (var o in Objects(upstream).Where(o => o.Id == project || o.Parent == project)) o.Gone = true;
            Objects(upstream).RemoveAll(o => o.Gone && o.Kind != "project");
            _store.Save();
        }
    }

    private void Forget(UpstreamConfig upstream, string id)
    {
        lock (_store.Gate)
        {
            foreach (var o in Objects(upstream).Where(o => o.Id == id)) o.Gone = true;
            Objects(upstream).RemoveAll(o => o.Gone && o.Kind != "project");
            _store.Save();
        }
    }

    /// <summary>Creates a service account with its first key (and a spend limit on it), and records it.</summary>
    private async Task<(string Account, string KeyId, string Value)> CreateAccountAsync(UpstreamConfig upstream, string project, string name,
        string mode, string? registration, long? spendCents, CancellationToken ct)
    {
        var body = new JsonObject { ["name"] = name };
        if (spendCents is { } cents) body["spend_limit"] = SpendLimit(cents);
        using var response = await SendAsync(upstream, HttpMethod.Post, $"/projects/{project}/service_accounts", body, ct);
        if (!response.IsSuccessStatusCode) await ThrowAsync(response, "create a service account", ct);
        var answer = await ReadAsync(response, ct);
        var account = (string?)answer["id"];
        if (string.IsNullOrEmpty(account)) throw new HttpRequestException("OpenAI: a created service account without an id.");
        Record(upstream, new NativeObjectRecord
        {
            Kind = "service_account", Id = account, Name = name, Parent = project, Mode = mode, Registration = registration, CreatedAt = DateTimeOffset.UtcNow,
        });
        if (answer["api_key"] is not JsonObject key || (string?)key["id"] is not { Length: > 0 } keyId || (string?)key["value"] is not { Length: > 0 } value)
            throw new HttpRequestException("OpenAI: the created service account came without a key.");
        return (account, keyId, value);
    }

    /// <summary>Deletes a service account the platform made (and its key first): after reading it back, only when it is
    /// recorded as the platform's and still carries the recorded name. Anything else is left alone, with a warning.</summary>
    private async Task DeleteAccountAsync(UpstreamConfig upstream, string account, string? keyId, CancellationToken ct)
    {
        var record = Owned(upstream, "service_account", account);
        if (record?.Parent is not { } project)
        {
            _log.LogWarning("OpenAI {Upstream}: service account {Account} is not recorded as this platform's; left alone", upstream.Id, account);
            return;
        }
        using (var read = await SendAsync(upstream, HttpMethod.Get, $"/projects/{project}/service_accounts/{account}", null, ct))
        {
            if (read.StatusCode == HttpStatusCode.NotFound) { Forget(upstream, account); return; }
            if (await ArchivedAsync(read, ct))
            {
                // The project was archived outside the platform: the account went with it.
                ProjectGone(upstream, project);
                return;
            }
            if (!read.IsSuccessStatusCode) await ThrowAsync(read, "read a service account", ct);
            if ((string?)(await ReadAsync(read, ct))["name"] != record.Name)
            {
                _log.LogWarning("OpenAI {Upstream}: service account {Account} no longer carries this platform's name; left alone", upstream.Id, account);
                return;
            }
        }
        if (keyId is { Length: > 0 }) await DeleteAsync(upstream, $"/projects/{project}/api_keys/{keyId}", ct);
        using var response = await SendAsync(upstream, HttpMethod.Delete, $"/projects/{project}/service_accounts/{account}", null, ct);
        if (!response.IsSuccessStatusCode && response.StatusCode != HttpStatusCode.NotFound) await ThrowAsync(response, "delete a service account", ct);
        Forget(upstream, account);
        _confirmed.TryRemove(keyId ?? "", out _);
    }

    private async Task UpdateSpendAsync(UpstreamConfig upstream, string keyId, long cents, CancellationToken ct)
    {
        var project = await PlatformProjectAsync(upstream, false, ct);
        if (project is null) return;
        using var response = await SendAsync(upstream, HttpMethod.Post, $"/projects/{project}/api_keys/{keyId}", new JsonObject { ["spend_limit"] = SpendLimit(cents) }, ct);
        // Refused: the old limit stays; the platform's own limits still bite.
        if (!response.IsSuccessStatusCode)
            _log.LogWarning("OpenAI {Upstream}: spend limit of key {Key} stays; {Cents} cents was refused ({Status})", upstream.Id, keyId, cents, (int)response.StatusCode);
    }

    // =============================================================================================
    // errors and reports
    // =============================================================================================

    /// <summary>
    /// OpenAI's error bodies, by their documented codes: 401 <c>invalid_api_key</c> is a key refusal (the default);
    /// 404 <c>model_not_found</c>, and a 403 naming a model the project has no access to, are a model this key cannot
    /// use (→ 502, no repair); 429 <c>insufficient_quota</c> or a message naming a spend/hard limit is the key's
    /// monthly spend limit or the organisation's credit (→ 429 <c>token_limit_exceeded</c> when the key or project is one
    /// registration's, else 503 with no protocol limit: <see cref="UpstreamRefusal.AccountWide"/>); any other 429 is a rate
    /// limit (→ 429 with Retry-After). The exact wording of a key's spend limit being hit is NOT documented; see
    /// <see cref="KeyRefusedAsync"/> for how a pool confirms it before parking a key.
    /// </summary>
    public UpstreamRefusal? Classify(UpstreamConfig upstream, int status, string body)
    {
        string? code = null, type = null, message = null;
        try
        {
            if (JsonNode.Parse(body)?["error"] is JsonObject error)
                (code, type, message) = ((string?)error["code"], (string?)error["type"], (string?)error["message"]);
        }
        catch (System.Text.Json.JsonException) { }
        var text = (message ?? body).ToLowerInvariant();
        if (status == 404 && code == "model_not_found") return new UpstreamRefusal(UpstreamRefusalKind.ModelNotServed);
        if (status == 403 && (code == "model_not_found" || text.Contains("does not have access to model"))) return new UpstreamRefusal(UpstreamRefusalKind.ModelNotServed);
        if (status != 429) return null;
        // Whose cap: with a key (registration) or a project (project) per registration, the spend limit is that
        // registration's monthly limit (spec §9.7). In shared and pool mode it is the operator's: a pool key's own
        // limit or the organisation's credit, no registration's, so 503 with no protocol limit named. Residual: an
        // organisation out of credit in a per-registration mode still reads as the registration's limit.
        if (code == "insufficient_quota" || type == "insufficient_quota" || text.Contains("spend limit") || text.Contains("hard limit") || text.Contains("exceeded your current quota"))
            return ModeOf(upstream) is KeyMode.Registration or KeyMode.Project
                ? new UpstreamRefusal(UpstreamRefusalKind.CostCap)
                : new UpstreamRefusal(UpstreamRefusalKind.CostCap, AccountWide: true);
        return new UpstreamRefusal(UpstreamRefusalKind.RateLimit);
    }

    /// <summary>Anything key-shaped (<c>sk-…</c>, <c>sk-proj-…</c>, <c>sk-svcacct-…</c>, <c>sk-admin-…</c>, and OpenAI's
    /// own masked form <c>sk-svcac*******abcd</c>), and project and organisation ids, out of an error body or a
    /// response header value (<see cref="INativeKeyProvider.ScrubText"/>).</summary>
    public string ScrubText(UpstreamConfig upstream, string text) => text.Length == 0 ? text : RedactText(text);

    /// <summary><see cref="ScrubText"/> over the bytes of an error body; the same array when nothing changed.</summary>
    public byte[] Redact(UpstreamConfig upstream, byte[] body) => UpstreamExchange.ScrubFor(this, upstream, body);

    /// <summary>For log and error text the platform writes itself.</summary>
    internal static string RedactText(string text) => UpstreamIds().Replace(KeyShaped().Replace(text, "[redacted]"), "[redacted]");

    // Not inside a word: "task-summary", "disk-full" and "risk-…" are not keys.
    [GeneratedRegex(@"(?<![A-Za-z0-9])sk-[A-Za-z0-9_\-]*[A-Za-z0-9_\-\*\.]{4,}")]
    private static partial Regex KeyShaped();

    [GeneratedRegex(@"\b(?:proj_[A-Za-z0-9]{8,}|org-[A-Za-z0-9]{8,})\b")]
    private static partial Regex UpstreamIds();

    /// <summary>
    /// Month-to-date usage and cost per platform-owned key, from <c>/organization/usage/completions</c>,
    /// <c>/usage/embeddings</c> and <c>/organization/costs</c> (grouped by project and key; <c>group_by</c> is a repeated
    /// parameter), mapped back to pool members and registrations, plus the projects' per-model rate limits. No key
    /// values: ids, names and numbers. Null in <c>shared</c> mode.
    /// </summary>
    public async Task<JsonObject?> ReportAsync(UpstreamConfig upstream, CancellationToken ct)
    {
        var mode = ModeOf(upstream);
        if (mode == KeyMode.Shared) return null;
        var now = DateTimeOffset.UtcNow;
        var start = new DateTimeOffset(now.Year, now.Month, 1, 0, 0, 0, TimeSpan.Zero);
        List<string> projects;
        var owners = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        lock (_store.Gate)
        {
            projects = Objects(upstream).Where(o => o.Kind == "project" && !o.Gone).Select(o => o.Id).ToList();
            foreach (var k in Pool(upstream)) owners[k.Id] = new JsonObject { ["mode"] = "pool", ["serviceAccount"] = k.Account, ["name"] = k.Name };
            foreach (var c in _store.Doc.Credentials)
                if (c.Native?.GetValueOrDefault(upstream.Id) is { KeyId.Length: > 0 } st)
                {
                    var keyId = mode == KeyMode.Project ? NativeId.Parse(st.KeyId)?.AllKeys.ToList() ?? [] : RefOf(st.KeyId) is { } r ? [r.Key] : [];
                    foreach (var k in keyId) owners[k] = new JsonObject { ["mode"] = ModeName(mode), ["registration"] = c.RegistrationKey, ["credential"] = mode == KeyMode.Project ? c.Id : null };
                }
        }
        if (S(upstream).ProjectId is { } given) projects.Add(given);
        projects = projects.Distinct(StringComparer.Ordinal).ToList();
        if (projects.Count == 0) return new JsonObject { ["upstream"] = upstream.Id, ["mode"] = ModeName(mode), ["monthToDate"] = true, ["keys"] = new JsonArray() };

        var rows = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        JsonObject Row(string project, string key) =>
            rows.TryGetValue(key, out var row) ? row : rows[key] = new JsonObject
            {
                ["key"] = key, ["project"] = project, ["owner"] = owners.GetValueOrDefault(key)?.DeepClone(),
                ["requests"] = 0L, ["inputTokens"] = 0L, ["cachedInputTokens"] = 0L, ["outputTokens"] = 0L, ["costUsd"] = 0m, ["models"] = new JsonObject(),
            };
        var ids = string.Concat(projects.Select(p => "&project_ids=" + Uri.EscapeDataString(p)));
        foreach (var api in new[] { "completions", "embeddings" })
            foreach (var result in await BucketsAsync(upstream, $"/usage/{api}?start_time={start.ToUnixTimeSeconds()}&bucket_width=1d&limit=31&group_by=project_id&group_by=api_key_id&group_by=model{ids}", ct))
            {
                if ((string?)result["api_key_id"] is not { Length: > 0 } key || !owners.ContainsKey(key)) continue;
                var row = Row((string?)result["project_id"] ?? "", key);
                row["requests"] = (long)row["requests"]! + N(result["num_model_requests"]);
                row["inputTokens"] = (long)row["inputTokens"]! + N(result["input_tokens"]);
                row["cachedInputTokens"] = (long)row["cachedInputTokens"]! + N(result["input_cached_tokens"]);
                row["outputTokens"] = (long)row["outputTokens"]! + N(result["output_tokens"]);
                var models = (JsonObject)row["models"]!;
                var model = (string?)result["model"] ?? "";
                models[model] = (models[model] is JsonValue v ? (long)v : 0) + N(result["input_tokens"]) + N(result["output_tokens"]);
            }
        foreach (var result in await BucketsAsync(upstream, $"/costs?start_time={start.ToUnixTimeSeconds()}&bucket_width=1d&limit=31&group_by=project_id&group_by=api_key_id{ids}", ct))
        {
            if ((string?)result["api_key_id"] is not { Length: > 0 } key || !owners.ContainsKey(key)) continue;
            var row = Row((string?)result["project_id"] ?? "", key);
            var value = result["amount"]?["value"] is JsonValue amount && amount.TryGetValue<decimal>(out var d) ? d : 0m;
            row["costUsd"] = (decimal)row["costUsd"]! + value;
        }
        var limits = new JsonObject();
        var catalogue = CatalogueModels(upstream);
        foreach (var project in projects)
        {
            var perModel = new JsonObject();
            foreach (var limit in await ListAsync(upstream, $"/projects/{project}/rate_limits", ct))
                if ((string?)limit["model"] is { } m && catalogue.Contains(m, StringComparer.Ordinal))
                    perModel[m] = new JsonObject
                    {
                        ["tokensPerMinute"] = N(limit["max_tokens_per_1_minute"]), ["requestsPerMinute"] = N(limit["max_requests_per_1_minute"]),
                    };
            limits[project] = perModel;
        }
        return new JsonObject
        {
            ["upstream"] = upstream.Id, ["mode"] = ModeName(mode), ["monthToDate"] = true, ["currency"] = "USD",
            ["keys"] = new JsonArray(rows.Values.OrderBy(r => (string?)r["key"], StringComparer.Ordinal).Select(r => (JsonNode)r).ToArray()),
            ["rateLimits"] = limits,
        };
    }

    /// <summary>Every result of every bucket of a usage or costs query, following <c>next_page</c>.</summary>
    private async Task<List<JsonObject>> BucketsAsync(UpstreamConfig upstream, string query, CancellationToken ct)
    {
        var found = new List<JsonObject>();
        string? page = null;
        for (var pages = 0; pages < 200; pages++)
        {
            using var response = await SendAsync(upstream, HttpMethod.Get, query + (page is null ? "" : "&page=" + Uri.EscapeDataString(page)), null, ct);
            if (!response.IsSuccessStatusCode) await ThrowAsync(response, "read usage", ct);
            var answer = await ReadAsync(response, ct);
            foreach (var bucket in answer["data"]?.AsArray() ?? [])
                foreach (var result in bucket?["results"]?.AsArray() ?? [])
                    if (result is JsonObject o) found.Add(o);
            page = answer["has_more"] is JsonValue more && more.GetValue<bool>() ? (string?)answer["next_page"] : null;
            if (page is null) break;
        }
        return found;
    }

    // =============================================================================================
    // the Admin API
    // =============================================================================================

    private string NameFor(UpstreamConfig upstream, string what) =>
        $"{S(upstream).Prefix(upstream)}{what}-{DateTimeOffset.UtcNow:yyyyMMddHHmmss}-{Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(3))}";

    private async Task<JsonObject?> GetProjectAsync(UpstreamConfig upstream, string project, CancellationToken ct)
    {
        using var response = await SendAsync(upstream, HttpMethod.Get, $"/projects/{project}", null, ct);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        if (!response.IsSuccessStatusCode) await ThrowAsync(response, "read a project", ct);
        return await ReadAsync(response, ct);
    }

    /// <summary>A key's retained metadata (<c>include_disabled=true</c>, so a revoked key reads <c>inactive</c>), or null.</summary>
    private async Task<JsonObject?> GetKeyAsync(UpstreamConfig upstream, string project, string key, CancellationToken ct)
    {
        if (project.Length == 0) return null;
        using var response = await SendAsync(upstream, HttpMethod.Get, $"/projects/{project}/api_keys/{key}?include_disabled=true", null, ct);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        if (!response.IsSuccessStatusCode) await ThrowAsync(response, "read a key", ct);
        return await ReadAsync(response, ct);
    }

    /// <summary>OpenAI says the key's own monthly spend limit is blocking it.</summary>
    private static bool Enforcing(JsonObject key) => (string?)key["spend_limit"]?["enforcement"]?["status"] == "enforcing";

    private static long? SpendOf(JsonObject key) => key["spend_limit"]?["threshold_amount"] is JsonValue v && v.TryGetValue<long>(out var n) ? n : null;

    private static JsonObject SpendLimit(long cents) => new() { ["currency"] = "USD", ["interval"] = "month", ["threshold_amount"] = cents };

    /// <summary>USD to whole US cents, rounded up (a limit never ends below what was asked), at least 1 (OpenAI's minimum).</summary>
    public static long Cents(decimal usd) => Math.Max(1, (long)Math.Ceiling(Math.Min(usd, 10_000_000m) * 100m));

    /// <summary>Every item of a cursor-paged list (<c>after</c>, <c>has_more</c>, <c>last_id</c>).</summary>
    private async Task<List<JsonObject>> ListAsync(UpstreamConfig upstream, string path, CancellationToken ct, string extra = "")
    {
        var found = new List<JsonObject>();
        string? after = null;
        for (var pages = 0; pages < 1000; pages++)
        {
            using var response = await SendAsync(upstream, HttpMethod.Get, $"{path}?limit=100{extra}{(after is null ? "" : "&after=" + Uri.EscapeDataString(after))}", null, ct);
            if (!response.IsSuccessStatusCode) await ThrowAsync(response, "list " + path, ct);
            var answer = await ReadAsync(response, ct);
            foreach (var item in answer["data"]?.AsArray() ?? [])
                if (item is JsonObject o) found.Add(o);
            after = answer["has_more"] is JsonValue more && more.GetValue<bool>() ? (string?)answer["last_id"] : null;
            if (after is null) break;
        }
        return found;
    }

    /// <summary>A delete that finds nothing to delete is done: 404, or 400 <c>project_archived</c> (an archived
    /// project's keys and accounts cannot be used again).</summary>
    private async Task DeleteAsync(UpstreamConfig upstream, string path, CancellationToken ct)
    {
        using var response = await SendAsync(upstream, HttpMethod.Delete, path, null, ct);
        if (!response.IsSuccessStatusCode && response.StatusCode != HttpStatusCode.NotFound && !await ArchivedAsync(response, ct))
            await ThrowAsync(response, "delete " + path, ct);
    }

    /// <summary>OpenAI's answer for anything inside an archived project: 400 <c>project_archived</c> (measured on the
    /// service-account list). The body stays readable for <see cref="ThrowAsync"/>.</summary>
    private static async Task<bool> ArchivedAsync(HttpResponseMessage response, CancellationToken ct)
    {
        if (response.StatusCode != HttpStatusCode.BadRequest) return false;
        await response.Content.LoadIntoBufferAsync(ct);
        try { return (string?)(await response.Content.ReadFromJsonAsync<JsonObject>(ct))?["error"]?["code"] == "project_archived"; }
        catch (Exception e) when (e is System.Text.Json.JsonException or NotSupportedException or InvalidOperationException) { return false; }
    }

    private async Task<HttpResponseMessage> SendAsync(UpstreamConfig upstream, HttpMethod method, string path, JsonNode? body, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, AdminUrl(upstream) + path);
        if (body is not null) request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + (upstream.Native?.AdminKey ?? ""));
        return await _http.CreateClient(UpstreamMirror.ClientName).SendAsync(request, ct);
    }

    private string AdminUrl(UpstreamConfig upstream) =>
        _settings.TryGetValue(upstream.Id, out var s) ? s.AdminUrl : (upstream.Native?.AdminUrl ?? upstream.BaseUrl).TrimEnd('/') + "/organization";

    private static async Task<JsonObject> ReadAsync(HttpResponseMessage response, CancellationToken ct) =>
        await response.Content.ReadFromJsonAsync<JsonObject>(ct) ?? throw new HttpRequestException("OpenAI answered without a JSON object.");

    /// <summary>Status and error code only: the message of an admin error can name ids and key fragments. A refusal
    /// that names a quota or a key limit is <see cref="NativeKeyUnavailableException"/>, so the data plane answers
    /// with a reason instead of retrying on every request.</summary>
    private static async Task ThrowAsync(HttpResponseMessage response, string what, CancellationToken ct)
    {
        string? code = null;
        try { code = (string?)(await response.Content.ReadFromJsonAsync<JsonObject>(ct))?["error"]?["code"]; }
        catch (Exception e) when (e is System.Text.Json.JsonException or NotSupportedException or InvalidOperationException) { }
        if (what.StartsWith("create", StringComparison.Ordinal) && response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests
            && code is not null && (code.Contains("limit", StringComparison.OrdinalIgnoreCase) || code.Contains("quota", StringComparison.OrdinalIgnoreCase)))
            throw new NativeKeyUnavailableException("The model service would not issue another key for the platform right now. Ask the platform operator.", capacityExhausted: true);
        throw new HttpRequestException($"OpenAI admin API: could not {what}: {(int)response.StatusCode}{(code is null ? "" : " " + code)}.", null, response.StatusCode);
    }

    private static long N(JsonNode? node) => node is JsonValue value && value.TryGetValue<long>(out var n) ? n : 0;

    /// <summary>A name part OpenAI shows in its dashboard and reports: lower case, <c>[a-z0-9._-]</c>.</summary>
    internal static string Safe(string value)
    {
        var s = new string(value.Trim().ToLowerInvariant().Select(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '.' or '_' or '-' ? c : '-').ToArray()).Trim('-');
        if (s.Length > 60) s = s[..51] + "-" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)))[..8];
        return s.Length == 0 ? "x" : s;
    }
}
