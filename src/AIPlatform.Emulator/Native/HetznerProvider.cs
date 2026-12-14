using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace AIPlatform.Emulator.Native;

/// <summary>
/// The Hetzner Inference API as an upstream (<c>https://inference.hetzner.com/v1</c>, OpenAI chat, responses and
/// embeddings, and the Anthropic Messages API at <c>https://inference.hetzner.com/v1/messages</c>), with its
/// inference tokens managed through the Hetzner API (<c>https://api.hetzner.com/v1/inference_tokens</c>).
/// <para>
/// <b>How upstream keys are made is a feature toggle of this provider</b> (<c>settings.upstreamKeys</c>):
/// </para>
/// <list type="bullet">
/// <item><c>shared</c> (default, mode A): one inference token the operator made, in the upstream's
/// <c>apiKeyVariable</c>. No Hetzner API token is needed and nothing is ever minted.</item>
/// <item><c>pool</c>: the platform mints and owns <c>poolSize</c> tokens, spreads requests over them, moves off a
/// token that hit its rate or cost cap, and rotates them (mint the new one, switch to it, delete the old one after
/// <c>graceSeconds</c>) every <c>rotateMinutes</c> or on demand. Zero-downtime: a new key works at once
/// (measured 2026-12-13: usable ~0.2 s after the mint answered).</item>
/// <item><c>registration</c> (1:1, mode B): one token per registration (project, app, stage), shared by that
/// registration's credentials, with a cost cap from <c>eurPerMillionTokens</c> × the registration's monthly token
/// limit, else <c>costCap</c>; clamped to 1.00–20000.00 EUR, the range Hetzner accepts. Suspending deletes the token
/// (Hetzner has no pause, and a cap cannot go below 1.00); resuming mints a new one. The last revoked credential
/// deletes it. When the account holds as many tokens as it may (<c>403 resource_limit_exceeded</c>, 20 by default),
/// the registration's requests are refused with a clear 502, never a 500 and never a key that cannot work.</item>
/// </list>
/// <para>
/// <b>HARD RULE: a Hetzner key never reaches a consumer.</b> Not in a credential mint, discovery, an error body, a
/// log line or a response header: consumers only ever hold the platform's own <c>aip_</c> keys, so every request
/// goes through the platform's grant, limits and kill switch. A native key that left the platform could be used
/// to go around it. Whether a platform may ever hand out upstream keys (e.g. for an upstream-native SDK feature) is
/// an open question for spec Draft 3 and is deliberately NOT implemented here. Logs name token ids and names only.
/// </para>
/// <para>
/// <b>Ownership.</b> Every token this provider mints carries the labels <c>aip-platform</c> (this platform instance),
/// <c>aip-upstream</c> and <c>aip-mode</c>, plus <c>settings.labels</c>. Reconcile lists by those labels, adopts
/// the tokens the current mode uses and whose key it still holds, and deletes the rest of its own: a token whose key
/// it lost, a registration token no credential refers to, a pool member beyond <c>poolSize</c>, and every token left
/// from another key mode (the toggle was flipped; also in <c>shared</c> mode when an API token is configured). It
/// never changes or deletes a token without all of its labels (an operator's own token in the same project stays
/// untouched), and a revoke or suspend reads the token back before deleting it.
/// </para>
/// <para>
/// <b>One instance label per platform.</b> <c>aip-platform</c> defaults to a value derived from the platform's data
/// directory. Two platforms that share it (an explicit <c>instance</c> set twice, or a data directory copied to a twin)
/// treat each other's tokens as their own and delete them. A platform whose data directory was lost gets a new label
/// and cannot see its old tokens: remove those in the Hetzner Console, or list them with the label selector
/// <c>aip-upstream=&lt;upstream id&gt;</c> and delete those whose <c>aip-platform</c> no running platform uses.
/// </para>
/// <para>
/// <b>Wire facts</b> (measured 2026-12-13): the Messages API reads <c>Authorization: Bearer</c> only, never
/// <c>x-api-key</c>. Both an unknown model and an unknown key answer 401, told apart by the body: a model the key may
/// not use gets <c>inference error: Unauthorized - unauthorized</c> (text/plain), a key that does not exist (never
/// minted, or deleted) gets <c>unauthorized</c>. The platform's model gate answers <c>403 model_not_allowed</c>
/// before the upstream is asked for a model it does not grant; a catalogue entry Hetzner does not serve is a 502,
/// never <c>invalid_credential</c>, and costs no Hetzner API call. A used-up cost cap is expected to answer 429
/// naming the limit (wording NOT yet captured live); a pool parks a token for the month only after Hetzner's own
/// numbers confirm the cap is spent (<c>usage.net ≥ cost_cap.net</c>), and reconcile unparks it when they no longer
/// do. Any other 429 is a rate limit (→ a 429 with the upstream's <c>Retry-After</c>). Usage per token is month-to-date per model (<c>GET /inference_tokens/{id}/models</c>):
/// it is read for reconciliation reports only; in the full data plane the platform's own metering is authoritative.
/// </para>
/// <para>Config:</para>
/// <code>
/// { "id": "hetzner", "kind": "openai-compatible", "baseUrl": "https://inference.hetzner.com/v1",
///   "anthropicBaseUrl": "https://inference.hetzner.com", "apiKeyVariable": "HETZNER_KEY",
///   "native": { "kind": "hetzner", "adminKeyVariable": "HETZNER_API_TOKEN",
///     "settings": { "upstreamKeys": "pool", "poolSize": "2", "rotateMinutes": "1440", "costCap": "10.00",
///                   "labels": "purpose=demo" } } }
/// </code>
/// <para>Settings: <c>upstreamKeys</c> (<c>shared</c> | <c>pool</c> | <c>registration</c>), <c>poolSize</c>
/// (default 2), <c>rotateMinutes</c> (default 0: only on demand), <c>graceSeconds</c> (default 60), <c>costCap</c>
/// (EUR per token per month, default 10.00, Hetzner's own default), <c>eurPerMillionTokens</c> (registration mode),
/// <c>labels</c> (<c>k=v,k2=v2</c>), <c>instance</c> (the <c>aip-platform</c> label; default derived from the
/// platform's data directory secret), <c>reconcileSeconds</c> (default 300), <c>tokenType</c> (default <c>usgb</c>).
/// <c>adminUrl</c> defaults to <c>https://api.hetzner.com/v1</c>.</para>
/// </summary>
public sealed class HetznerProvider : INativeKeyProvider, INativeKeyAdmin
{
    public const string ProviderKind = "hetzner";
    public const string DefaultAdminUrl = "https://api.hetzner.com/v1";
    public const decimal MinCostCap = 1.00m;
    public const decimal MaxCostCap = 20000.00m;

