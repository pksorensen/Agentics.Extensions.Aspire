using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http.Features;

namespace AIPlatform.Emulator;

/// <summary>
/// One repo per project on a git host with the pks-agent-git <c>/_mgmt</c> API (port contract P§4.2).
/// Creation is best effort: a project whose repo could not be made is <c>pending</c>, and the reconcile
/// loop retries it. The first pass after start re-reads every repo's token, so a platform whose state
/// or git volume was reset finds its repos again (409 → token).
/// </summary>
public sealed class GitHost(EmulatorConfig config, PlatformStore store, IHttpClientFactory http, ILogger<GitHost> log)
    : BackgroundService
{
    public const string ClientName = "git";
    private static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(10);

    private readonly SemaphoreSlim _lock = new(1, 1);
    private bool _firstPassDone;

    private GitConfig Git => config.Git;

    public string RemoteFor(string project) => $"{config.PublicUrl}/x/agentics/git/{project}.git";

    private HttpRequestMessage Admin(HttpMethod method, string path, object? body = null)
    {
        var request = new HttpRequestMessage(method, Git.Url + path);
        if (body is not null) request.Content = JsonContent.Create(body);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Git.AdminToken ?? "");
        return request;
    }

    /// <summary>Creates (or finds) the project's repo and stores its token. False when the git host is
    /// down or refused; the record then stays <c>pending</c>.</summary>
    public async Task<bool> ProvisionAsync(string projectId, CancellationToken ct)
    {
        if (!Git.Enabled) return false;
        string description;
        lock (store.Gate)
        {
            var project = store.Project(projectId);
            if (project?.Repo is null) return false;
            description = project.DisplayName;
        }
        string? token = null;
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(CallTimeout);
            var client = http.CreateClient(ClientName);
            using var create = Admin(HttpMethod.Post, "/_mgmt/repos",
                new { owner = Git.Owner, project = projectId, repoId = "repo", description });
            using var response = await client.SendAsync(create, cts.Token);
            if (response.IsSuccessStatusCode)
                token = TokenOf(await response.Content.ReadAsStringAsync(cts.Token));
            else if (response.StatusCode == HttpStatusCode.Conflict)
            {
                using var get = Admin(HttpMethod.Get,
                    $"/_mgmt/repos/{Uri.EscapeDataString(Git.Owner!)}/{Uri.EscapeDataString(projectId)}/repo/token");
                using var existing = await client.SendAsync(get, cts.Token);
                if (existing.IsSuccessStatusCode) token = TokenOf(await existing.Content.ReadAsStringAsync(cts.Token));
                else log.LogWarning("Git host answered {Status} for the token of {Project}'s repo", (int)existing.StatusCode, projectId);
            }
            else log.LogWarning("Git host refused to create the repo for {Project}: HTTP {Status}", projectId, (int)response.StatusCode);
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or JsonException)
        {
            if (ct.IsCancellationRequested) throw;
            log.LogWarning("Git host not reachable while creating the repo for {Project}: {Message}", projectId, e.Message);
        }

        lock (store.Gate)
        {
            var project = store.Project(projectId);
            if (project?.Repo is null) return false;
            if (token is null)
            {
                // Keep a token that worked before; the proxy marks it pending itself if it stops working.
                if (project.Repo.Token is null && project.Repo.State != "pending")
                {
                    project.Repo.State = "pending";
                    store.Save();
                }
                return false;
            }
            if (project.Repo.State != "ready" || project.Repo.Token != token)
            {
                project.Repo.State = "ready";
                project.Repo.Token = token;
                project.Repo.UpdatedAt = DateTimeOffset.UtcNow;
                store.Save();
            }
            return true;
        }
    }

    private static string? TokenOf(string json) =>
        JsonNode.Parse(json)?["token"]?.GetValue<string>() is { Length: > 0 } t ? t : null;

    /// <summary>The git host no longer accepts the stored token (its volume was reset): fetch it again.</summary>
    public void Invalidate(string projectId)
    {
        lock (store.Gate)
        {
            if (store.Project(projectId)?.Repo is not { } repo) return;
            repo.State = "pending";
            repo.Token = null;
            store.Save();
        }
    }

    public async Task ReconcileAsync(CancellationToken ct)
    {
        if (!Git.Enabled) return;
        await _lock.WaitAsync(ct);
        try
        {
            List<string> ids;
            lock (store.Gate)
                ids = store.Doc.Projects.Where(p => p.Repo is not null && (!_firstPassDone || p.Repo.State != "ready"))
                    .Select(p => p.Id).ToList();
            var allDone = true;
            foreach (var id in ids)
                allDone &= await ProvisionAsync(id, ct);
            if (allDone) _firstPassDone = true;
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task<bool> HealthyAsync(CancellationToken ct)
    {
        if (!Git.Enabled) return false;
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(2));
            using var r = await http.CreateClient(ClientName).GetAsync(Git.Url + "/_mgmt/health", cts.Token);
            return r.IsSuccessStatusCode;
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException)
        {
            return false;
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!Git.Enabled) return;
        while (!stoppingToken.IsCancellationRequested)
        {
            try { await ReconcileAsync(stoppingToken); }
            catch (Exception e) when (e is not OperationCanceledException) { log.LogWarning("Git reconcile failed: {Message}", e.Message); }
            try { await Task.Delay(TimeSpan.FromSeconds(Git.ReconcileSeconds), stoppingToken); }
            catch (OperationCanceledException) { }
        }
    }
}

