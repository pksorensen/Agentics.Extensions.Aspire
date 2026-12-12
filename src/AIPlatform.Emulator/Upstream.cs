using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;

namespace AIPlatform.Emulator;

/// <summary>
/// The upstream never sees a platform key (contracts C§3.7). For each live credential the platform
/// derives a separate gateway key and registers it in the Foundry emulator, which keeps keys in memory
/// only, so this mirror re-posts every live key every <c>mirrorIntervalSeconds</c> and removes revoked
/// and expired ones.
/// </summary>
public sealed class UpstreamMirror(EmulatorConfig config, PlatformStore store, IHttpClientFactory http, ILogger<UpstreamMirror> log)
    : BackgroundService
{
    public const string ClientName = "upstream";

    private readonly SemaphoreSlim _lock = new(1, 1);

    public DateTimeOffset? LastMirrorUtc { get; private set; }
    public int KeysMirrored { get; private set; }
    public bool UpstreamReachable { get; private set; }

    public string UpstreamKey(string credentialId) =>
        "aipu_" + Ids.Base64Url(HMACSHA256.HashData(store.UpstreamSecret, Encoding.UTF8.GetBytes(credentialId)));

    private string Customer => Ids.Slug(config.Platform.Name) ?? "ai-platform";

    /// <summary>Registers one credential's upstream key now, at every Foundry upstream. Used right after minting
    /// and on an upstream 401. True when every Foundry upstream took it, and when there is none: only Foundry
    /// emulators hold mirrored keys; <c>openai-compatible</c> and <c>fake</c> upstreams need none.</summary>
    public async Task<bool> PushAsync(CredentialRecord credential, CancellationToken ct)
    {
        var ok = true;
        foreach (var upstream in config.FoundryUpstreams)
            ok &= await PushAsync(upstream, credential, ct);
        return ok;
    }

    public async Task<bool> PushAsync(UpstreamConfig upstream, CredentialRecord credential, CancellationToken ct)
    {
        string label;
        bool hasRepo;
        lock (store.Gate)
        {
            var project = store.Project(credential.Project);
            label = project?.DisplayName ?? credential.Project;
            hasRepo = project?.Repo is not null;
        }
        // P§4.5: both token-free, both "" without a repo. gitRemote is the Codex-facing remote (the upstream
        // reaches it through its own GIT_CONFIG rewrite); pipelineUrl uses the address the upstream reaches us at.
        var git = config.Git.Enabled && hasRepo;
        var platform = (upstream.PlatformUrl is { Length: > 0 } p ? p : config.PublicUrl!).TrimEnd('/');
        var body = new
        {
            customer = Customer,
            project = credential.Project,
            name = credential.RegistrationKey,
            subscriptionId = credential.Id,
            userPrincipal = credential.Developer,
            initiative = credential.App,
            key = UpstreamKey(credential.Id),
            context = new Dictionary<string, string>
            {
                ["label"] = label,
                ["gitRemote"] = git ? config.Git.RemoteFor(config.PublicUrl, credential.Project) : "",
                ["pipelineUrl"] = git ? $"{platform}/x/agentics/projects/{credential.Project}/pipeline.json" : "",
            },
        };
        using var request = new HttpRequestMessage(HttpMethod.Post, upstream.BaseUrl.TrimEnd('/') + "/_emulator/keys")
        {
            Content = JsonContent.Create(body),
        };
        request.Headers.TryAddWithoutValidation("api-key", upstream.AccountKey);
        using var response = await http.CreateClient(ClientName).SendAsync(request, ct);
        return response.IsSuccessStatusCode;
    }

    public async Task<bool> RemoveAsync(CredentialRecord credential, CancellationToken ct)
    {
        var ok = true;
        foreach (var upstream in config.FoundryUpstreams)
            ok &= await RemoveAsync(upstream, credential, ct);
        return ok;
    }

    private async Task<bool> RemoveAsync(UpstreamConfig upstream, CredentialRecord credential, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Delete, $"{upstream.BaseUrl.TrimEnd('/')}/_emulator/keys/{Uri.EscapeDataString(credential.Id)}");
        request.Headers.TryAddWithoutValidation("api-key", upstream.AccountKey);
        using var response = await http.CreateClient(ClientName).SendAsync(request, ct);
        // 404: the key is not there (Foundry restarted, or it was never posted). That is the goal.
        return response.IsSuccessStatusCode || response.StatusCode == System.Net.HttpStatusCode.NotFound;
    }

    public async Task SyncAsync(CancellationToken ct)
    {
        if (!config.FoundryUpstreams.Any())
        {
            // Nothing holds mirrored keys: fake and openai-compatible upstreams take no per-credential key.
            UpstreamReachable = true;
            LastMirrorUtc = DateTimeOffset.UtcNow;
            return;
        }
        await _lock.WaitAsync(ct);
        try
        {
            var now = DateTimeOffset.UtcNow;
            List<CredentialRecord> live, dead;
            lock (store.Gate)
            {
                live = store.Doc.Credentials.Where(c => c.IsLive(now)).ToList();
                dead = store.Doc.Credentials.Where(c => !c.IsLive(now) && !c.UpstreamRemoved).ToList();
            }
            var pushed = 0;
            foreach (var c in live)
                if (await PushAsync(c, ct)) pushed++;
            var removed = new List<string>();
            foreach (var c in dead)
                if (await RemoveAsync(c, ct)) removed.Add(c.Id);
            if (removed.Count > 0)
            {
                lock (store.Gate)
                {
                    foreach (var c in store.Doc.Credentials.Where(c => removed.Contains(c.Id))) c.UpstreamRemoved = true;
                    store.Save();
                }
            }
            KeysMirrored = pushed;
            UpstreamReachable = pushed == live.Count;
            LastMirrorUtc = DateTimeOffset.UtcNow;
        }
        catch (HttpRequestException e)
        {
            UpstreamReachable = false;
            log.LogWarning("Key mirror to the upstream failed: {Message}", e.Message);
        }
        finally
        {
            _lock.Release();
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try { await SyncAsync(stoppingToken); }
            catch (Exception e) when (e is not OperationCanceledException) { log.LogWarning("Key mirror failed: {Message}", e.Message); }
            try { await Task.Delay(TimeSpan.FromSeconds(config.MirrorIntervalSeconds), stoppingToken); }
            catch (OperationCanceledException) { }
        }
    }
}
