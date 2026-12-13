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
            if (upstream.Native is { IsCaller: true } && !(provider.Capabilities.PerCredentialKeys && provider.Capabilities.CallerChosenKey))
                throw new InvalidOperationException($"Upstream '{upstream.Id}' asks for native.keys 'caller', but '{kind}' cannot take a key value chosen by the platform.");
            _byUpstream[upstream.Id] = provider;
            if (provider.Capabilities.PerCredentialKeys) _managed.Add(upstream);
        }
    }

    public INativeKeyProvider ProviderOf(UpstreamConfig upstream) => _byUpstream[upstream.Id];

    /// <summary>Upstreams that hold a key per credential. Empty with only <c>none</c>: then nothing here does anything.</summary>
    public IReadOnlyList<UpstreamConfig> Managed => _managed;

    public DateTimeOffset? LastSyncUtc { get; private set; }

    /// <summary>Puts the upstream's key on a request, in the header the upstream's API reads: the provider's
    /// <see cref="NativeCapabilities.KeyHeader"/>, else <c>Authorization: Bearer</c> (and <c>x-api-key</c> on the
    /// Messages path, which is what Anthropic SDK-shaped services read).</summary>
    public void AddKey(HttpRequestMessage message, UpstreamConfig upstream, string key, bool anthropic)
    {
        if (ProviderOf(upstream).Capabilities.KeyHeader is { Length: > 0 } header)
        {
            message.Headers.TryAddWithoutValidation(header, key);
            return;
        }
        message.Headers.TryAddWithoutValidation("Authorization", "Bearer " + key);
        if (anthropic) message.Headers.TryAddWithoutValidation("x-api-key", key);
    }

    /// <summary>A response header that names the upstream and must not reach the caller (spec §9.8).</summary>
    public bool UpstreamOnly(UpstreamConfig upstream, string header) =>
        upstream.UpstreamOnlyHeaders.Any(p => header.StartsWith(p, StringComparison.OrdinalIgnoreCase))
        || ProviderOf(upstream).Capabilities.UpstreamOnlyHeaderPrefixes is { } prefixes
        && prefixes.Any(p => header.StartsWith(p, StringComparison.OrdinalIgnoreCase));

    /// <summary>The native key value of a credential, derived, so nothing is stored and a lost upstream can be refilled.</summary>
    public string Derive(UpstreamConfig upstream, string credentialId) =>
        ProviderOf(upstream).Capabilities.DerivedKeyPrefix
        + Ids.Base64Url(HMACSHA256.HashData(_store.UpstreamSecret, Encoding.UTF8.GetBytes(upstream.Id + "\n" + credentialId)));

    /// <summary>
    /// The key the data plane presents to <paramref name="upstream"/> for this credential: the shared platform
    /// key (<c>none</c>), the credential's native key (<c>mirrored</c>), or null for <c>caller</c>, where the
    /// caller's own credential header goes upstream as it came.
    /// </summary>
    public string? KeyFor(UpstreamConfig upstream, CredentialRecord credential)
    {
        if (!ProviderOf(upstream).Capabilities.PerCredentialKeys) return upstream.ApiKey;
        if (upstream.Native!.IsCaller) return null;
        lock (_store.Gate)
            return credential.Native?.GetValueOrDefault(upstream.Id)?.Secret ?? Derive(upstream, credential.Id);
    }

    // ---- hooks: called by the control plane after its own state is saved, outside the store's lock ----

    /// <summary>A credential was minted (spec §8.8.1). <paramref name="platformKey"/> is the one moment the
    /// platform holds the key value; <c>keys: caller</c> registers it natively here.</summary>
    public async Task MintedAsync(CredentialRecord credential, string platformKey, CancellationToken ct)
    {
        foreach (var upstream in _managed)
            await Guard(upstream, "mint", () => EnsureAsync(upstream, credential, upstream.Native!.IsCaller ? platformKey : null, ct));
    }

    /// <summary>The grant changed (spec §8.7): models and limits are pushed to every live credential's native key.</summary>
    public Task GrantChangedAsync(string registration, CancellationToken ct) => ForRegistration(registration, async (upstream, credential) =>
    {
        // A caller-keyed native key that was never registered cannot be created now: only its hash is known.
        if (upstream.Native!.IsCaller && State(credential, upstream) is null) return;
        await EnsureAsync(upstream, credential, null, ct);
    }, "grant");

    /// <summary>The registration was suspended or resumed (spec §8.10).</summary>
    public Task SuspensionChangedAsync(string registration, CancellationToken ct) => ForRegistration(registration, async (upstream, credential) =>
    {
        var provider = ProviderOf(upstream);
        bool blocked;
        NativeKeyState? state;
        lock (_store.Gate)
        {
            blocked = Blocked(_store.Registration(registration));
            state = State(credential, upstream);
        }
        if (state is null || !provider.Capabilities.Suspend)
        {
            if (state is not null || !upstream.Native!.IsCaller) await EnsureAsync(upstream, credential, null, ct);
            return;
        }
        var key = Ref(upstream, credential, state);
        if (blocked) await provider.SuspendAsync(key, ct); else await provider.ResumeAsync(key, ct);
        lock (_store.Gate) { state.Blocked = blocked; _store.Save(); }
    }, "suspend");

    /// <summary>The credential was revoked (spec §8.8.3).</summary>
    public async Task RevokedAsync(CredentialRecord credential, CancellationToken ct)
    {
        foreach (var upstream in _managed)
            await Guard(upstream, "revoke", () => RemoveAsync(upstream, credential, ct));
    }

    /// <summary>Mints or re-scopes one credential's native key at one upstream. Also the data plane's answer to an
    /// upstream that no longer knows a mirrored key.</summary>
    public async Task EnsureAsync(UpstreamConfig upstream, CredentialRecord credential, string? callerKey, CancellationToken ct)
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
                reg?.Limits.TokensPerMinute ?? 0, reg?.Limits.TokensPerMonth ?? 0, credential.ExpiresAt, Blocked(reg),
                new Dictionary<string, string>(reg?.Context ?? [], StringComparer.Ordinal));
        }
        var native = await provider.EnsureAsync(request, ct);
        lock (_store.Gate)
        {
            credential.Native ??= new(StringComparer.Ordinal);
            var state = credential.Native.GetValueOrDefault(upstream.Id) ?? new NativeKeyState();
            state.KeyId = native.KeyId;
            // Stored only when the upstream chose the value: a derived key is recomputed, a caller's key is never kept.
            // Compared with the derived value, not with request.Key: on a re-scope request.Key is the stored secret,
            // and an upstream that shows a key once can only answer "unchanged" by returning it.
            state.Secret = upstream.Native!.IsCaller || native.Secret == Derive(upstream, credential.Id) ? null : native.Secret;
            state.Blocked = request.Blocked;
            state.Removed = false;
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
        if (_managed.Count == 0) { LastSyncUtc = DateTimeOffset.UtcNow; return; }
        await _sync.WaitAsync(ct);
        try
        {
            var now = DateTimeOffset.UtcNow;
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
                    if (state is null && !upstream.Native!.IsCaller) await Guard(upstream, "reconcile", () => EnsureAsync(upstream, c, null, ct));
                    if (upstream.IsPassthrough && ProviderOf(upstream).Capabilities.Usage) await Guard(upstream, "usage", () => CopyUsageAsync(upstream, c, now, ct));
                }
                foreach (var c in dead) await Guard(upstream, "expire", () => RemoveAsync(upstream, c, ct));
            }
            LastSyncUtc = DateTimeOffset.UtcNow;
        }
        finally { _sync.Release(); }
    }

    /// <summary>Appends what the upstream metered since the last pass to the platform's ledger (spec §14.1), and
    /// to the limit windows, so the platform's own limits (§9.7) bite, late, in passthrough too.</summary>
    private async Task CopyUsageAsync(UpstreamConfig upstream, CredentialRecord credential, DateTimeOffset now, CancellationToken ct)
    {
        NativeKeyState? state;
        lock (_store.Gate) state = State(credential, upstream);
        if (state is null || state.Removed) return;
        // Totals since the credential was minted; the difference to what was copied before is new.
        var rows = await ProviderOf(upstream).UsageAsync(Ref(upstream, credential, state), credential.CreatedAt, ct);
        if (rows is null) return;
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
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (_managed.Count == 0) return;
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

    /// <summary>A provider that fails never fails the platform's own answer: the platform refuses a revoked or
    /// suspended credential itself, and the loop tries the upstream again.</summary>
    private async Task Guard(UpstreamConfig upstream, string what, Func<Task> act)
    {
        try { await act(); }
        // Everything but the host stopping: an adapter that trips over an admin answer it did not expect must not
        // turn a mint into a 500 after the key was saved (it is shown once, spec §8.8.1). The loop tries again.
        catch (Exception e) when (e is not OperationCanceledException || e is TaskCanceledException)
        {
            _log.LogWarning("Native keys at {Upstream}: {What} failed: {Message}", upstream.Id, what, e.Message);
        }
    }
}
