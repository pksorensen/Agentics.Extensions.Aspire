using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AIPlatform.Emulator;

/// <summary>A repo was created or found. <see cref="Token"/> is the per-repo token the proxy pushes with
/// (agent-git only; a real provider has none, since clients go to it directly).</summary>
public sealed record GitProvisioned(bool Ok, string? Token = null)
{
    public static readonly GitProvisioned Failed = new(false);
}

/// <summary>
/// Where the platform keeps one repo per project: the local pks-agent-git server behind the proxy, or a
/// real host (GitHub, Azure DevOps) the platform only provisions on. Every method is best effort and
/// never throws for an unreachable or refusing host: it answers not-ok and logs.
/// </summary>
public interface IGitProvider
{
    /// <summary><c>agent-git</c>, <c>github</c> or <c>azure-devops</c> (<see cref="GitConfig.Provider"/>).</summary>
    string Kind { get; }

    /// <summary>Creates the project's repo, or finds it if it exists.</summary>
    Task<GitProvisioned> ProvisionAsync(string project, string description, CancellationToken ct);

    Task<bool> HealthyAsync(CancellationToken ct);

    /// <summary>The newest commits on <paramref name="branch"/>. Ok with none for a repo nobody pushed to.</summary>
    Task<(bool Ok, List<PipelineCommit> Commits)> CommitsAsync(string project, string branch, int limit, CancellationToken ct);
}

public static class GitProviders
{
    internal static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(10);

    public static IGitProvider Create(IServiceProvider services)
    {
        var config = services.GetRequiredService<EmulatorConfig>();
        var http = services.GetRequiredService<IHttpClientFactory>();
        var logs = services.GetRequiredService<ILoggerFactory>();
        return config.Git.Provider switch
        {
            GitConfig.GitHub => new GitHubProvider(config.Git, http, logs.CreateLogger<GitHubProvider>(), TimeProvider.System),
            GitConfig.AzureDevOps => new AzureDevOpsProvider(config.Git, logs.CreateLogger<AzureDevOpsProvider>()),
            _ => new AgentGitProvider(config.Git, http, logs.CreateLogger<AgentGitProvider>()),
        };
    }

    internal static DateTimeOffset? Date(JsonNode? node) =>
        node is JsonValue v && v.TryGetValue<string>(out var s) && DateTimeOffset.TryParse(s, System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AssumeUniversal, out var d) && d.Year > 1 ? d : null;

    internal static bool Transient(Exception e) =>
        e is HttpRequestException or OperationCanceledException or JsonException or InvalidOperationException or FormatException;
}

/// <summary>pks-agent-git and its <c>/_mgmt</c> API (port contract P§4.2): the local server.</summary>
public sealed class AgentGitProvider(GitConfig git, IHttpClientFactory http, ILogger<AgentGitProvider> log) : IGitProvider
{
    private static readonly TimeSpan LogTimeout = TimeSpan.FromSeconds(3);

    public string Kind => GitConfig.AgentGit;

    private HttpRequestMessage Admin(HttpMethod method, string path, object? body = null)
    {
        var request = new HttpRequestMessage(method, git.Url + path);
        if (body is not null) request.Content = JsonContent.Create(body);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", git.AdminToken ?? "");
        return request;
    }

