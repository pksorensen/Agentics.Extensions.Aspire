using System.Security.Cryptography;
using System.Text;

namespace AIPlatform.Emulator.Native;

/// <summary>
/// Keeps the upstreams' native keys in step with the platform's credentials. The control plane calls it after
/// it changed its own state (mint, grant change, suspend, resume, revoke); a background loop repairs what a
/// failed call left behind, deletes the native keys of expired credentials, and copies usage from upstreams the
/// platform does not meter itself (<c>passthrough</c>). The data plane asks it which key to present upstream.
/// </summary>
public sealed class NativeKeys : BackgroundService
{
    private readonly EmulatorConfig _config;
    private readonly PlatformStore _store;
    private readonly LimitWindows _windows;
    private readonly ILogger<NativeKeys> _log;
    private readonly Dictionary<string, INativeKeyProvider> _byUpstream = new(StringComparer.Ordinal);
    private readonly List<UpstreamConfig> _managed = [];
    private readonly List<UpstreamConfig> _maintained = [];
    private readonly SemaphoreSlim _sync = new(1, 1);

    public NativeKeys(EmulatorConfig config, PlatformStore store, LimitWindows windows, IEnumerable<INativeKeyProvider> providers, ILogger<NativeKeys> log)
    {
        (_config, _store, _windows, _log) = (config, store, windows, log);
        var byKind = new Dictionary<string, INativeKeyProvider>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in providers) byKind[p.Kind] = p;
        foreach (var upstream in config.Upstreams)
        {
            var kind = upstream.Native?.Kind ?? NoneProvider.ProviderKind;
            if (!byKind.TryGetValue(kind, out var provider))
                throw new InvalidOperationException($"Upstream '{upstream.Id}' names native kind '{kind}'. Known: {string.Join(", ", byKind.Keys.Order(StringComparer.Ordinal))}.");
            var caps = provider.CapabilitiesFor(upstream);
            if (upstream.Native is { IsCaller: true } && !(caps.PerCredentialKeys && caps.CallerChosenKey))
                throw new InvalidOperationException($"Upstream '{upstream.Id}' asks for native.keys 'caller', but '{kind}' cannot take a key value chosen by the platform.");
            _byUpstream[upstream.Id] = provider;
            if (caps.PerCredentialKeys) _managed.Add(upstream);
            if (caps.Maintained) _maintained.Add(upstream);
        }
        // An operator's requestFields may not relax a rule that is the platform's own: stopped here, not per request.
        foreach (var upstream in config.Upstreams)
        {
            if (upstream.OperatorFieldRules.Count == 0 && upstream.OperatorForwardedFields.Count == 0) continue;
            foreach (var model in config.Models.Where(m => config.FindUpstream(m.Upstream)?.Id == upstream.Id))
                foreach (var protocol in model.Protocols)
                {
                    var locked = OwnRules(upstream, protocol, model).Where(r => r.Locked).Select(r => r.Path).ToHashSet(StringComparer.Ordinal);
                    var touched = upstream.OperatorFieldRules.Select(r => r.Path).Concat(upstream.OperatorForwardedFields)
                        .Where(p => AppliesTo(upstream, p, protocol)).FirstOrDefault(locked.Contains);
                    if (touched is not null)
                        throw new InvalidOperationException(
                            $"Upstream '{upstream.Id}' requestFields '{touched}': the platform sets this member itself for '{model.Id}' over {protocol} (an attribution id, or a value derived from the model's declared geography); an operator rule cannot change it.");
                }
        }
    }

    /// <summary>The compliance rules of one request (<see cref="RequestFields"/>): the protocol's baseline, the
    /// provider's, and the operator's <c>requestFields</c> for this upstream and protocol.</summary>
    public IReadOnlyList<FieldRule> RequestFieldsFor(UpstreamConfig upstream, string protocol, ModelConfig model) =>
        RulesFor(ProviderOf(upstream), upstream, protocol, model);

    /// <summary><see cref="RequestFieldsFor"/> for a given provider: what a provider that enforces the rules itself
    /// (API Management) writes into its policy.</summary>
    public static IReadOnlyList<FieldRule> RulesFor(INativeKeyProvider provider, UpstreamConfig upstream, string protocol, ModelConfig model) =>
        RequestFields.Merge(RequestFields.Baseline(protocol), OwnRules(provider, upstream, protocol, model),
            upstream.OperatorFieldRules.Where(r => AppliesTo(upstream, r.Path, protocol)),
            upstream.OperatorForwardedFields.Where(p => AppliesTo(upstream, p, protocol)).ToHashSet(StringComparer.Ordinal));

    private IEnumerable<FieldRule> OwnRules(UpstreamConfig upstream, string protocol, ModelConfig model) => OwnRules(ProviderOf(upstream), upstream, protocol, model);

    private static IEnumerable<FieldRule> OwnRules(INativeKeyProvider provider, UpstreamConfig upstream, string protocol, ModelConfig model)
    {
        var owned = provider.CapabilitiesFor(upstream).PlatformOwnedBodyFields ?? [];
        return RequestFields.Baseline(protocol).Where(r => r.Locked)
            .Concat(provider.RequestFields(upstream, protocol, model))
            .Concat(owned.Select(f => FieldRule.Strip(f, RequestFields.AttributionReason, locked: true)));
    }

    private static bool AppliesTo(UpstreamConfig upstream, string path, string protocol) =>
        !upstream.OperatorFieldProtocols.TryGetValue(path, out var only) || only.Contains(protocol);

    public INativeKeyProvider ProviderOf(UpstreamConfig upstream) => _byUpstream[upstream.Id];

    /// <summary>What the upstream's provider can do for this upstream (<see cref="INativeKeyProvider.CapabilitiesFor"/>).</summary>
    public NativeCapabilities CapabilitiesOf(UpstreamConfig upstream) => ProviderOf(upstream).CapabilitiesFor(upstream);

    /// <summary>Upstreams that hold a key per credential. Empty with only <c>none</c>: then nothing here does anything.</summary>
    public IReadOnlyList<UpstreamConfig> Managed => _managed;

    public DateTimeOffset? LastSyncUtc { get; private set; }

    /// <summary>A passthrough upstream reports usage, read by the loop: its tokens reach the ledger late.</summary>
    public bool ReportsUsageLate => _managed.Any(u => u.IsPassthrough && CapabilitiesOf(u).Usage);

    /// <summary>The start of the last pass that read every such upstream's usage without a failure, or of the oldest
    /// request then in flight if earlier (spec §14.2 [D14-1]). Null before the first such pass.</summary>
    public DateTimeOffset? UsageCompleteThrough { get; private set; }

    /// <summary>The limits a platform component counts at the request for this upstream, on the passthrough plane
    /// (<see cref="NativeCapabilities.CountedLimits"/>), for <see cref="Grants.Compute"/>.</summary>
    public IReadOnlyCollection<string>? CountedLimits(UpstreamConfig upstream) =>
        _byUpstream.ContainsKey(upstream.Id) ? CapabilitiesOf(upstream).CountedLimits : null;

    /// <summary>Puts the upstream's key on a request, in the header the upstream's API reads: the provider's
    /// <see cref="NativeCapabilities.KeyHeader"/>, else <c>Authorization: Bearer</c> (and <c>x-api-key</c> on the
    /// Messages path, which is what Anthropic SDK-shaped services read).</summary>
    public void AddKey(HttpRequestMessage message, UpstreamConfig upstream, string key, bool anthropic)
    {
        var caps = CapabilitiesOf(upstream);
        if (caps.KeyHeader is { Length: > 0 } header)
        {
            message.Headers.TryAddWithoutValidation(header, key);
            return;
        }
        message.Headers.TryAddWithoutValidation("Authorization", "Bearer " + key);
        if (anthropic && !caps.BearerOnly) message.Headers.TryAddWithoutValidation("x-api-key", key);
    }

    /// <summary>A response header that names the upstream and must not reach the caller (spec §9.8).</summary>
    public bool UpstreamOnly(UpstreamConfig upstream, string header) =>
        upstream.UpstreamOnlyHeaders.Any(p => header.StartsWith(p, StringComparison.OrdinalIgnoreCase))
        || CapabilitiesOf(upstream).UpstreamOnlyHeaderPrefixes is { } prefixes
        && prefixes.Any(p => header.StartsWith(p, StringComparison.OrdinalIgnoreCase));

    /// <summary>A caller request header may go upstream: true unless the provider keeps an allowlist without it.</summary>
    public bool ForwardsRequestHeader(UpstreamConfig upstream, string header) =>
        (CapabilitiesOf(upstream).ForwardedRequestHeaders is not { } allowed || allowed.Contains(header, StringComparer.OrdinalIgnoreCase))
        && CapabilitiesOf(upstream).DroppedRequestHeaders?.Contains(header, StringComparer.OrdinalIgnoreCase) != true;

    /// <summary>An upstream response header may reach the caller: true unless the provider keeps an allowlist without it.</summary>
    public bool RelaysResponseHeader(UpstreamConfig upstream, string header) =>
        CapabilitiesOf(upstream).RelayedResponseHeaders is not { } allowed || allowed.Contains(header, StringComparer.OrdinalIgnoreCase);

    /// <summary>The native key value of a credential, derived, so nothing is stored and a lost upstream can be refilled.</summary>
    public string Derive(UpstreamConfig upstream, string credentialId) =>
        CapabilitiesOf(upstream).DerivedKeyPrefix
        + Ids.Base64Url(HMACSHA256.HashData(_store.UpstreamSecret, Encoding.UTF8.GetBytes(upstream.Id + "\n" + credentialId)));

    /// <summary>
    /// The key the data plane presents to <paramref name="upstream"/> for this credential: the shared platform
    /// key (<c>none</c>), the credential's native key (<c>mirrored</c>), or null for <c>caller</c>, where the
    /// caller's own credential header goes upstream as it came.
    /// </summary>
    public string? KeyFor(UpstreamConfig upstream, CredentialRecord credential)
    {
        var caps = CapabilitiesOf(upstream);
        if (!caps.PerCredentialKeys) return caps.ProviderPicksKey ? ProviderOf(upstream).PickKey(upstream, credential) : upstream.ApiKey;
        if (upstream.Native!.IsCaller) return null;
        lock (_store.Gate)
            return credential.Native?.GetValueOrDefault(upstream.Id)?.Secret is { Length: > 0 } secret ? secret : Derive(upstream, credential.Id);
    }

    /// <summary>The key the data plane presents upstream, or why there is none. <c>Value</c> null and
    /// <c>Refusal</c> null: <c>keys: caller</c>, the caller's own header goes on. <c>Refusal</c> is a message for
    /// the caller (never a key, never an upstream id): the platform answers 502 rather than present a key that
    /// cannot work, e.g. a derived value to an upstream that chooses its own, or none at all.</summary>
    public async Task<(string? Value, string? Refusal)> ResolveAsync(UpstreamConfig upstream, CredentialRecord credential, CancellationToken ct)
    {
        var caps = CapabilitiesOf(upstream);
        if (!caps.PerCredentialKeys)
        {
            if (!caps.ProviderPicksKey)
                return upstream.ApiKey is { Length: > 0 } shared ? (shared, null) : (null, "The model service is not configured with a key.");
            var provider = ProviderOf(upstream);
            var picked = provider.PickKey(upstream, credential);
            if (picked is null && caps.Maintained)
            {
                // The first request before the loop's first pass, or every key of the pool was refused: once now.
                try { await provider.MaintainAsync(upstream, ct); }
                catch (Exception e) when (e is not OperationCanceledException || e is TaskCanceledException)
                {
                    _log.LogWarning("Native keys at {Upstream}: maintain failed: {Message}", upstream.Id, e.Message);
                }
                picked = provider.PickKey(upstream, credential);
            }
            return picked is { Length: > 0 } ? (picked, null) : (null, "The model service has no key available for the platform right now.");
        }
        if (upstream.Native!.IsCaller) return (null, null);
        if (caps.CallerChosenKey) return (KeyFor(upstream, credential), null);

        // The upstream chooses the value: only a stored one can work.
        NativeKeyState? state;
        lock (_store.Gate) state = State(credential, upstream);
        if (state is { Secret.Length: > 0, Removed: false }) return (state.Secret, null);
        if (state?.Unavailable is { } why && state.UnavailableAt is { } at && DateTimeOffset.UtcNow - at < UnavailableBackoff) return (null, why);
        try { await EnsureAsync(upstream, credential, null, ct); }
        catch (NativeKeyUnavailableException e) { return (null, e.Message); }
        catch (Exception e) when (e is not OperationCanceledException || e is TaskCanceledException)
        {
            _log.LogWarning("Native keys at {Upstream}: mint on first use failed: {Message}", upstream.Id, e.Message);
            return (null, "The model service could not issue a key for this registration.");
        }
        lock (_store.Gate) state = State(credential, upstream);
        return state is { Secret.Length: > 0 } ? (state.Secret, null) : (null, "The model service could not issue a key for this registration.");
    }

    /// <summary>How long a key the upstream would not issue is not asked for again by the data plane.</summary>
    internal static TimeSpan UnavailableBackoff { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>The upstream refused the key the data plane presented. Returns true when a repaired key is worth one
    /// more try: a per-credential key is minted again; a picked key goes back to its provider.</summary>
    public async Task<bool> RefusedAsync(UpstreamConfig upstream, CredentialRecord credential, string? key, UpstreamRefusal refusal, CancellationToken ct)
    {
        var caps = CapabilitiesOf(upstream);
        if (caps.ProviderPicksKey && !caps.PerCredentialKeys)
            return key is not null && await ProviderOf(upstream).KeyRefusedAsync(upstream, key, refusal, ct);
        if (refusal.Kind != UpstreamRefusalKind.KeyRejected || !caps.PerCredentialKeys || upstream.Native!.IsCaller) return false;
        string? keyId;
        lock (_store.Gate) keyId = State(credential, upstream)?.KeyId;
        if (!await ProviderOf(upstream).ShouldRepairAsync(upstream, keyId, ct)) return false;
        try
        {
            await EnsureAsync(upstream, credential, null, ct);
            return true;
        }
        catch (NativeKeyUnavailableException) { return false; }
    }

    // ---- hooks: called by the control plane after its own state is saved, outside the store's lock ----

    /// <summary>A credential was minted (spec §8.8.1). <paramref name="platformKey"/> is the one moment the
    /// platform holds the key value; <c>keys: caller</c> registers it natively here.</summary>
    /// <para>Returns when the key works at every upstream, when an upstream takes a moment to accept a new native
    /// key (<see cref="NativeKey.ReadyAt"/>); null when it works at once. The mint answer carries it as <c>readyAt</c>.</para>
    /// <para>A key that cannot be delivered is not minted [D9.8-16]: when the native key at an upstream the
    /// registration's grant resolves to cannot be created, the answer is a <see cref="NativeFailure"/> and the caller
    /// revokes the credential. An upstream the grant does not resolve to never fails a mint (the loop tries again).</para>
    public async Task<(DateTimeOffset? ReadyAt, NativeFailure? Failure)> MintedAsync(CredentialRecord credential, string platformKey, CancellationToken ct)
    {
        var resolved = Resolved(credential.RegistrationKey);
        foreach (var upstream in _managed)
        {
            Task Ensure() => EnsureAsync(upstream, credential, upstream.Native!.IsCaller ? platformKey : null, ct);
            if (!resolved.Contains(upstream)) { await Guard(upstream, "mint", Ensure); continue; }
            if (await Required(upstream, "mint", Ensure) is { } failure) return (null, failure);
        }
        return (ReadyAt([credential]), null);
    }

    /// <summary>The managed upstreams the registration's grant resolves to: the upstreams of its roles' models,
    /// whatever the grant's status.</summary>
    private HashSet<UpstreamConfig> Resolved(string registration)
    {
        lock (_store.Gate)
        {
            var reg = _store.Registration(registration);
            return reg is null ? [] : reg.Roles.Values.Select(r => _config.FindModel(r.Model)).Where(m => m is not null)
                .Select(m => _config.FindUpstream(m!.Upstream)).Where(u => u is not null && _managed.Contains(u)).Select(u => u!).ToHashSet();
        }
    }

    /// <summary>How long a caller is asked to wait after <c>upstream_capacity_exhausted</c>.</summary>
    internal static int CapacityRetryAfterSeconds { get; set; } = 60;

    /// <summary>Runs a provider call whose failure fails the platform's answer: <c>503 upstream_capacity_exhausted</c>
    /// when the upstream allows no further credentials, else <c>502 upstream_unavailable</c>. Null on success. The
    /// message names neither the upstream nor anything it said beyond a provider's caller-safe reason.</summary>
    private async Task<NativeFailure?> Required(UpstreamConfig upstream, string what, Func<Task> act)
    {
        try { await act(); return null; }
        catch (NativeKeyUnavailableException e) when (e.CapacityExhausted)
        {
            _log.LogWarning("Native keys at {Upstream}: {What} refused, the upstream allows no further credentials: {Message}", upstream.Id, what, e.Message);
            return new NativeFailure(503, "upstream_capacity_exhausted", e.Message, CapacityRetryAfterSeconds);
        }
        catch (NativeKeyUnavailableException e)
        {
            _log.LogWarning("Native keys at {Upstream}: {What} failed: {Message}", upstream.Id, what, e.Message);
            return new NativeFailure(502, "upstream_unavailable", e.Message, null);
        }
        catch (Exception e) when (e is not OperationCanceledException || e is TaskCanceledException)
        {
            _log.LogWarning("Native keys at {Upstream}: {What} failed: {Message}", upstream.Id, what, e.Message);
            return new NativeFailure(502, "upstream_unavailable", "The model service could not issue a key for this registration right now.", null);
        }
    }

    /// <summary>The latest <see cref="NativeKeyState.ReadyAt"/> still ahead among these credentials' native keys.</summary>
    private DateTimeOffset? ReadyAt(IEnumerable<CredentialRecord> credentials)
    {
        var now = DateTimeOffset.UtcNow;
        lock (_store.Gate)
        {
            var ahead = credentials.SelectMany(c => _managed.Select(u => State(c, u)?.ReadyAt))
                .Where(r => r is { } at && at > now).Select(r => r!.Value).ToList();
            return ahead.Count == 0 ? null : ahead.Max();
        }
    }

    /// <summary>How long until the upstream accepts this credential's native key; null when it does now. The data
    /// plane answers <c>503 credential_not_ready</c> with <c>Retry-After</c> until then (spec §8.8.1).</summary>
    public TimeSpan? NotReadyFor(UpstreamConfig upstream, CredentialRecord credential)
    {
        if (!_managed.Contains(upstream)) return null;
        DateTimeOffset? at;
        lock (_store.Gate) at = State(credential, upstream) is { Removed: false } s ? s.ReadyAt : null;
        var left = at - DateTimeOffset.UtcNow;
        return left > TimeSpan.Zero ? left : null;
    }

    /// <summary>The longest a resume waits for re-minted native keys to be accepted (spec §8.8.1: readyAt SHOULD be
    /// at most 30 s after the mint).</summary>
    internal static TimeSpan ResumeReadyWait { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>The grant changed (spec §8.7): models and limits are pushed to every live credential's native key.</summary>
    public Task GrantChangedAsync(string registration, CancellationToken ct) => ForRegistration(registration, async (upstream, credential) =>
    {
        // A caller-keyed native key that was never registered cannot be created now: only its hash is known.
        if (upstream.Native!.IsCaller && State(credential, upstream) is null) return;
        await EnsureAsync(upstream, credential, null, ct);
    }, "grant");

    /// <summary>The registration was suspended, or approved (spec §8.10): the native keys follow the platform's state.
    /// A resume goes through <see cref="ResumingAsync"/> and <see cref="ResumedAsync"/> instead.</summary>
    public Task SuspensionChangedAsync(string registration, CancellationToken ct) =>
        ForRegistration(registration, (upstream, credential) => SetBlockedAsync(upstream, credential, null, ct), "suspend");

    /// <summary>Before a suspended registration is resumed (spec §8.10): its native keys are recreated or unblocked
    /// while the platform still refuses it. A failure at an upstream the grant resolves to is the resume's answer
    /// (<c>502 upstream_unavailable</c>, or <c>503 upstream_capacity_exhausted</c> with <c>Retry-After</c>); what
    /// was unblocked is blocked again (best effort) and the registration stays suspended. Null: go ahead.</summary>
    public async Task<NativeFailure?> ResumingAsync(string registration, CancellationToken ct)
    {
        if (_managed.Count == 0) return null;
        var resolved = Resolved(registration);
        List<CredentialRecord> live;
        var now = DateTimeOffset.UtcNow;
        lock (_store.Gate) live = _store.Doc.Credentials.Where(c => c.RegistrationKey == registration && c.IsLive(now)).ToList();
        foreach (var upstream in _managed)
            foreach (var credential in live)
            {
                Task Unblock() => SetBlockedAsync(upstream, credential, false, ct);
                if (!resolved.Contains(upstream)) { await Guard(upstream, "resume", Unblock); continue; }
                if (await Required(upstream, "resume", Unblock) is not { } failure) continue;
                await SuspensionChangedAsync(registration, ct);   // still suspended: block again what was unblocked
                return failure;
            }
        return null;
    }

    /// <summary>After a resume was saved (spec §8.10): returns once the registration's native keys are accepted
    /// again. An upstream that re-mints on resume may take a moment (<see cref="NativeKey.ReadyAt"/>), and the
    /// resume has no <c>readyAt</c> of its own to tell the caller.</summary>
    public async Task ResumedAsync(string registration, CancellationToken ct)
    {
        bool blocked;
        List<CredentialRecord> live;
        var now = DateTimeOffset.UtcNow;
        lock (_store.Gate)
        {
            blocked = Blocked(_store.Registration(registration));
            live = _store.Doc.Credentials.Where(c => c.RegistrationKey == registration && c.IsLive(now)).ToList();
        }
        if (blocked || ReadyAt(live) is not { } ready) return;
        var wait = ready - DateTimeOffset.UtcNow;
        if (wait > ResumeReadyWait) wait = ResumeReadyWait;
        if (wait > TimeSpan.Zero) await Task.Delay(wait, ct);
    }

    /// <summary>Blocks or unblocks one credential's native key: by the registration's state, or
    /// <paramref name="blockedOverride"/> (a resume unblocks before the platform lifts its own suspension).</summary>
    private async Task SetBlockedAsync(UpstreamConfig upstream, CredentialRecord credential, bool? blockedOverride, CancellationToken ct)
    {
        var provider = ProviderOf(upstream);
        bool blocked;
        NativeKeyState? state;
        lock (_store.Gate)
        {
            // As in EnsureAsync: a pending registration is never unblocked, whatever a resume asks for.
            var reg = _store.Registration(credential.RegistrationKey);
            blocked = blockedOverride is { } forced && !(reg is null || reg.Status == "pending") ? forced : Blocked(reg);
            state = State(credential, upstream);
        }
        if (state is null || !CapabilitiesOf(upstream).Suspend)
        {
            if (state is not null || !upstream.Native!.IsCaller) await EnsureAsync(upstream, credential, null, ct, blockedOverride);
            return;
        }
        var key = Ref(upstream, credential, state);
        if (blocked) await provider.SuspendAsync(key, ct); else await provider.ResumeAsync(key, ct);
        lock (_store.Gate) { state.Blocked = blocked; _store.Save(); }
    }

    /// <summary>The credential was revoked (spec §8.8.3).</summary>
    public async Task RevokedAsync(CredentialRecord credential, CancellationToken ct)
    {
        foreach (var upstream in _managed)
            await Guard(upstream, "revoke", () => RemoveAsync(upstream, credential, ct));
    }

    /// <summary>Mints or re-scopes one credential's native key at one upstream. Also the data plane's answer to an
    /// upstream that no longer knows a mirrored key.</summary>
    /// <para><paramref name="blockedOverride"/>: block or unblock whatever the registration's state says (a resume
    /// unblocks before the platform lifts its own suspension). A pending registration is never unblocked.</para>
    public async Task EnsureAsync(UpstreamConfig upstream, CredentialRecord credential, string? callerKey, CancellationToken ct, bool? blockedOverride = null)
    {
        var provider = ProviderOf(upstream);
        NativeKeyRequest request;
        lock (_store.Gate)
        {
            var reg = _store.Registration(credential.RegistrationKey);
            var state = State(credential, upstream);
            var models = reg is null || reg.Status != "active" ? [] : reg.Roles.Values
                .Select(r => _config.FindModel(r.Model)).Where(m => m is not null && _config.FindUpstream(m.Upstream) == upstream)
                .Select(m => m!).DistinctBy(m => m.Id).ToList();
            // keys: caller after the mint: the platform holds only the hash, so the provider updates by KeyId.
            var key = upstream.Native!.IsCaller ? callerKey ?? "" : state?.Secret ?? Derive(upstream, credential.Id);
            request = new NativeKeyRequest(upstream, credential.Id, key, state?.KeyId,
                credential.Project, credential.App, credential.Stage, credential.Holder, credential.Developer,
                models.Select(m => m.Deployment).Distinct(StringComparer.Ordinal).ToList(), models.Select(m => m.Id).ToList(),
                reg?.Limits.TokensPerMinute ?? 0, reg?.Limits.TokensPerMonth ?? 0, credential.ExpiresAt,
                blockedOverride is { } forced && !(reg is null || reg.Status == "pending") ? forced : Blocked(reg),
                new Dictionary<string, string>(reg?.Context ?? [], StringComparer.Ordinal));
        }
        NativeKey native;
        try { native = await provider.EnsureAsync(request, ct); }
        catch (NativeKeyUnavailableException e)
        {
            // Remembered, so the data plane refuses with the reason instead of asking the upstream on every request.
            lock (_store.Gate)
            {
                credential.Native ??= new(StringComparer.Ordinal);
                var failed = credential.Native.GetValueOrDefault(upstream.Id) ?? new NativeKeyState();
                failed.Unavailable = e.Message;
                failed.UnavailableAt = DateTimeOffset.UtcNow;
                credential.Native[upstream.Id] = failed;
                _store.Save();
            }
            throw;
        }
        lock (_store.Gate)
        {
            credential.Native ??= new(StringComparer.Ordinal);
            var state = credential.Native.GetValueOrDefault(upstream.Id) ?? new NativeKeyState();
            state.KeyId = native.KeyId;
            state.ReadyAt = native.ReadyAt;
            // Stored only when the upstream chose the value: a derived key is recomputed, a caller's key is never kept.
            // Compared with the derived value, not with request.Key: on a re-scope request.Key is the stored secret,
            // and an upstream that shows a key once can only answer "unchanged" by returning it.
            state.Secret = upstream.Native!.IsCaller || native.Secret == Derive(upstream, credential.Id) ? null : native.Secret;
            state.Blocked = request.Blocked;
            state.Removed = false;
            state.Unavailable = null;
            state.UnavailableAt = null;
            credential.Native[upstream.Id] = state;
            _store.Save();
        }
    }

    private async Task RemoveAsync(UpstreamConfig upstream, CredentialRecord credential, CancellationToken ct)
    {
        NativeKeyState? state;
        lock (_store.Gate) state = State(credential, upstream);
        if (state is null || state.Removed) return;
        await ProviderOf(upstream).RevokeAsync(Ref(upstream, credential, state), ct);
        lock (_store.Gate) { state.Removed = true; state.Secret = null; _store.Save(); }
    }

    // ---- reconcile ----

    /// <summary>One pass: mint what is missing, delete what is dead, copy usage from passthrough upstreams.</summary>
    public async Task SyncAsync(CancellationToken ct)
    {
        if (_managed.Count == 0 && _maintained.Count == 0) { LastSyncUtc = DateTimeOffset.UtcNow; return; }
        await _sync.WaitAsync(ct);
        try
        {
            foreach (var upstream in _maintained)
                await Guard(upstream, "maintain", () => ProviderOf(upstream).MaintainAsync(upstream, ct));
            var now = DateTimeOffset.UtcNow;
            // What this pass can vouch for (spec §14.2 [D14-1]): requests that had ended when it started. One still in
            // flight then is reported by the upstream only after it ends, so the next pass covers it.
            var watermark = _windows.OldestInFlight() is { } inFlight && inFlight < now ? inFlight : now;
            var copied = true;
            List<CredentialRecord> live, dead;
            lock (_store.Gate)
            {
                live = _store.Doc.Credentials.Where(c => c.IsLive(now)).ToList();
                dead = _store.Doc.Credentials.Where(c => !c.IsLive(now) && c.Native is { } n && n.Values.Any(s => !s.Removed)).ToList();
            }
            foreach (var upstream in _managed)
            {
                foreach (var c in live)
                {
                    NativeKeyState? state;
                    lock (_store.Gate) state = State(c, upstream);
                    // A key the upstream would not issue is asked for again, at the loop's pace.
                    if ((state is null || state is { KeyId.Length: 0, Unavailable: not null }) && !upstream.Native!.IsCaller)
                        await Guard(upstream, "reconcile", () => EnsureAsync(upstream, c, null, ct));
                    if (upstream.IsPassthrough && CapabilitiesOf(upstream).Usage)
                    {
                        var read = false;
                        copied &= await Guard(upstream, "usage", async () => read = await CopyUsageAsync(upstream, c, now, ct)) && read;
                    }
                }
                foreach (var c in dead) await Guard(upstream, "expire", () => RemoveAsync(upstream, c, ct));
            }
            if (copied) UsageCompleteThrough = watermark;
            LastSyncUtc = DateTimeOffset.UtcNow;
        }
        finally { _sync.Release(); }
    }

    /// <summary>Appends what the upstream metered since the last pass to the platform's ledger (spec §14.1), and
    /// to the limit windows, so the platform's own limits (§9.7) bite, late, in passthrough too.</summary>
    /// <returns>False when the upstream's usage could not be read.</returns>
    private async Task<bool> CopyUsageAsync(UpstreamConfig upstream, CredentialRecord credential, DateTimeOffset now, CancellationToken ct)
    {
        NativeKeyState? state;
        lock (_store.Gate) state = State(credential, upstream);
        if (state is null || state.Removed) return true;
        // Totals since the credential was minted; the difference to what was copied before is new.
        var rows = await ProviderOf(upstream).UsageAsync(Ref(upstream, credential, state), credential.CreatedAt, ct);
        if (rows is null) return false;
        foreach (var row in rows)
        {
            long[] seen;
            lock (_store.Gate) seen = (state.UsageSeen ??= new(StringComparer.Ordinal)).GetValueOrDefault(row.UpstreamModel) ?? new long[4];
            long[] total = [row.Requests, row.InputTokens, row.OutputTokens, row.CachedInputTokens];
            var delta = total.Zip(seen, (t, s) => Math.Max(0, t - s)).ToArray();
            if (delta.All(d => d == 0)) continue;
            var model = _config.Models.FirstOrDefault(m => _config.FindUpstream(m.Upstream) == upstream && m.Deployment == row.UpstreamModel);
            var record = new UsageRecord
            {
                Ts = now, Project = credential.Project, App = credential.App, Stage = credential.Stage, Developer = credential.Developer,
                CredentialId = credential.Id, PlatformModel = model?.Id ?? row.UpstreamModel, Geography = string.Join(",", model?.Geography ?? []),
                Requests = delta[0], InputTokens = delta[1], OutputTokens = delta[2], CachedInputTokens = delta[3],
            };
            _windows.Add(credential.RegistrationKey, record.InputTokens + record.OutputTokens, now);
            _store.AppendUsage(record);
            lock (_store.Gate) { state.UsageSeen![row.UpstreamModel] = total; _store.Save(); }
        }
        return true;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (_managed.Count == 0 && _maintained.Count == 0) return;
        while (!stoppingToken.IsCancellationRequested)
        {
            try { await SyncAsync(stoppingToken); }
            catch (Exception e) when (e is not OperationCanceledException) { _log.LogWarning("Native key sync failed: {Message}", e.Message); }
            try { await Task.Delay(TimeSpan.FromSeconds(_config.MirrorIntervalSeconds), stoppingToken); }
            catch (OperationCanceledException) { }
        }
    }

    // ---- helpers ----

    private static bool Blocked(RegistrationRecord? reg) => reg is null || reg.Suspended || reg.Status == "pending";

    private static NativeKeyState? State(CredentialRecord credential, UpstreamConfig upstream) => credential.Native?.GetValueOrDefault(upstream.Id);

    private NativeKeyRef Ref(UpstreamConfig upstream, CredentialRecord credential, NativeKeyState state) =>
        new(upstream, credential.Id, state.KeyId, upstream.Native!.IsCaller ? "" : state.Secret ?? Derive(upstream, credential.Id));

    private async Task ForRegistration(string registration, Func<UpstreamConfig, CredentialRecord, Task> act, string what)
    {
        if (_managed.Count == 0) return;
        List<CredentialRecord> live;
        var now = DateTimeOffset.UtcNow;
        lock (_store.Gate) live = _store.Doc.Credentials.Where(c => c.RegistrationKey == registration && c.IsLive(now)).ToList();
        foreach (var upstream in _managed)
            foreach (var credential in live)
                await Guard(upstream, what, () => act(upstream, credential));
    }

    /// <summary>A provider that fails does not fail the platform's own answer: the platform refuses a revoked or
    /// suspended credential itself, and the loop tries the upstream again. The exception is a mint or a resume at an
    /// upstream the grant resolves to (<see cref="Required"/>).</summary>
    private async Task<bool> Guard(UpstreamConfig upstream, string what, Func<Task> act)
    {
        try { await act(); return true; }
        // Everything but the host stopping: an adapter that trips over an admin answer it did not expect must not
        // turn a mint into a 500 after the key was saved (it is shown once, spec §8.8.1). The loop tries again.
        catch (Exception e) when (e is not OperationCanceledException || e is TaskCanceledException)
        {
            _log.LogWarning("Native keys at {Upstream}: {What} failed: {Message}", upstream.Id, what, e.Message);
            return false;
        }
    }
}

/// <summary>Why a mint or a resume failed at an upstream (spec §8.8.1 [D9.8-16], §8.10): the status and L2 code to
/// answer with, a message for the caller (no upstream id, no secret), and <c>Retry-After</c> when there is one.</summary>
public sealed record NativeFailure(int Status, string Code, string Message, int? RetryAfterSeconds);