    public enum KeyMode { Shared, Pool, Registration }

    /// <summary>Response headers by which the service names its own serving stack.</summary>
    private static readonly string[] UpstreamHeaders = ["x-llm-d-"];

    private static readonly NativeCapabilities SharedCaps = new(BearerOnly: true, UpstreamOnlyHeaderPrefixes: UpstreamHeaders);
    /// <summary>Shared mode with an API token: nothing is minted, but reconcile deletes tokens left from another mode.</summary>
    private static readonly NativeCapabilities SharedCleanupCaps = SharedCaps with { Maintained = true };
    private static readonly NativeCapabilities PoolCaps = SharedCaps with { ProviderPicksKey = true, Maintained = true };
    private static readonly NativeCapabilities RegistrationCaps = SharedCaps with
    {
        PerCredentialKeys = true, CallerChosenKey = false, ModelScope = false, Limits = true, Suspend = false, Usage = false, Maintained = true,
    };

    private readonly IHttpClientFactory _http;
    private readonly PlatformStore _store;
    private readonly ILogger<HetznerProvider> _log;
    private readonly Dictionary<string, Settings> _settings = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _locks = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, (string Id, string Secret)> _registrations = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _rateLimited = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _reconciled = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _maintainFailed = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _confirmed = new(StringComparer.Ordinal);
    private int _next;