    public async Task<GitProvisioned> ProvisionAsync(string project, string description, CancellationToken ct)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(GitProviders.CallTimeout);
            var client = http.CreateClient(GitHost.ClientName);
            using var create = Admin(HttpMethod.Post, "/_mgmt/repos",
                new { owner = git.Owner, project, repoId = "repo", description });
            using var response = await client.SendAsync(create, cts.Token);
            if (response.IsSuccessStatusCode)
                return Of(TokenOf(await response.Content.ReadAsStringAsync(cts.Token)));
            if (response.StatusCode == HttpStatusCode.Conflict)
            {
                using var get = Admin(HttpMethod.Get,
                    $"/_mgmt/repos/{Uri.EscapeDataString(git.Owner!)}/{Uri.EscapeDataString(project)}/repo/token");
                using var existing = await client.SendAsync(get, cts.Token);
                if (existing.IsSuccessStatusCode) return Of(TokenOf(await existing.Content.ReadAsStringAsync(cts.Token)));
                log.LogWarning("Git host answered {Status} for the token of {Project}'s repo", (int)existing.StatusCode, project);
            }
            else log.LogWarning("Git host refused to create the repo for {Project}: HTTP {Status}", project, (int)response.StatusCode);
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or JsonException)
        {
            if (ct.IsCancellationRequested) throw;
            log.LogWarning("Git host not reachable while creating the repo for {Project}: {Message}", project, e.Message);
        }
        return GitProvisioned.Failed;
    }

    private static GitProvisioned Of(string? token) => token is null ? GitProvisioned.Failed : new GitProvisioned(true, token);

    private static string? TokenOf(string json) =>
        JsonNode.Parse(json)?["token"]?.GetValue<string>() is { Length: > 0 } t ? t : null;

    public async Task<bool> HealthyAsync(CancellationToken ct)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(2));
            using var r = await http.CreateClient(GitHost.ClientName).GetAsync(git.Url + "/_mgmt/health", cts.Token);
            return r.IsSuccessStatusCode;
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException)
        {
            return false;
        }
    }

    public async Task<(bool Ok, List<PipelineCommit> Commits)> CommitsAsync(string project, string branch, int limit, CancellationToken ct)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(LogTimeout);
            using var request = Admin(HttpMethod.Get,
                $"/_mgmt/repos/{Uri.EscapeDataString(git.Owner!)}/{Uri.EscapeDataString(project)}/repo/log?ref={Uri.EscapeDataString("refs/heads/" + branch)}&limit={limit}");
            using var response = await http.CreateClient(GitHost.ClientName).SendAsync(request, cts.Token);
            if (response.StatusCode == HttpStatusCode.NotFound) return (true, []); // nothing pushed to the branch yet
            if (!response.IsSuccessStatusCode)
            {
                log.LogWarning("Git host answered {Status} for the log of {Project}", (int)response.StatusCode, project);
                return (false, []);
            }
            if (JsonNode.Parse(await response.Content.ReadAsStringAsync(cts.Token)) is not JsonArray array) return (true, []);
            var commits = new List<PipelineCommit>();
            foreach (var c in array.OfType<JsonObject>())
            {
                var sha = c["hash"]?.GetValue<string>() ?? "";
                if (sha.Length == 0) continue;
                var message = (c["message"]?.GetValue<string>() ?? "").Trim().Split('\n')[0].Trim();
                var when = GitProviders.Date(c["committerWhen"]) ?? GitProviders.Date(c["authorWhen"]) ?? DateTimeOffset.UtcNow;
                commits.Add(new PipelineCommit(sha, message, c["authorName"]?.GetValue<string>() ?? "", when.ToUniversalTime()));
            }
            return (true, commits);
        }
        catch (Exception e) when (GitProviders.Transient(e))
        {
            if (ct.IsCancellationRequested) throw;
            log.LogWarning("Git host not reachable for the log of {Project}: {Message}", project, e.Message);
            return (false, []);
        }
    }
}

/// <summary>
/// GitHub (or GitHub Enterprise Server) through its REST API: a repo per project under the owner
/// (organisation, or user with <see cref="GitConfig.GitHubUserAccount"/>), with a token or a GitHub App
/// installation token. The platform never proxies: clients push to github.com with their own access.
/// </summary>
public sealed class GitHubProvider(GitConfig git, IHttpClientFactory http, ILogger<GitHubProvider> log, TimeProvider time) : IGitProvider
{
    private const string ApiVersion = "2022-11-28";
    private readonly SemaphoreSlim _tokenLock = new(1, 1);
    private string? _installationToken;
    private DateTimeOffset _installationTokenExpires;

    public string Kind => GitConfig.GitHub;

    private string Owner => git.Owner!;

