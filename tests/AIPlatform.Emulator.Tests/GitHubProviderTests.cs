using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using static AIPlatform.Emulator.Tests.PlatformFixture;

namespace AIPlatform.Emulator.Tests;

/// <summary>
/// An in-process stand-in for the part of the GitHub REST API the platform calls: create a repo in an
/// organisation (or for the user), read one, list commits, mint an App installation token. Nothing here
/// talks to github.com.
/// </summary>
public sealed class FakeGitHub : IAsyncDisposable
{
    public const string Api = "http://api.github.test";
    public const string Token = "ghp_tangkraftFakeToken0000000000000000";
    private readonly WebApplication _app;

    public ConcurrentDictionary<string, JsonObject> Repos { get; } = new();
    public ConcurrentQueue<(string Method, string Path, string? Authorization)> Seen { get; } = new();
    public ConcurrentDictionary<string, List<(string Sha, string Message, string Author, DateTimeOffset When)>> Commits { get; } = new();
    /// <summary>The App's public key; when set, installation tokens are minted for a JWT it verifies.</summary>
    public RSA? AppKey { get; set; }
    public string InstallationToken { get; } = "ghs_tangkraftInstallation0000000000000";
    public int InstallationTokenCalls;
    public HttpStatusCode? CreateRefusal { get; set; }

    private bool Authorized(HttpContext ctx) =>
        ctx.Request.Headers.Authorization == $"Bearer {Token}" || ctx.Request.Headers.Authorization == $"Bearer {InstallationToken}";

    public FakeGitHub()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        _app = builder.Build();
        _app.Use(async (ctx, next) =>
        {
            Seen.Enqueue((ctx.Request.Method, ctx.Request.Path + ctx.Request.QueryString, ctx.Request.Headers.Authorization.ToString()));
            if (string.IsNullOrEmpty(ctx.Request.Headers.UserAgent)) { ctx.Response.StatusCode = 403; return; } // GitHub requires one
            await next(ctx);
        });
        _app.MapGet("/rate_limit", (HttpContext ctx) => Authorized(ctx) ? Results.Ok(new { resources = new { } }) : Results.Unauthorized());
        _app.MapPost("/app/installations/{id}/access_tokens", (HttpContext ctx, string id) =>
        {
            Interlocked.Increment(ref InstallationTokenCalls);
            if (AppKey is null || id != "4242") return Results.NotFound();
            var jwt = ctx.Request.Headers.Authorization.ToString()["Bearer ".Length..].Split('.');
            var valid = jwt.Length == 3 && AppKey.VerifyData(Encoding.ASCII.GetBytes($"{jwt[0]}.{jwt[1]}"), FromBase64Url(jwt[2]),
                HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            var claims = valid ? JsonNode.Parse(FromBase64Url(jwt[1])) : null;
            if (claims?["iss"]?.GetValue<string>() != "1717") return Results.Unauthorized();
            return Results.Json(new { token = InstallationToken, expires_at = DateTimeOffset.UtcNow.AddHours(1) }, statusCode: 201);
        });
        async Task<IResult> Create(HttpContext ctx, string owner)
        {
            if (!Authorized(ctx)) return Results.Unauthorized();
            if (CreateRefusal is { } refusal) return Results.StatusCode((int)refusal);
            var body = (await JsonNode.ParseAsync(ctx.Request.Body))!.AsObject();
            var key = $"{owner}/{body["name"]}";
            if (Repos.ContainsKey(key)) return Results.Json(new { message = "Repository creation failed." }, statusCode: 422);
            Repos[key] = body;
            return Results.Json(new { full_name = key, clone_url = $"https://github.test/{key}.git" }, statusCode: 201);
        }
        _app.MapPost("/orgs/{org}/repos", (HttpContext ctx, string org) => Create(ctx, org));
        _app.MapPost("/user/repos", (HttpContext ctx) => Create(ctx, "mikkel-lund"));
        _app.MapGet("/repos/{owner}/{repo}", (HttpContext ctx, string owner, string repo) =>
            !Authorized(ctx) ? Results.Unauthorized() : Repos.ContainsKey($"{owner}/{repo}") ? Results.Ok(new { full_name = $"{owner}/{repo}" }) : Results.NotFound());
        _app.MapGet("/repos/{owner}/{repo}/commits", (HttpContext ctx, string owner, string repo) =>
        {
            if (!Authorized(ctx)) return Results.Unauthorized();
            if (!Repos.ContainsKey($"{owner}/{repo}")) return Results.NotFound();
            if (!Commits.TryGetValue($"{owner}/{repo}", out var list) || list.Count == 0)
                return Results.Json(new { message = "Git Repository is empty." }, statusCode: 409);
            if (ctx.Request.Query["sha"] != "main") return Results.NotFound();
            var limit = int.TryParse(ctx.Request.Query["per_page"], out var l) ? l : 30;
            return Results.Json(list.Take(limit).Select(c => new
            {
                sha = c.Sha,
                commit = new
                {
                    message = c.Message + "\n\nbody line",
                    author = new { name = c.Author, date = c.When },
                    committer = new { name = c.Author, date = c.When },
                },
            }));
        });
        _app.StartAsync().GetAwaiter().GetResult();
    }