/// <summary>
/// <c>/x/agentics/projects/{p}/git</c> (P§4.1) and git smart HTTP at <c>/x/agentics/git/{p}.git</c>
/// (P§4.2). Push needs the project's own key; fetch also takes a member's sign-in or the reader secret.
/// Every refusal is a <c>403 text/plain</c> without <c>WWW-Authenticate</c>, so no credential manager
/// ever opens a login dialog.
/// </summary>
internal static class GitEndpoints
{
    private const string UploadPack = "git-upload-pack";
    private const string ReceivePack = "git-receive-pack";

    private static readonly HashSet<string> HopByHop = new(StringComparer.OrdinalIgnoreCase)
    {
        "Connection", "Keep-Alive", "Proxy-Connection", "Transfer-Encoding", "Upgrade", "TE", "Trailer",
        "Proxy-Authenticate", "Proxy-Authorization", "Host", "Content-Length",
    };

    public static void Map(RouteGroupBuilder x)
    {
        x.MapGet("/projects/{p}/git", Metadata);
        x.Map("/git/{repo}/{**path}", Proxy);
    }

    /// <summary>Who is asking. Bearer, HTTP Basic (any user name, the credential as password, O-02),
    /// or the §9.2 key headers.</summary>
    internal static string? Presented(HttpRequest request)
    {
        var auth = request.Headers.Authorization.ToString();
        if (auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) && auth[7..].Trim() is { Length: > 0 } bearer) return bearer;
        if (auth.StartsWith("Basic ", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                var decoded = Encoding.UTF8.GetString(Convert.FromBase64String(auth[6..].Trim()));
                var colon = decoded.IndexOf(':');
                var password = colon < 0 ? decoded : decoded[(colon + 1)..];
                return password.Length > 0 ? password : null;
            }
            catch (FormatException) { return null; }
        }
        foreach (var h in new[] { "x-api-key", "api-key" })
            if (request.Headers[h].ToString() is { Length: > 0 } v) return v;
        return null;
    }

    internal enum Kind { None, Key, Reader, Person }

    internal sealed record Who(Kind Kind, string? KeyProject = null, Caller? Caller = null);

    internal static Who Identify(HttpContext context, string? presented)
    {
        if (presented is null) return new Who(Kind.None);
        var config = context.RequestServices.GetRequiredService<EmulatorConfig>();
        if (presented.StartsWith("aip_", StringComparison.Ordinal))
        {
            var store = context.RequestServices.GetRequiredService<PlatformStore>();
            var now = DateTimeOffset.UtcNow;
            lock (store.Gate)
            {
                var credential = store.CredentialByHash(Ids.Sha256Hex(presented));
                if (credential is null || !credential.IsLive(now)) return new Who(Kind.None);
                var registration = store.Registration(credential.RegistrationKey);
                if (registration is null || registration.Suspended || registration.Status == "pending") return new Who(Kind.None);
                credential.LastUsedAt = now;
                return new Who(Kind.Key, credential.Project);
            }
        }
        if (config.Git.Reader is { } reader && presented.StartsWith("aipgr_", StringComparison.Ordinal))
            return CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(presented), Encoding.UTF8.GetBytes(reader))
                ? new Who(Kind.Reader) : new Who(Kind.None);
        var tokens = context.RequestServices.GetRequiredService<TokenService>();
        var (caller, _) = tokens.Validate(presented, DateTimeOffset.UtcNow);
        return caller is { CanDevelop: true } ? new Who(Kind.Person, Caller: caller) : new Who(Kind.None);
    }

    // ---- P§4.1 metadata ----

    private static IResult Metadata(HttpContext context, string p)
    {
        var config = context.RequestServices.GetRequiredService<EmulatorConfig>();
        if (!config.Git.Enabled) return Results.NotFound();
        var who = Identify(context, Presented(context.Request));
        if (who.Kind is Kind.None or Kind.Reader) return Problem.Unauthorized(context, "Sign in, or use the project's key.");
        var store = context.RequestServices.GetRequiredService<PlatformStore>();
        var git = context.RequestServices.GetRequiredService<GitHost>();
        lock (store.Gate)
        {
            var project = Ids.IsId(p) ? store.Project(p) : null;
            var visible = project is not null && (who.Kind == Kind.Key
                ? who.KeyProject == project.Id
                : ControlPlane.Membership(project, who.Caller!) is not null);
            if (!visible) return Problem.NotFound(context, $"No project '{p}'.");
            var body = new JsonObject
            {
                ["project"] = project!.Id,
                ["remote"] = git.RemoteFor(project.Id),
                ["branch"] = config.Git.Branch,
                ["state"] = project.Repo is null ? "none" : project.Repo.State,
                ["auth"] = new JsonObject
                {
                    ["header"] = "Authorization", ["scheme"] = "Bearer", ["credential"] = "project key (aip_)",
                },
            };
            return Results.Content(body.ToJsonString(Wire.Options), "application/json");
        }
    }

    /// <summary>The member <c>extensions["agentics.project"].repo</c> on §8.4 project reads (P§4.6).</summary>
    internal static JsonNode? RepoMember(EmulatorConfig config, ProjectRecord project) =>
        project.Repo is null
            ? null
            : new JsonObject { ["remote"] = $"{config.PublicUrl}/x/agentics/git/{project.Id}.git", ["state"] = project.Repo.State };

    // ---- P§4.2 smart HTTP ----

    private static async Task Refuse(HttpContext context, int status, string text)
    {
        context.Response.StatusCode = status;
        context.Response.ContentType = "text/plain; charset=utf-8";
        await context.Response.WriteAsync(text + "\n", context.RequestAborted);
    }

    private static async Task Proxy(HttpContext context, string repo, string? path)
    {
        var config = context.RequestServices.GetRequiredService<EmulatorConfig>();
        var request = context.Request;
        path ??= "";
        if (!config.Git.Enabled || !repo.EndsWith(".git", StringComparison.Ordinal))
        {
            await Refuse(context, 404, "Not found.");
            return;
        }
        var p = repo[..^4];
        string? service = path switch
        {
            "info/refs" when HttpMethods.IsGet(request.Method) => request.Query["service"].ToString() is UploadPack or ReceivePack ? request.Query["service"].ToString() : null,
            UploadPack when HttpMethods.IsPost(request.Method) => UploadPack,
            ReceivePack when HttpMethods.IsPost(request.Method) => ReceivePack,
            _ => null,
        };
        if (service is null || !Ids.IsId(p))
        {
            await Refuse(context, 404, "Only git smart HTTP (info/refs, git-upload-pack, git-receive-pack) is served here.");
            return;
        }

        var who = Identify(context, Presented(request));
        var store = context.RequestServices.GetRequiredService<PlatformStore>();
        string? token = null, refusal = null;
        lock (store.Gate)
        {
            var project = store.Project(p);
            var allowed = project is not null && who.Kind switch
            {
                Kind.Key => who.KeyProject == project.Id,
                Kind.Reader => service == UploadPack,
                Kind.Person => service == UploadPack && ControlPlane.Membership(project, who.Caller!) is not null,
                _ => false,
            };
            if (allowed)
                token = project!.Repo is { State: "ready", Token: { } t } ? t : null;
            else
                // The same answer for a missing project as for a refused one: no project oracle.
                refusal = service == ReceivePack
                    ? $"Push to {p} needs that project's key (aip_) as Authorization: Bearer."
                    : $"Fetch from {p} needs that project's key (aip_), a member's sign-in or the reader secret as Authorization: Bearer.";
        }
        if (refusal is not null)
        {
            await Refuse(context, 403, refusal);
            return;
        }
        if (token is null)
        {
            await Refuse(context, 503, $"{p} has no repository on the git host yet. Try again shortly.");
            return;
        }

        var target = $"{config.Git.Url}/{Uri.EscapeDataString(config.Git.Owner!)}/{Uri.EscapeDataString(p)}.git/{path}{request.QueryString}";
        using var upstream = new HttpRequestMessage(new HttpMethod(request.Method), target);
        if (HttpMethods.IsPost(request.Method))
        {
            if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit) limit.MaxRequestBodySize = null;
            upstream.Content = new StreamContent(request.Body); // raw: git may send gzip, passed on untouched
        }
        foreach (var (name, values) in request.Headers)
        {
            if (HopByHop.Contains(name) || DataPlane.CredentialHeaders.Contains(name)) continue;
            if (!upstream.Headers.TryAddWithoutValidation(name, values.ToArray()))
                upstream.Content?.Headers.TryAddWithoutValidation(name, values.ToArray());
        }
        upstream.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var git = context.RequestServices.GetRequiredService<GitHost>();
        HttpResponseMessage response;
        try
        {
            response = await context.RequestServices.GetRequiredService<IHttpClientFactory>().CreateClient(GitHost.ClientName)
                .SendAsync(upstream, HttpCompletionOption.ResponseHeadersRead, context.RequestAborted);
        }
        catch (HttpRequestException e)
        {
            context.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("AIPlatform.Emulator.Git")
                .LogWarning("Git host unreachable for {Project}: {Message}", p, e.Message);
            await Refuse(context, 502, "The git host is not reachable.");
            return;
        }
        using (response)
        {
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.NotFound)
            {
                // The git host lost the repo or its token (volume reset): fetch it again in the background.
                git.Invalidate(p);
                _ = Task.Run(() => git.ProvisionAsync(p, CancellationToken.None));
                await Refuse(context, 503, $"{p}'s repository is being reconnected on the git host. Try again shortly.");
                return;
            }
            context.Response.StatusCode = (int)response.StatusCode;
            foreach (var (name, values) in response.Headers.Concat(response.Content.Headers))
            {
                if (HopByHop.Contains(name) || name.Equals("WWW-Authenticate", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("Set-Cookie", StringComparison.OrdinalIgnoreCase)) continue;
                context.Response.Headers[name] = values.ToArray();
            }
            context.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();
            await using var stream = await response.Content.ReadAsStreamAsync(context.RequestAborted);
            await stream.CopyToAsync(context.Response.Body, context.RequestAborted);
        }
    }
}