    private HttpRequestMessage Request(HttpMethod method, string path, string credential, object? body = null)
    {
        var request = new HttpRequestMessage(method, git.GitHubApi + path);
        if (body is not null) request.Content = JsonContent.Create(body);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credential);
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        request.Headers.TryAddWithoutValidation("X-GitHub-Api-Version", ApiVersion);
        request.Headers.UserAgent.ParseAdd("ai-platform-emulator");
        return request;
    }

    /// <summary>The token, or a GitHub App installation token (cached until five minutes before it expires).</summary>
    internal async Task<string?> CredentialAsync(CancellationToken ct)
    {
        if (git.Token is { } token) return token;
        if (!git.GitHubApp) return null;
        await _tokenLock.WaitAsync(ct);
        try
        {
            var now = time.GetUtcNow();
            if (_installationToken is not null && now < _installationTokenExpires - TimeSpan.FromMinutes(5)) return _installationToken;
            using var request = Request(HttpMethod.Post, $"/app/installations/{Uri.EscapeDataString(git.GitHubInstallationId!)}/access_tokens",
                AppJwt(git.GitHubAppId!, git.GitHubPrivateKey!, now));
            using var response = await http.CreateClient(GitHost.ClientName).SendAsync(request, ct);
            if (!response.IsSuccessStatusCode)
            {
                log.LogWarning("GitHub refused an installation token for app {AppId}: HTTP {Status}", git.GitHubAppId, (int)response.StatusCode);
                return null;
            }
            var body = JsonNode.Parse(await response.Content.ReadAsStringAsync(ct));
            _installationToken = body?["token"]?.GetValue<string>();
            _installationTokenExpires = GitProviders.Date(body?["expires_at"]) ?? now.AddMinutes(30);
            return _installationToken;
        }
        finally
        {
            _tokenLock.Release();
        }
    }

    /// <summary>The GitHub App's own JWT (RS256, issued a minute back for clock drift, valid nine minutes).</summary>
    internal static string AppJwt(string appId, string privateKeyPem, DateTimeOffset now)
    {
        using var rsa = RSA.Create();
        rsa.ImportFromPem(privateKeyPem);
        var header = Ids.Base64Url("""{"alg":"RS256","typ":"JWT"}"""u8);
        var payload = Ids.Base64Url(JsonSerializer.SerializeToUtf8Bytes(new
        {
            iat = now.AddSeconds(-60).ToUnixTimeSeconds(),
            exp = now.AddMinutes(9).ToUnixTimeSeconds(),
            iss = appId,
        }));
        var signature = rsa.SignData(Encoding.ASCII.GetBytes($"{header}.{payload}"), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        return $"{header}.{payload}.{Ids.Base64Url(signature)}";
    }

    public async Task<GitProvisioned> ProvisionAsync(string project, string description, CancellationToken ct)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(GitProviders.CallTimeout);
            if (await CredentialAsync(cts.Token) is not { } credential) return GitProvisioned.Failed;
            var client = http.CreateClient(GitHost.ClientName);
            var path = git.GitHubUserAccount ? "/user/repos" : $"/orgs/{Uri.EscapeDataString(Owner)}/repos";
            // GitHub refuses control characters in a description.
            var clean = new string(description.Select(c => char.IsControl(c) ? ' ' : c).ToArray());
            using var create = Request(HttpMethod.Post, path, credential,
                new { name = project, description = clean, @private = git.GitHubPrivateRepos, auto_init = false });
            using var response = await client.SendAsync(create, cts.Token);
            if (response.IsSuccessStatusCode) return new GitProvisioned(true);
            if (response.StatusCode == HttpStatusCode.UnprocessableEntity)
            {
                // 422: the name is taken. Ours if we can see it.
                using var get = Request(HttpMethod.Get, $"/repos/{Uri.EscapeDataString(Owner)}/{Uri.EscapeDataString(project)}", credential);
                using var existing = await client.SendAsync(get, cts.Token);
                if (existing.IsSuccessStatusCode) return new GitProvisioned(true);
                log.LogWarning("GitHub has a repo named {Project} under {Owner} this platform cannot read: HTTP {Status}",
                    project, Owner, (int)existing.StatusCode);
            }
            else log.LogWarning("GitHub refused to create {Owner}/{Project}: HTTP {Status}", Owner, project, (int)response.StatusCode);
        }
        catch (Exception e) when (GitProviders.Transient(e) || e is CryptographicException or ArgumentException)
        {
            if (ct.IsCancellationRequested) throw;
            log.LogWarning("GitHub not reachable while creating {Owner}/{Project}: {Message}", Owner, project, e.Message);
        }
        return GitProvisioned.Failed;
    }

    public async Task<bool> HealthyAsync(CancellationToken ct)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(3));
            if (await CredentialAsync(cts.Token) is not { } credential) return false;
            using var request = Request(HttpMethod.Get, "/rate_limit", credential);
            using var r = await http.CreateClient(GitHost.ClientName).SendAsync(request, cts.Token);
            return r.IsSuccessStatusCode;
        }
        catch (Exception e) when (GitProviders.Transient(e) || e is CryptographicException or ArgumentException)
        {
            return false;
        }
    }

    public async Task<(bool Ok, List<PipelineCommit> Commits)> CommitsAsync(string project, string branch, int limit, CancellationToken ct)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(GitProviders.CallTimeout);
            if (await CredentialAsync(cts.Token) is not { } credential) return (false, []);
            using var request = Request(HttpMethod.Get,
                $"/repos/{Uri.EscapeDataString(Owner)}/{Uri.EscapeDataString(project)}/commits?sha={Uri.EscapeDataString(branch)}&per_page={limit}",
                credential);
            using var response = await http.CreateClient(GitHost.ClientName).SendAsync(request, cts.Token);
            // 409: the repo is empty. 404: no such branch yet.
            if (response.StatusCode is HttpStatusCode.Conflict or HttpStatusCode.NotFound) return (true, []);
            if (!response.IsSuccessStatusCode)
            {
                log.LogWarning("GitHub answered {Status} for the commits of {Owner}/{Project}", (int)response.StatusCode, Owner, project);
                return (false, []);
            }
            if (JsonNode.Parse(await response.Content.ReadAsStringAsync(cts.Token)) is not JsonArray array) return (true, []);
            var commits = new List<PipelineCommit>();
            foreach (var c in array.OfType<JsonObject>())
            {
                var sha = c["sha"]?.GetValue<string>() ?? "";
                if (sha.Length == 0) continue;
                var commit = c["commit"];
                var message = (commit?["message"]?.GetValue<string>() ?? "").Trim().Split('\n')[0].Trim();
                var when = GitProviders.Date(commit?["committer"]?["date"]) ?? GitProviders.Date(commit?["author"]?["date"]) ?? DateTimeOffset.UtcNow;
                commits.Add(new PipelineCommit(sha, message, commit?["author"]?["name"]?.GetValue<string>() ?? "", when.ToUniversalTime()));
            }
            return (true, commits);
        }
        catch (Exception e) when (GitProviders.Transient(e) || e is CryptographicException or ArgumentException)
        {
            if (ct.IsCancellationRequested) throw;
            log.LogWarning("GitHub not reachable for the commits of {Owner}/{Project}: {Message}", Owner, project, e.Message);
            return (false, []);
        }
    }
}