    /// <summary>How long after a maintenance pass that failed (the Hetzner API down or refusing, or a pool it could
    /// not top up) the next one waits, whoever asks. Without it an empty pool asks the Hetzner API on every data-plane
    /// request, and that API allows 3600 requests an hour per project, shared with the operator's own tooling.</summary>
    internal static TimeSpan MaintainBackoff { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>How long a token the Hetzner API confirmed to exist is not looked up again after a 401.</summary>
    internal static TimeSpan ConfirmedFor { get; set; } = TimeSpan.FromSeconds(60);

    public HetznerProvider(IHttpClientFactory http, EmulatorConfig config, PlatformStore store, ILogger<HetznerProvider> log)
    {
        (_http, _store, _log) = (http, store, log);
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
        _ => _settings.TryGetValue(upstream.Id, out var s) && s.HasAdmin ? SharedCleanupCaps : SharedCaps,
    };

    public KeyMode ModeOf(UpstreamConfig upstream) => _settings.TryGetValue(upstream.Id, out var s) ? s.Mode : KeyMode.Shared;

    /// <summary>The settings of one upstream, read and checked once at start.</summary>
    internal sealed record Settings(KeyMode Mode, int PoolSize, TimeSpan Rotate, TimeSpan Grace, decimal CostCap, decimal? EurPerMillionTokens,
        IReadOnlyDictionary<string, string> Labels, string Instance, TimeSpan Reconcile, string TokenType, string AdminUrl, bool HasAdmin)
    {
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
                    throw new InvalidOperationException($"Upstream '{upstream.Id}': native.settings.{name} must be a positive amount like 10.00.");
                return d;
            }
            var mode = (Get("upstreamKeys") ?? "shared").ToLowerInvariant() switch
            {
                "shared" => KeyMode.Shared,
                "pool" => KeyMode.Pool,
                "registration" or "per-registration" or "1:1" => KeyMode.Registration,
                var other => throw new InvalidOperationException($"Upstream '{upstream.Id}': native.settings.upstreamKeys '{other}'. Use shared, pool or registration."),
            };
            if (native.IsCaller)
                throw new InvalidOperationException($"Upstream '{upstream.Id}': Hetzner chooses its key values, so native.keys cannot be 'caller'.");
            if (mode != KeyMode.Shared && string.IsNullOrEmpty(native.AdminKey))
                throw new InvalidOperationException(
                    $"Upstream '{upstream.Id}': upstreamKeys '{Get("upstreamKeys")}' mints inference tokens and needs a Hetzner API token in {native.AdminKeyVariable ?? "native.adminKeyVariable"}.");
            if (mode == KeyMode.Shared && string.IsNullOrEmpty(upstream.ApiKeyVariable))
                throw new InvalidOperationException($"Upstream '{upstream.Id}': upstreamKeys 'shared' needs the inference token in apiKeyVariable.");
            var labels = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var pair in (Get("labels") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var eq = pair.IndexOf('=');
                if (eq <= 0) throw new InvalidOperationException($"Upstream '{upstream.Id}': native.settings.labels entry '{pair}' is not key=value.");
                var key = pair[..eq].Trim();
                if (!IsLabelKey(key) || key.StartsWith("aip-", StringComparison.Ordinal))
                    throw new InvalidOperationException($"Upstream '{upstream.Id}': label key '{key}' is not allowed: {LabelKeyRule}");
                labels[key] = LabelValue(pair[(eq + 1)..]);
            }
            var instance = Get("instance") is { } i ? LabelValue(i)
                : "aip-" + Convert.ToHexStringLower(HMACSHA256.HashData(store.UpstreamSecret, Encoding.UTF8.GetBytes("hetzner-instance")))[..10];
            var cap = Money("costCap") ?? 10.00m;
            return new Settings(mode, Int("poolSize", 2, 1), TimeSpan.FromMinutes(Int("rotateMinutes", 0, 0)), TimeSpan.FromSeconds(Int("graceSeconds", 60, 0)),
                ClampCap(cap), Money("eurPerMillionTokens"), labels, instance, TimeSpan.FromSeconds(Int("reconcileSeconds", 300, 0)),
                Get("tokenType") ?? "usgb", (native.AdminUrl ?? DefaultAdminUrl).TrimEnd('/'), !string.IsNullOrEmpty(native.AdminKey));
        }
    }

    private Settings S(UpstreamConfig upstream) => _settings[upstream.Id];

    // =============================================================================================
    // registration mode (1:1): the per-credential seam, one token per registration
    // =============================================================================================

    public async Task<NativeKey> EnsureAsync(NativeKeyRequest request, CancellationToken ct)
    {
        var upstream = request.Upstream;
        if (ModeOf(upstream) != KeyMode.Registration)
            return new NativeKey("", upstream.ApiKey ?? "");   // never called: only registration mode holds keys per credential
        var registration = $"{request.Project}/{request.App}/{request.Stage}";
        var slot = upstream.Id + "\n" + registration;
        var gate = _locks.GetOrAdd(slot, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            var current = Current(upstream, registration, request);
            if (request.Blocked)
            {
                // Suspended or not approved (spec §8.10). Hetzner cannot pause a token, and a cap cannot go below
                // 1.00, so the token goes; resume mints a new one. The platform refuses the registration itself anyway.
                if (current is { } gone)
                {
                    await DeleteOursAsync(upstream, gone.Id, registration, ct);
                    _log.LogInformation("Hetzner {Upstream}: deleted token {Id} of suspended {Registration}", upstream.Id, gone.Id, registration);
                }
                _registrations.TryRemove(slot, out _);
                return new NativeKey("", "");
            }
            var cap = CapFor(upstream, request);
            if (current is { } known)
            {
                var token = await GetAsync(upstream, known.Id, ct);
                if (token is not null && Ours(upstream, token, "registration"))
                {
                    if (CapOf(token) != cap) await UpdateCapAsync(upstream, known.Id, cap, ct);
                    _registrations[slot] = known;
                    return new NativeKey(known.Id, known.Secret);
                }
                _log.LogInformation("Hetzner {Upstream}: token {Id} of {Registration} is gone; minting a new one", upstream.Id, known.Id, registration);
                _registrations.TryRemove(slot, out _);
            }
            var labels = Labels(upstream, "registration");
            labels["aip-registration"] = LabelValue(registration.Replace('/', '.'));
            var (id, key) = await CreateAsync(upstream, NameFor(upstream, registration.Replace('/', '.')), labels, cap, ct);
            _registrations[slot] = (id, key);
            _log.LogInformation("Hetzner {Upstream}: minted token {Id} for {Registration}, cap {Cap} EUR", upstream.Id, id, registration, Format(cap));
            return new NativeKey(id, key);
        }
        finally { gate.Release(); }
    }

    /// <summary>The registration's token as the platform knows it: from this provider's memory, from a sibling
    /// credential's stored state, or from the asking credential's own state.</summary>
    private (string Id, string Secret)? Current(UpstreamConfig upstream, string registration, NativeKeyRequest request)
    {
        if (_registrations.TryGetValue(upstream.Id + "\n" + registration, out var cached)) return cached;
        var now = DateTimeOffset.UtcNow;
        lock (_store.Gate)
        {
            foreach (var c in _store.Doc.Credentials)
            {
                if (c.RegistrationKey != registration || !c.IsLive(now)) continue;
                if (c.Native?.GetValueOrDefault(upstream.Id) is { KeyId.Length: > 0, Secret.Length: > 0, Removed: false } s) return (s.KeyId, s.Secret!);
            }
        }
        return request.KeyId is { Length: > 0 } id && request.Key.StartsWith("hit_", StringComparison.Ordinal) ? (id, request.Key) : null;
    }

    private decimal CapFor(UpstreamConfig upstream, NativeKeyRequest request)
    {
        var s = S(upstream);
        if (s.EurPerMillionTokens is { } rate && request.TokensPerMonth > 0)
            return ClampCap(Math.Round(request.TokensPerMonth / 1_000_000m * rate, 2, MidpointRounding.AwayFromZero));
        return s.CostCap;
    }

    /// <summary>A registration token was refused with a 401 that does not read as an unknown model. When the token
    /// still exists the key is fine and a re-mint cannot help: no repair, no second request. Looked up at most once
    /// per <see cref="ConfirmedFor"/>, so a bad catalogue entry cannot spend the Hetzner API's hourly budget.</summary>
    public async Task<bool> ShouldRepairAsync(UpstreamConfig upstream, string? keyId, CancellationToken ct)
    {
        if (ModeOf(upstream) != KeyMode.Registration || string.IsNullOrEmpty(keyId)) return true;
        var now = DateTimeOffset.UtcNow;
        if (_confirmed.TryGetValue(keyId, out var at) && now - at < ConfirmedFor) return false;
        JsonObject? token;
        try { token = await GetAsync(upstream, keyId, ct); }
        catch (HttpRequestException e)
        {
            _log.LogWarning("Hetzner {Upstream}: could not read token {Id} after a 401: {Message}", upstream.Id, keyId, e.Message);
            return false;
        }
        if (token is null || !Ours(upstream, token, "registration")) return true;
        _confirmed[keyId] = now;
        return false;
    }

    public Task SuspendAsync(NativeKeyRef key, CancellationToken ct) => throw new NotSupportedException("Hetzner cannot pause a token; the platform re-scopes with Blocked instead.");
    public Task ResumeAsync(NativeKeyRef key, CancellationToken ct) => throw new NotSupportedException("Hetzner cannot pause a token; the platform re-scopes instead.");

    public async Task RevokeAsync(NativeKeyRef key, CancellationToken ct)
    {
        var upstream = key.Upstream;
        if (ModeOf(upstream) != KeyMode.Registration || key.KeyId.Length == 0) return;
        string? registration;
        lock (_store.Gate) registration = _store.Doc.Credentials.FirstOrDefault(c => c.Id == key.CredentialId)?.RegistrationKey;
        if (registration is null) return;
        var slot = upstream.Id + "\n" + registration;
        var gate = _locks.GetOrAdd(slot, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            // The token belongs to the registration: it goes with the last live credential that uses it.
            var now = DateTimeOffset.UtcNow;
            bool shared;
            lock (_store.Gate)
                shared = _store.Doc.Credentials.Any(c => c.Id != key.CredentialId && c.RegistrationKey == registration && c.IsLive(now)
                    && c.Native?.GetValueOrDefault(upstream.Id) is { Removed: false } s && s.KeyId == key.KeyId);
            if (shared) return;
            await DeleteOursAsync(upstream, key.KeyId, registration, ct);
            _registrations.TryRemove(slot, out _);
            _log.LogInformation("Hetzner {Upstream}: deleted token {Id}; {Registration} has no live credential left", upstream.Id, key.KeyId, registration);
        }
        finally { gate.Release(); }
    }

    /// <summary>Not reported through the seam: a token is shared by a registration's credentials and Hetzner counts
    /// month-to-date, so per-credential deltas would double count. See <see cref="ReportAsync"/>.</summary>
    public Task<IReadOnlyList<NativeUsage>?> UsageAsync(NativeKeyRef key, DateTimeOffset since, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<NativeUsage>?>(null);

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
            // Every member capped or limited: present one anyway, so the caller gets the upstream's own verdict
            // (429 token_limit_exceeded or a rate limit) instead of a platform 502.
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
                // The cap's wording is not captured live: a token is parked for the month only when Hetzner's own
                // numbers say its cap is spent; otherwise the 429 was a rate limit. Reconcile unparks it if that changes.
                JsonObject? capped = null;
                try { capped = await GetAsync(upstream, record.Id, ct); }
                catch (HttpRequestException e) { _log.LogWarning("Hetzner {Upstream}: could not read pool token {Id}: {Message}", upstream.Id, record.Id, e.Message); }
                if (capped is not null && UsedUp(capped))
                {
                    lock (_store.Gate) { record.CappedUntil = now.AddSeconds(UpstreamExchange.SecondsToMonthEnd(now)); _store.Save(); }
                    _log.LogWarning("Hetzner {Upstream}: pool token {Id} reached its cost cap; skipped until the month ends or the cap is raised", upstream.Id, record.Id);
                }
                else
                {
                    _rateLimited[record.Id] = now.AddSeconds(refusal.RetryAfterSeconds ?? 60);
                    _log.LogInformation("Hetzner {Upstream}: pool token {Id} got a 429 naming a limit, but its cost cap is not spent; skipped as a rate limit", upstream.Id, record.Id);
                }
                break;
            case UpstreamRefusalKind.RateLimit:
                _rateLimited[record.Id] = now.AddSeconds(refusal.RetryAfterSeconds ?? 60);
                break;
            case UpstreamRefusalKind.KeyRejected:
                // A 401 that does not read as an unknown model: only a token that is really gone is replaced, and a
                // token just confirmed to exist is not looked up again (each lookup spends the Hetzner API's budget).
                if (_confirmed.TryGetValue(record.Id, out var seen) && now - seen < ConfirmedFor) return false;
                JsonObject? token;
                try { token = await GetAsync(upstream, record.Id, ct); }
                catch (HttpRequestException e)
                {
                    _log.LogWarning("Hetzner {Upstream}: could not read pool token {Id} after a 401: {Message}", upstream.Id, record.Id, e.Message);
                    return false;
                }
                if (token is not null) { _confirmed[record.Id] = now; return false; }
                _log.LogWarning("Hetzner {Upstream}: pool token {Id} was deleted outside the platform; replacing it", upstream.Id, record.Id);
                lock (_store.Gate) { Pool(upstream).Remove(record); _store.Save(); }
                await MaintainAsync(upstream, ct);
                break;
        }
        lock (_store.Gate)
            return Pool(upstream).Any(k => k.RetireAt is null && k.Id != record.Id && (k.CappedUntil is null || k.CappedUntil <= now)
                && !(_rateLimited.TryGetValue(k.Id, out var until) && until > now));
    }

    // =============================================================================================
    // maintenance: reconcile by labels, top up, rotate, retire
    // =============================================================================================

    public async Task MaintainAsync(UpstreamConfig upstream, CancellationToken ct)
    {
        var mode = ModeOf(upstream);
        var s = S(upstream);
        if (mode == KeyMode.Shared && !s.HasAdmin) return;
        var gate = _locks.GetOrAdd(upstream.Id + "\n#maintain", _ => new SemaphoreSlim(1, 1));
        // A request with an empty pool waits for a pass in flight (at start: the first mint), then picks again.
        await gate.WaitAsync(ct);
        try
        {
            var now = DateTimeOffset.UtcNow;
            // A pass that failed a moment ago is not repeated for every request that finds the pool empty.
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

    /// <summary>Members beyond <c>poolSize</c> (the size was lowered, or a crash fell between a rotation's mint and
    /// the old token's retirement) are retired, oldest first, with the usual grace.</summary>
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
        _log.LogInformation("Hetzner {Upstream}: {Count} pool token(s) beyond poolSize {Size} retired: {Ids}", upstream.Id, trimmed.Count, s.PoolSize, string.Join(", ", trimmed));
    }

    /// <summary>Rotates every member of the pool now, one at a time: mint the new token, switch to it, retire the
    /// old one for <c>graceSeconds</c>. Returns how many were rotated. Not for <c>shared</c>: that key is the operator's.</summary>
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
        // n+1 tokens for a moment: the new one first, so there is never a request without a working key.
        var fresh = await MintPoolTokenAsync(upstream, ct);
        if (fresh is null) return false;
        lock (_store.Gate)
        {
            old.RetireAt = DateTimeOffset.UtcNow + S(upstream).Grace;
            _store.Save();
        }
        _log.LogInformation("Hetzner {Upstream}: rotated pool token {Old} → {New}; {Old} is deleted after the grace period", upstream.Id, old.Id, fresh.Id, old.Id);
        return true;
    }

    private async Task RetireAsync(UpstreamConfig upstream, DateTimeOffset now, CancellationToken ct)
    {
        List<PooledKeyRecord> retired;
        lock (_store.Gate) retired = Pool(upstream).Where(k => k.RetireAt is { } at && at <= now).ToList();
        foreach (var r in retired)
        {
            await DeleteAsync(upstream, r.Id, ct);
            lock (_store.Gate) { Pool(upstream).Remove(r); _store.Save(); }
            _log.LogInformation("Hetzner {Upstream}: deleted retired pool token {Id}", upstream.Id, r.Id);
        }
    }

    /// <summary>Mints until the pool has <c>poolSize</c> members. False when a mint was refused.</summary>
    private async Task<bool> TopUpAsync(UpstreamConfig upstream, CancellationToken ct)
    {
        while (true)
        {
            int members;
            lock (_store.Gate) members = Pool(upstream).Count(k => k.RetireAt is null);
            if (members >= S(upstream).PoolSize) return true;
            if (await MintPoolTokenAsync(upstream, ct) is null) return false;
        }
    }

    private async Task<PooledKeyRecord?> MintPoolTokenAsync(UpstreamConfig upstream, CancellationToken ct)
    {
        try
        {
            var name = NameFor(upstream, "pool");
            var (id, key) = await CreateAsync(upstream, name, Labels(upstream, "pool"), S(upstream).CostCap, ct);
            var record = new PooledKeyRecord { Id = id, Name = name, Secret = key, CreatedAt = DateTimeOffset.UtcNow };
            lock (_store.Gate) { Pool(upstream).Add(record); _store.Save(); }
            _log.LogInformation("Hetzner {Upstream}: minted pool token {Id}", upstream.Id, id);
            return record;
        }
        catch (NativeKeyUnavailableException)
        {
            _log.LogWarning("Hetzner {Upstream}: the account holds as many inference tokens as it may; the pool stays at its current size", upstream.Id);
            return null;
        }
    }

    /// <summary>
    /// Lists every token this platform instance minted for the upstream, in any mode, and keeps only what the current
    /// mode uses: pool members whose key it holds (pool), registration tokens a credential refers to (registration).
    /// The rest of its own goes: a pool token whose key it lost, a registration token no credential refers to (a crash
    /// between a mint and the save), and every token left from another mode, so flipping the toggle never strands
    /// tokens that count against the account's limit. A token younger than two minutes is left for the next pass (its
    /// mint may still be on its way), except a lost pool key in pool mode: pool mints run under the same gate. Also
    /// forgets state Hetzner no longer has or the current mode does not use, and unparks a pool token whose cost cap
    /// is not spent any more (raised in the Console, or a 429 that was not the cap).
    /// </summary>
    private async Task ReconcileAsync(UpstreamConfig upstream, KeyMode mode, CancellationToken ct)
    {
        var listed = await ListOursAsync(upstream, ct);
        var referenced = new HashSet<string>(StringComparer.Ordinal);
        if (mode == KeyMode.Registration)
        {
            lock (_store.Gate)
                referenced.UnionWith(_store.Doc.Credentials.Select(c => c.Native?.GetValueOrDefault(upstream.Id))
                    .Where(st => st is { Removed: false, KeyId.Length: > 0 }).Select(st => st!.KeyId));
            foreach (var (_, value) in _registrations) referenced.Add(value.Id);
        }
        var current = ModeName(mode);
        var now = DateTimeOffset.UtcNow;
        var atUpstream = new HashSet<string>(StringComparer.Ordinal);
        var spent = new HashSet<string>(StringComparer.Ordinal);
        foreach (var token in listed)
        {
            if (!Ours(upstream, token, null)) continue;
            var id = IdOf(token);
            var tokenMode = (string?)token["labels"]?["aip-mode"];
            if (mode == KeyMode.Pool && tokenMode == "pool")
            {
                atUpstream.Add(id);
                bool known;
                lock (_store.Gate) known = Pool(upstream).Any(k => k.Id == id && k.Secret.Length > 0);
                if (known)
                {
                    if (UsedUp(token)) spent.Add(id);
                    continue;
                }
                await DeleteAsync(upstream, id, ct);
                _log.LogInformation("Hetzner {Upstream}: deleted pool token {Id}, whose key this platform no longer holds", upstream.Id, id);
                continue;
            }
            if (tokenMode == current && referenced.Contains(id)) continue;
            if (DateTimeOffset.TryParse((string?)token["created"], CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var created) && now - created < TimeSpan.FromMinutes(2)) continue;
            await DeleteAsync(upstream, id, ct);
            _confirmed.TryRemove(id, out _);
            if (tokenMode == current)
                _log.LogInformation("Hetzner {Upstream}: deleted registration token {Id}, which no credential refers to", upstream.Id, id);
            else
                _log.LogInformation("Hetzner {Upstream}: deleted {Mode} token {Id}, left from an earlier key mode (now {Current})", upstream.Id, tokenMode, id, current);
        }
        lock (_store.Gate)
        {
            if (mode == KeyMode.Pool)
            {
                var lost = Pool(upstream).RemoveAll(k => !atUpstream.Contains(k.Id));
                if (lost > 0) _log.LogInformation("Hetzner {Upstream}: {Count} pool token(s) were deleted outside the platform", upstream.Id, lost);
                foreach (var k in Pool(upstream))
                    if (k.CappedUntil is not null && !spent.Contains(k.Id))
                    {
                        k.CappedUntil = null;
                        _log.LogInformation("Hetzner {Upstream}: pool token {Id} is under its cost cap again and is used again", upstream.Id, k.Id);
                    }
            }
            else if (_store.Doc.NativePools?.Remove(upstream.Id) == true)
                _log.LogInformation("Hetzner {Upstream}: forgot the pool of an earlier key mode", upstream.Id);
            if (mode != KeyMode.Registration)
                foreach (var c in _store.Doc.Credentials)
                    if (c.Native?.GetValueOrDefault(upstream.Id) is { } st && (st.Secret is not null || !st.Removed))
                    {
                        st.Secret = null;   // a registration token of an earlier mode: deleted above, its key is not kept
                        st.Removed = true;
                    }
            _store.Save();
        }
        _reconciled[upstream.Id] = DateTimeOffset.UtcNow;
    }

    private static string ModeName(KeyMode mode) => mode switch { KeyMode.Pool => "pool", KeyMode.Registration => "registration", _ => "shared" };

    /// <summary>Hetzner's own numbers say the token's monthly cap is spent.</summary>
    private static bool UsedUp(JsonObject token) =>
        CapOf(token) is { } cap && Dec((string?)token["usage"]?["net"]) >= cap;

    // =============================================================================================
    // errors and reports
    // =============================================================================================

    /// <summary>Anything shaped like an inference token (<c>hit_…</c>), not only the one presented: a pool's or another
    /// registration's token echoed in an error body or a header never reaches the caller.</summary>
    private static readonly System.Text.RegularExpressions.Regex TokenShape =
        new(@"(?<![A-Za-z0-9])hit_[A-Za-z0-9]{8,}", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    public string ScrubText(UpstreamConfig upstream, string text) => Scrub(text);

    internal static string Scrub(string text) =>
        text.Contains("hit_", StringComparison.Ordinal) ? TokenShape.Replace(text, "[redacted]") : text;

    public UpstreamRefusal? Classify(UpstreamConfig upstream, int status, string body)
    {
        if (status == 401)
        {
            // Measured 2026-12-13: a model the key may not use (unknown, retired, misspelt) answers
            // "inference error: Unauthorized - unauthorized" (text/plain); a key Hetzner does not know (never minted,
            // or deleted) answers "unauthorized". Anything else is left to the default: the key was rejected.
            return body.TrimStart().StartsWith("inference error", StringComparison.OrdinalIgnoreCase)
                ? new UpstreamRefusal(UpstreamRefusalKind.ModelNotServed) : null;
        }
        if (status != 429) return null;
        var text = body.ToLowerInvariant();
        // A used-up cost cap is taken to read "token limit exceeded" or to name the cost cap. NOT yet captured live (a
        // cap of 1.00 EUR was never spent in a test). A wrong guess either way is bounded: a pool parks a token only
        // after GET /inference_tokens/{id} confirms usage ≥ cap, and a cap read as a rate limit still answers 429 and
        // skips the token for its Retry-After. A rate limit is anything else.
        // Whose cap: in registration mode each token's cap is tokensPerMonth × price, the registration's own monthly
        // limit (spec §9.7). In shared and pool mode the cap is the operator's per token, no registration's: the
        // platform answers 503 and names no protocol limit. No Retry-After of its own: the wording is a guess, and a
        // pool that finds the cap unspent treats it as a rate limit for the upstream's Retry-After.
        if (text.Contains("token limit exceeded") || text.Contains("cost cap") || text.Contains("cost_cap"))
            return ModeOf(upstream) == KeyMode.Registration
                ? new UpstreamRefusal(UpstreamRefusalKind.CostCap)
                : new UpstreamRefusal(UpstreamRefusalKind.CostCap, AccountWide: true);
        return new UpstreamRefusal(UpstreamRefusalKind.RateLimit);
    }

    /// <summary>The upstream's month-to-date usage per platform-owned token and model, for reconciliation against
    /// the platform's own ledger. No key values: ids, names and numbers. Null for <c>shared</c> (no API token).</summary>
    public async Task<JsonObject?> ReportAsync(UpstreamConfig upstream, CancellationToken ct)
    {
        if (ModeOf(upstream) == KeyMode.Shared) return null;
        var rows = new JsonArray();
        foreach (var token in await ListOursAsync(upstream, ct))
        {
            if (!Ours(upstream, token, null)) continue;
            var id = IdOf(token);
            var models = new JsonArray();
            for (var page = 1; page < 100; page++)
            {
                using var response = await SendAsync(upstream, HttpMethod.Get, $"/inference_tokens/{id}/models?per_page=50&page={page}", null, ct);
                if (response.StatusCode == HttpStatusCode.NotFound) break;
                if (!response.IsSuccessStatusCode) await ThrowAsync(response, "read a token's usage", ct);
                var answer = await ReadAsync(response, ct);
                foreach (var m in answer["models"]?.AsArray() ?? [])
                {
                    var u = m?["usages"]?["unbatched"];
                    models.Add(new JsonObject
                    {
                        ["model"] = (string?)m?["name"],
                        ["inputTokens"] = Amount(u?["input"]?["amount"]), ["cachedInputTokens"] = Amount(u?["cached"]?["amount"]),
                        ["outputTokens"] = Amount(u?["output"]?["amount"]),
                        ["netEur"] = (string?)u?["input"]?["usage"]?["net"] is null ? null
                            : Format(new[] { u!["input"], u["cached"], u["output"] }.Sum(x => Dec((string?)x?["usage"]?["net"]))),
                    });
                }
                if (answer["meta"]?["pagination"]?["next_page"] is null) break;
            }
            var labels = token["labels"] as JsonObject;
            rows.Add(new JsonObject
            {
                ["id"] = id, ["name"] = (string?)token["name"], ["mode"] = (string?)labels?["aip-mode"],
                ["registration"] = (string?)labels?["aip-registration"],
                ["costCap"] = (string?)token["cost_cap"]?["net"], ["usageNetEur"] = (string?)token["usage"]?["net"],
                ["models"] = models,
            });
        }
        return new JsonObject { ["upstream"] = upstream.Id, ["mode"] = ModeOf(upstream).ToString().ToLowerInvariant(), ["monthToDate"] = true, ["tokens"] = rows };
    }

    private static long Amount(JsonNode? node) => long.TryParse((string?)node ?? node?.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : 0;
    private static decimal Dec(string? s) => decimal.TryParse(s, NumberStyles.Number, CultureInfo.InvariantCulture, out var d) ? d : 0;

    // =============================================================================================
    // the Hetzner API
    // =============================================================================================

    private Dictionary<string, string> Labels(UpstreamConfig upstream, string mode)
    {
        var s = S(upstream);
        var labels = new Dictionary<string, string>(s.Labels, StringComparer.Ordinal)
        {
            ["aip-platform"] = s.Instance, ["aip-upstream"] = LabelValue(upstream.Id), ["aip-mode"] = mode,
        };
        return labels;
    }

    /// <summary>Every label this platform puts on its tokens, with the same values: the only tokens it may touch.</summary>
    private bool Ours(UpstreamConfig upstream, JsonObject token, string? mode)
    {
        if (token["labels"] is not JsonObject labels) return false;
        var s = S(upstream);
        return (string?)labels["aip-platform"] == s.Instance && (string?)labels["aip-upstream"] == LabelValue(upstream.Id)
            && (string?)labels["aip-mode"] is "pool" or "registration" && (mode is null || (string?)labels["aip-mode"] == mode);
    }

    private string NameFor(UpstreamConfig upstream, string what)
    {
        var name = $"{S(upstream).Instance}-{upstream.Id}-{what}-{DateTimeOffset.UtcNow:yyyyMMddHHmmss}-{Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(3))}".ToLowerInvariant();
        name = new string(name.Select(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '.' or '_' or '-' ? c : '-').ToArray());
        return name.Length <= 192 ? name : name[^192..];
    }

    private async Task<List<JsonObject>> ListOursAsync(UpstreamConfig upstream, CancellationToken ct)
    {
        var s = S(upstream);
        var selector = Uri.EscapeDataString($"aip-platform={s.Instance},aip-upstream={LabelValue(upstream.Id)}");
        var found = new List<JsonObject>();
        for (var page = 1; page < 1000; page++)
        {
            using var response = await SendAsync(upstream, HttpMethod.Get, $"/inference_tokens?label_selector={selector}&per_page=50&page={page}", null, ct);
            if (!response.IsSuccessStatusCode) await ThrowAsync(response, "list inference tokens", ct);
            var answer = await ReadAsync(response, ct);
            foreach (var t in answer["inference_tokens"]?.AsArray() ?? [])
                if (t is JsonObject o) found.Add(o);
            if (answer["meta"]?["pagination"]?["next_page"] is not JsonValue) break;
        }
        return found;
    }

    private async Task<(string Id, string Key)> CreateAsync(UpstreamConfig upstream, string name, Dictionary<string, string> labels, decimal cap, CancellationToken ct)
    {
        var body = new JsonObject
        {
            ["name"] = name,
            ["labels"] = new JsonObject(labels.Select(l => KeyValuePair.Create(l.Key, (JsonNode?)l.Value))),
            ["inference_token_type"] = S(upstream).TokenType,
            ["cost_cap"] = new JsonObject { ["net"] = Format(cap) },
        };
        using var response = await SendAsync(upstream, HttpMethod.Post, "/inference_tokens", body, ct);
        if (response.StatusCode == HttpStatusCode.Forbidden && await CodeAsync(response, ct) == "resource_limit_exceeded")
            throw new NativeKeyUnavailableException(
                "The model service account holds as many keys as it may, so no key could be issued for this registration. Ask the platform operator.",
                capacityExhausted: true);
        if (!response.IsSuccessStatusCode) await ThrowAsync(response, "create an inference token", ct);
        var answer = await ReadAsync(response, ct);
        var key = (string?)answer["key"];
        if (answer["inference_token"] is not JsonObject token || string.IsNullOrEmpty(key))
            throw new HttpRequestException("Hetzner API: the created inference token came without an id or key.");
        return (IdOf(token), key);
    }

    private async Task<JsonObject?> GetAsync(UpstreamConfig upstream, string id, CancellationToken ct)
    {
        using var response = await SendAsync(upstream, HttpMethod.Get, $"/inference_tokens/{Uri.EscapeDataString(id)}", null, ct);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        if (!response.IsSuccessStatusCode) await ThrowAsync(response, "read an inference token", ct);
        return (await ReadAsync(response, ct))["inference_token"] as JsonObject;
    }

    private async Task UpdateCapAsync(UpstreamConfig upstream, string id, decimal cap, CancellationToken ct)
    {
        using var response = await SendAsync(upstream, HttpMethod.Put, $"/inference_tokens/{Uri.EscapeDataString(id)}",
            new JsonObject { ["cost_cap"] = new JsonObject { ["net"] = Format(cap) } }, ct);
        // Refused (e.g. above what the account may have): the old cap stays, the platform's own limits still bite.
        if (!response.IsSuccessStatusCode)
            _log.LogWarning("Hetzner {Upstream}: cost cap of token {Id} stays; {Cap} EUR was refused ({Status})", upstream.Id, id, Format(cap), (int)response.StatusCode);
    }

    /// <summary>Deletes a registration token after reading it back: one that does not carry this platform's labels
    /// for the registration is left alone (the class's promise: never delete a token without all of its labels).</summary>
    private async Task DeleteOursAsync(UpstreamConfig upstream, string id, string registration, CancellationToken ct)
    {
        var token = await GetAsync(upstream, id, ct);
        if (token is null) return;
        if (!Ours(upstream, token, "registration") || (string?)token["labels"]?["aip-registration"] != LabelValue(registration.Replace('/', '.')))
        {
            _log.LogWarning("Hetzner {Upstream}: token {Id} does not carry this platform's labels for {Registration}; left alone", upstream.Id, id, registration);
            return;
        }
        await DeleteAsync(upstream, id, ct);
        _confirmed.TryRemove(id, out _);
    }

    private async Task DeleteAsync(UpstreamConfig upstream, string id, CancellationToken ct)
    {
        using var response = await SendAsync(upstream, HttpMethod.Delete, $"/inference_tokens/{Uri.EscapeDataString(id)}", null, ct);
        if (!response.IsSuccessStatusCode && response.StatusCode != HttpStatusCode.NotFound) await ThrowAsync(response, "delete an inference token", ct);
    }

    private async Task<HttpResponseMessage> SendAsync(UpstreamConfig upstream, HttpMethod method, string path, JsonNode? body, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, S(upstream).AdminUrl + path);
        if (body is not null) request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + (upstream.Native?.AdminKey ?? ""));
        return await _http.CreateClient(UpstreamMirror.ClientName).SendAsync(request, ct);
    }

    private static string IdOf(JsonObject token) => token["id"] switch
    {
        JsonValue v when v.TryGetValue<long>(out var n) => n.ToString(CultureInfo.InvariantCulture),
        var other => other?.ToString() ?? throw new HttpRequestException("Hetzner API: an inference token without an id."),
    };

    private static decimal? CapOf(JsonObject token) =>
        decimal.TryParse((string?)token["cost_cap"]?["net"], NumberStyles.Number, CultureInfo.InvariantCulture, out var d) ? d : null;

    private static async Task<JsonObject> ReadAsync(HttpResponseMessage response, CancellationToken ct) =>
        await response.Content.ReadFromJsonAsync<JsonObject>(ct) ?? throw new HttpRequestException("Hetzner API answered without a JSON object.");

    private static async Task<string?> CodeAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try { return (string?)(await response.Content.ReadFromJsonAsync<JsonObject>(ct))?["error"]?["code"]; }
        catch (Exception e) when (e is System.Text.Json.JsonException or NotSupportedException or InvalidOperationException) { return null; }
    }

    /// <summary>Status and error code only: a message could name a key prefix.</summary>
    private static async Task ThrowAsync(HttpResponseMessage response, string what, CancellationToken ct)
    {
        var code = await CodeAsync(response, ct);
        throw new HttpRequestException($"Hetzner API: could not {what}: {(int)response.StatusCode}{(code is null ? "" : " " + code)}.", null, response.StatusCode);
    }

    // ---- values ----

    /// <summary>A cost cap as Hetzner takes it: invariant culture, two decimals, 1.00–20000.00.</summary>
    public static decimal ClampCap(decimal eur) => Math.Clamp(Math.Round(eur, 2, MidpointRounding.AwayFromZero), MinCostCap, MaxCostCap);

    public static string Format(decimal eur) => eur.ToString("0.00", CultureInfo.InvariantCulture);

    internal const string LabelKeyRule =
        "a Hetzner label key is an optional DNS-subdomain prefix and '/', then a name of at most 63 characters of [A-Za-z0-9._-] that begins and ends alphanumeric; hetzner.cloud/ is reserved, aip-* is the platform's own.";

    private static readonly System.Text.RegularExpressions.Regex LabelKeyName = new(@"^[A-Za-z0-9]([A-Za-z0-9._-]{0,61}[A-Za-z0-9])?$");
    private static readonly System.Text.RegularExpressions.Regex DnsSubdomain = new(@"^[a-z0-9]([a-z0-9-]{0,61}[a-z0-9])?(\.[a-z0-9]([a-z0-9-]{0,61}[a-z0-9])?)*$");

    /// <summary>A key Hetzner accepts on a label (its API documentation, "Labels").</summary>
    public static bool IsLabelKey(string key)
    {
        var slash = key.LastIndexOf('/');
        if (slash < 0) return LabelKeyName.IsMatch(key);
        var prefix = key[..slash];
        return prefix.Length is > 0 and <= 253 && DnsSubdomain.IsMatch(prefix) && prefix != "hetzner.cloud"
            && LabelKeyName.IsMatch(key[(slash + 1)..]);
    }

    /// <summary>A Hetzner label value: at most 63 of <c>[a-z0-9._-]</c>, starting and ending alphanumeric.</summary>
    public static string LabelValue(string value)
    {
        var chars = value.Trim().ToLowerInvariant().Select(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '.' or '_' or '-' ? c : '-').ToArray();
        var s = new string(chars);
        if (s.Length > 63) s = s[..54] + "-" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)))[..8];
        s = s.Trim('-', '.', '_');
        return s.Length == 0 ? "x" : s;
    }
}

/// <summary>Operator actions a native provider may offer beyond the seam (admin-only, never a key value).</summary>
public interface INativeKeyAdmin
{
    /// <summary>Rotates the provider-owned keys of the upstream now. Returns how many were rotated.</summary>
    Task<int> RotateAsync(UpstreamConfig upstream, CancellationToken ct);

    /// <summary>What the upstream metered per provider-owned key, for reconciliation. Null when it cannot say.</summary>
    Task<JsonObject?> ReportAsync(UpstreamConfig upstream, CancellationToken ct);
}