    public string Push(string ownerRepo, string message, DateTimeOffset? when = null)
    {
        var sha = Convert.ToHexString(RandomNumberGenerator.GetBytes(20)).ToLowerInvariant();
        var entry = (sha, message, "Mikkel Lund", when ?? DateTimeOffset.UtcNow);
        Commits.AddOrUpdate(ownerRepo, _ => [entry], (_, list) => [entry, .. list]);
        return sha;
    }

    private static byte[] FromBase64Url(string s) =>
        Convert.FromBase64String(s.Replace('-', '+').Replace('_', '/') + new string('=', (4 - s.Length % 4) % 4));

    public HttpMessageHandler Handler => _app.GetTestServer().CreateHandler();

    public ValueTask DisposeAsync() => _app.DisposeAsync();
}

[Collection(nameof(PlatformCollection))]
public sealed class GitHubProviderTests(PlatformFixture fixture)
{
    private (WebApplicationFactory<Program> Factory, HttpClient Client) Platform(FakeGitHub github, Action<IWebHostBuilder>? settings = null,
        string? seedProjects = null)
    {
        var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("AIP_EMULATOR_JSON", Seed(extraSeedProjects: seedProjects));
            b.UseSetting("AIP_DATA_DIR", NewDataDir());
            b.UseSetting("AIPLATFORM_GIT_PROVIDER", "github");
            b.UseSetting("AIPLATFORM_GIT_OWNER", "tangkraft");
            b.UseSetting("AIPLATFORM_GIT_GITHUB_API", FakeGitHub.Api);
            b.UseSetting("AIPLATFORM_GIT_GITHUB_WEB", "https://github.test");
            if (settings is null) b.UseSetting("AIPLATFORM_GIT_TOKEN", FakeGitHub.Token);
            else settings(b);
            b.ConfigureTestServices(s =>
            {
                s.AddHttpClient("upstream").ConfigurePrimaryHttpMessageHandler(() => fixture.FoundryHandler);
                s.AddHttpClient("git").ConfigurePrimaryHttpMessageHandler(() => github.Handler);
            });
            b.ConfigureLogging(l => l.ClearProviders());
        });
        return (factory, factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false }));
    }

    [Fact]
    public async Task A_new_project_gets_a_private_GitHub_repo_and_the_real_remote_with_no_proxy()
    {
        await using var github = new FakeGitHub();
        var (factory, client) = Platform(github);
        using var _ = factory;
        var mikkel = await TokenAsync(client, Mikkel);

        var created = await SendAsync(client, HttpMethod.Post, "/api/v1/projects", mikkel, new { id = "service-answers", displayName = "Service Answers" });
        Assert.Equal(HttpStatusCode.Created, created.Status);
        var repo = created.Body!["extensions"]!["agentics.project"]!["repo"]!;
        Assert.Equal("https://github.test/tangkraft/service-answers.git", repo["remote"]!.GetValue<string>());
        Assert.Equal("ready", repo["state"]!.GetValue<string>());
        var made = github.Repos["tangkraft/service-answers"];
        Assert.True(made["private"]!.GetValue<bool>());
        Assert.Equal("Service Answers", made["description"]!.GetValue<string>());
        Assert.Contains(github.Seen, s => s is { Method: "POST", Path: "/orgs/tangkraft/repos" } && s.Authorization == $"Bearer {FakeGitHub.Token}");

        var meta = await SendAsync(client, HttpMethod.Get, "/x/agentics/projects/service-answers/git", mikkel);
        Assert.Equal(HttpStatusCode.OK, meta.Status);
        Assert.Equal("https://github.test/tangkraft/service-answers.git", meta.Body!["remote"]!.GetValue<string>());
        Assert.Equal("github", meta.Body!["provider"]!.GetValue<string>());
        Assert.Equal("github", meta.Body!["auth"]!["provider"]!.GetValue<string>());
        Assert.DoesNotContain(FakeGitHub.Token, meta.Body!.ToJsonString());
        Assert.DoesNotContain(FakeGitHub.Token, created.Body!.ToJsonString());

        // No proxy: the platform says where the repo is instead.
        var proxied = await client.GetAsync("/x/agentics/git/service-answers.git/info/refs?service=git-upload-pack", Ct);
        Assert.Equal(HttpStatusCode.NotFound, proxied.StatusCode);
        Assert.Contains("https://github.test/tangkraft/service-answers.git", await proxied.Content.ReadAsStringAsync(Ct));

        var doc = (await SendAsync(client, HttpMethod.Get, "/.well-known/ai-platform")).Body!;
        var endpoints = doc["extensions"]!["agentics"]!["endpoints"]!.AsArray().Select(e => e!.GetValue<string>()).ToList();
        Assert.Contains("projects/{p}/git", endpoints);
        Assert.Contains("projects/{p}/pipeline", endpoints);
        Assert.DoesNotContain("git/{p}.git", endpoints);
        Assert.DoesNotContain("hooks/git", endpoints);
        Assert.Equal("github", doc["extensions"]!["agentics"]!["git"]!["provider"]!.GetValue<string>());
        Assert.True((await SendAsync(client, HttpMethod.Get, "/healthz")).Body!["git"]!.GetValue<bool>());
    }

    [Fact]
    public async Task An_existing_repo_is_found_a_refusal_stays_pending_and_a_user_account_uses_user_repos()
    {
        await using var github = new FakeGitHub();
        github.Repos["tangkraft/parts-lookup"] = new JsonObject { ["name"] = "parts-lookup" };
        var (factory, client) = Platform(github);
        using var _ = factory;
        var mikkel = await TokenAsync(client, Mikkel);
        var found = await SendAsync(client, HttpMethod.Post, "/api/v1/projects", mikkel, new { id = "parts-lookup", displayName = "Parts Lookup" });
        Assert.Equal("ready", found.Body!["extensions"]!["agentics.project"]!["repo"]!["state"]!.GetValue<string>());

        github.CreateRefusal = HttpStatusCode.Forbidden;
        var refused = await SendAsync(client, HttpMethod.Post, "/api/v1/projects", mikkel, new { id = "spare-parts", displayName = "Spare Parts" });
        Assert.Equal(HttpStatusCode.Created, refused.Status); // the project exists; its repo is pending
        Assert.Equal("pending", refused.Body!["extensions"]!["agentics.project"]!["repo"]!["state"]!.GetValue<string>());

        await using var personal = new FakeGitHub();
        var (userFactory, userClient) = Platform(personal, b =>
        {
            b.UseSetting("AIPLATFORM_GIT_TOKEN", FakeGitHub.Token);
            b.UseSetting("AIPLATFORM_GIT_GITHUB_USER_ACCOUNT", "true");
            b.UseSetting("AIPLATFORM_GIT_GITHUB_PRIVATE", "false");
        });
        using var __ = userFactory;
        var token = await TokenAsync(userClient, Mikkel);
        await SendAsync(userClient, HttpMethod.Post, "/api/v1/projects", token, new { id = "service-answers", displayName = "Service Answers" });
        Assert.Contains(personal.Seen, s => s is { Method: "POST", Path: "/user/repos" });
        Assert.False(personal.Repos["mikkel-lund/service-answers"]["private"]!.GetValue<bool>());
    }

    [Fact]
    public async Task The_pipeline_reads_commits_from_GitHub()
    {
        await using var github = new FakeGitHub();
        var (factory, client) = Platform(github);
        using var _ = factory;
        var mikkel = await TokenAsync(client, Mikkel);
        await RegisterAsync(client, mikkel, "service-answers", "answers");
        const string path = "/x/agentics/projects/service-answers/pipeline";

        var empty = await SendAsync(client, HttpMethod.Get, path, mikkel);
        Assert.Equal(HttpStatusCode.OK, empty.Status);
        Assert.Equal("https://github.test/tangkraft/service-answers.git", empty.Body!["remote"]!.GetValue<string>());
        Assert.Empty(empty.Body!["commits"]!.AsArray()); // GitHub's 409 for an empty repo is "nothing yet"

        var first = github.Push("tangkraft/service-answers", "First version of Service Answers", DateTimeOffset.UtcNow.AddHours(-1));
        var view = await SendAsync(client, HttpMethod.Get, path, mikkel);
        var demo = view.Body!["environments"]!["demo"]!;
        Assert.Equal("live", demo["state"]!.GetValue<string>());
        Assert.Equal(first, demo["commit"]!.GetValue<string>());
        var c0 = view.Body!["commits"]![0]!;
        Assert.Equal("First version of Service Answers", c0["message"]!.GetValue<string>());
        Assert.Equal("Mikkel Lund", c0["author"]!.GetValue<string>());
        Assert.Contains(github.Seen, s => s.Path.StartsWith("/repos/tangkraft/service-answers/commits?sha=main&per_page=", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_GitHub_App_signs_a_JWT_and_reuses_its_installation_token()
    {
        await using var github = new FakeGitHub();
        using var key = RSA.Create(2048);
        github.AppKey = RSA.Create();
        github.AppKey.ImportParameters(key.ExportParameters(false));
        // As an environment variable often carries it: one line, \n escaped.
        var pem = key.ExportRSAPrivateKeyPem().Replace("\n", "\\n");
        var (factory, client) = Platform(github, b =>
        {
            b.UseSetting("AIPLATFORM_GIT_GITHUB_APP_ID", "1717");
            b.UseSetting("AIPLATFORM_GIT_GITHUB_INSTALLATION_ID", "4242");
            b.UseSetting("AIPLATFORM_GIT_GITHUB_PRIVATE_KEY", pem);
        });
        using var _ = factory;
        var mikkel = await TokenAsync(client, Mikkel);
        foreach (var id in new[] { "service-answers", "parts-lookup" })
        {
            var created = await SendAsync(client, HttpMethod.Post, "/api/v1/projects", mikkel, new { id, displayName = id });
            Assert.Equal("ready", created.Body!["extensions"]!["agentics.project"]!["repo"]!["state"]!.GetValue<string>());
        }
        Assert.Equal(1, github.InstallationTokenCalls);
        Assert.All(github.Seen.Where(s => s.Path.StartsWith("/orgs/", StringComparison.Ordinal)),
            s => Assert.Equal($"Bearer {github.InstallationToken}", s.Authorization));
    }

    [Fact]
    public void Remotes_follow_the_provider()
    {
        var github = new GitConfig { Provider = "github", Owner = "tangkraft", GitHubWeb = "https://github.com" };
        Assert.Equal("https://github.com/tangkraft/service-answers.git", github.RemoteFor("http://localhost:7300", "service-answers"));
        var ado = new GitConfig { Provider = "azure-devops", Owner = "AI Platform", AdoOrganization = "tangkraft", AdoUrl = "https://dev.azure.com" };
        Assert.Equal("https://dev.azure.com/tangkraft/AI%20Platform/_git/service-answers", ado.RemoteFor(null, "service-answers"));
        var local = new GitConfig { Url = "http://git.test", Owner = "tangkraft" };
        Assert.Equal("http://localhost:7300/x/agentics/git/service-answers.git", local.RemoteFor("http://localhost:7300", "service-answers"));
        Assert.True(local.Enabled && local.Proxied);
    }
}