/// <summary>
/// Azure DevOps: configuration and remotes only. Creating repos and reading commits is not implemented
/// yet (TODO: <c>POST {org}/{project}/_apis/git/repositories</c> and <c>…/commits</c>, api-version 7.1,
/// PAT as Basic). Until then every project stays <c>pending</c> and says why in the log.
/// </summary>
public sealed class AzureDevOpsProvider(GitConfig git, ILogger<AzureDevOpsProvider> log) : IGitProvider
{
    private int _warned;

    public string Kind => GitConfig.AzureDevOps;

    public Task<GitProvisioned> ProvisionAsync(string project, string description, CancellationToken ct)
    {
        if (Interlocked.Exchange(ref _warned, 1) == 0)
            log.LogWarning("Azure DevOps repo creation is not implemented in this emulator yet: create {Remote} yourself. " +
                "Projects stay pending.", git.RemoteFor(null, project));
        return Task.FromResult(GitProvisioned.Failed);
    }

    public Task<bool> HealthyAsync(CancellationToken ct) => Task.FromResult(false);

    public Task<(bool Ok, List<PipelineCommit> Commits)> CommitsAsync(string project, string branch, int limit, CancellationToken ct) =>
        Task.FromResult<(bool, List<PipelineCommit>)>((false, []));
}
