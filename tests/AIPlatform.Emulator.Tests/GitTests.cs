using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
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
/// A stand-in for pks-agent-git: the <c>/_mgmt</c> calls the platform makes, and smart HTTP that
/// answers only to the repo's own token (and challenges with WWW-Authenticate like the real one).
/// </summary>
public sealed class FakeGitHost : IAsyncDisposable
{
    public const string AdminToken = "tangkraft-git-admin-test";
    private readonly WebApplication _app;

    public ConcurrentDictionary<string, string> Tokens { get; } = new();
    public ConcurrentQueue<(string Method, string Path, Dictionary<string, string> Headers, byte[] Body)> Seen { get; } = new();
    public volatile bool Down;
    /// <summary>owner/project → commits on main, newest first (what <c>/log</c> answers).</summary>
    public ConcurrentDictionary<string, List<(string Sha, string Message, string Author, DateTimeOffset When)>> Commits { get; } = new();
    /// <summary>owner/project → the push webhook the platform registered.</summary>
    public ConcurrentDictionary<string, (string Url, string Secret)> Webhooks { get; } = new();
    public int LogCalls;

    /// <summary>Adds a commit on top of main and returns its sha.</summary>
    public string Push(string ownerProject, string message, string author = "Mikkel Lund", DateTimeOffset? when = null)
    {
        var sha = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(20)).ToLowerInvariant();
        Commits.AddOrUpdate(ownerProject, _ => [(sha, message, author, when ?? DateTimeOffset.UtcNow)],
            (_, list) => [(sha, message, author, when ?? DateTimeOffset.UtcNow), .. list]);
        return sha;
    }

    public FakeGitHost()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        _app = builder.Build();
        _app.Use(async (ctx, next) =>
        {
            if (Down) { ctx.Response.StatusCode = 503; return; }
            await next(ctx);
        });
        _app.MapGet("/_mgmt/health", () => Results.Ok(new { status = "ok" }));
        _app.MapPost("/_mgmt/repos", async (HttpContext ctx) =>
        {
            if (ctx.Request.Headers.Authorization != $"Bearer {AdminToken}") return Results.Unauthorized();
            var body = (await JsonNode.ParseAsync(ctx.Request.Body))!;
            var key = $"{body["owner"]}/{body["project"]}";
            var token = "repo-token-" + Guid.NewGuid().ToString("n");
            if (!Tokens.TryAdd(key, token)) return Results.Conflict();   // atomic, as a real host's create is
            return Results.Json(new { url = $"http://git.test/{key}.git", token, branch = "main" }, statusCode: 201);
        });
        _app.MapGet("/_mgmt/repos/{owner}/{project}/repo/token", (HttpContext ctx, string owner, string project) =>
            ctx.Request.Headers.Authorization != $"Bearer {AdminToken}" ? Results.Unauthorized()
            : Tokens.TryGetValue($"{owner}/{project}", out var t) ? Results.Json(new { token = t }) : Results.NotFound());
        _app.MapGet("/_mgmt/repos/{owner}/{project}/repo/log", (HttpContext ctx, string owner, string project) =>
        {
            Interlocked.Increment(ref LogCalls);
            if (ctx.Request.Headers.Authorization != $"Bearer {AdminToken}") return Results.Unauthorized();
            if (ctx.Request.Query["ref"] != "refs/heads/main") return Results.BadRequest();
            if (!Tokens.ContainsKey($"{owner}/{project}")) return Results.NotFound();
            if (!Commits.TryGetValue($"{owner}/{project}", out var list) || list.Count == 0) return Results.NotFound(); // no main yet
            var limit = int.TryParse(ctx.Request.Query["limit"], out var l) && l > 0 ? l : 100;
            return Results.Json(list.Take(limit).Select(c => new
            {
                hash = c.Sha, authorName = c.Author, authorEmail = "dev@tangkraft.test", authorWhen = c.When,
                committerName = c.Author, committerEmail = "dev@tangkraft.test", committerWhen = c.When, message = c.Message + "\n\nbody line\n",
            }));
        });
        _app.MapPut("/_mgmt/repos/{owner}/{project}/repo/webhooks/{id}", async (HttpContext ctx, string owner, string project, string id) =>
        {
            if (ctx.Request.Headers.Authorization != $"Bearer {AdminToken}") return Results.Unauthorized();
            var body = (await JsonNode.ParseAsync(ctx.Request.Body))!;
            Webhooks[$"{owner}/{project}"] = (body["url"]!.GetValue<string>(), body["secret"]!.GetValue<string>());
            return Results.Ok(new { id });
        });
        _app.Map("/{owner}/{repo}/{**path}", async (HttpContext ctx, string owner, string repo, string path) =>
        {
            using var ms = new MemoryStream();
            await ctx.Request.Body.CopyToAsync(ms);
            Seen.Enqueue((ctx.Request.Method, ctx.Request.Path + ctx.Request.QueryString,
                ctx.Request.Headers.ToDictionary(h => h.Key, h => h.Value.ToString(), StringComparer.OrdinalIgnoreCase), ms.ToArray()));
            var project = repo.EndsWith(".git") ? repo[..^4] : repo;
            if (!Tokens.TryGetValue($"{owner}/{project}", out var token) || ctx.Request.Headers.Authorization != $"Bearer {token}")
            {
                ctx.Response.Headers.WWWAuthenticate = "Basic realm=\"pks-agent-git\"";
                ctx.Response.StatusCode = 401;
                return;
            }
            ctx.Response.Headers.WWWAuthenticate = "Basic realm=\"should-never-reach-a-client\"";
            ctx.Response.ContentType = path == "info/refs"
                ? $"application/x-{ctx.Request.Query["service"]}-advertisement"
                : $"application/x-{path}-result";
            await ctx.Response.WriteAsync($"{ctx.Request.Method} {path} {owner}/{project} {ms.Length}");
        });
        _app.StartAsync().GetAwaiter().GetResult();
    }

    public HttpMessageHandler Handler => _app.GetTestServer().CreateHandler();

    public ValueTask DisposeAsync() => _app.DisposeAsync();
}

[Collection(nameof(PlatformCollection))]
public sealed class GitTests(PlatformFixture fixture)
{
    private const string Reader = "aipgr_0123456789abcdefABCDEF0123456789";

    private (WebApplicationFactory<Program> Factory, HttpClient Client) Platform(FakeGitHost git, string? seedProjects = null)
    {
        var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("AIP_EMULATOR_JSON", Seed(extraSeedProjects: seedProjects));
            b.UseSetting("AIP_DATA_DIR", NewDataDir());
            b.UseSetting("AIPLATFORM_GIT_URL", "http://git.test");
            b.UseSetting("AIPLATFORM_GIT_ADMIN_TOKEN", FakeGitHost.AdminToken);
            b.UseSetting("AIPLATFORM_GIT_OWNER", "tangkraft");
            b.UseSetting("AIPLATFORM_GIT_READER", Reader);
            b.ConfigureTestServices(s =>
            {
                s.AddHttpClient("upstream").ConfigurePrimaryHttpMessageHandler(() => fixture.FoundryHandler);
                s.AddHttpClient("git").ConfigurePrimaryHttpMessageHandler(() => git.Handler);
            });
            b.ConfigureLogging(l => l.ClearProviders());
        });
        return (factory, factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false }));
    }

    private static Task<HttpResponseMessage> GitAsync(HttpClient client, HttpMethod method, string path, string? bearer = null,
        string? basicPassword = null, byte[]? body = null)
    {
        var request = new HttpRequestMessage(method, path);
        if (bearer is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        if (basicPassword is not null)
            request.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes("x:" + basicPassword)));
        if (body is not null) request.Content = new ByteArrayContent(body);
        return client.SendAsync(request, Ct);
    }

    private static async Task AssertRefusedAsync(HttpResponseMessage r)
    {
        Assert.Equal(HttpStatusCode.Forbidden, r.StatusCode);
        Assert.StartsWith("text/plain", r.Content.Headers.ContentType?.ToString());
        Assert.False(r.Headers.Contains("WWW-Authenticate"), "a git refusal must never challenge");
        Assert.DoesNotMatch(@"aip_[A-Za-z0-9]", await r.Content.ReadAsStringAsync(Ct)); // never echoes a key
    }

    [Fact]
    public async Task Discovery_lists_git_only_when_wired()
    {
        await using var git = new FakeGitHost();
        var (factory, client) = Platform(git);
        using var _ = factory;
        var doc = (await SendAsync(client, HttpMethod.Get, "/.well-known/ai-platform")).Body!;
        var endpoints = doc["extensions"]!["agentics"]!["endpoints"]!.AsArray().Select(e => e!.GetValue<string>()).ToList();
        Assert.Contains("projects/{p}/git", endpoints);
        Assert.Contains("git/{p}.git", endpoints);
        Assert.Equal("main", doc["extensions"]!["agentics"]!["git"]!["branch"]!.GetValue<string>());
        var health = (await SendAsync(client, HttpMethod.Get, "/healthz")).Body!;
        Assert.True(health["git"]!.GetValue<bool>());

        var plain = (await SendAsync(fixture.Client, HttpMethod.Get, "/.well-known/ai-platform")).Body!;
        var plainEndpoints = plain["extensions"]!["agentics"]!["endpoints"]!.AsArray().Select(e => e!.GetValue<string>()).ToList();
        Assert.DoesNotContain("git/{p}.git", plainEndpoints);
        Assert.Null(plain["extensions"]!["agentics"]!["git"]);
        Assert.Equal(HttpStatusCode.NotFound, (await GitAsync(fixture.Client, HttpMethod.Get, "/x/agentics/git/x.git/info/refs?service=git-upload-pack")).StatusCode);
        var unwired = (await SendAsync(fixture.Client, HttpMethod.Get, "/healthz")).Body!;
        Assert.Null(unwired["git"]);
    }

    [Fact]
    public async Task Created_project_gets_a_repo_and_metadata_without_tokens()
    {
        await using var git = new FakeGitHost();
        var (factory, client) = Platform(git);
        using var _ = factory;
        var mikkel = await TokenAsync(client, Mikkel);
        var anders = await TokenAsync(client, Anders, "ai.develop ai.admin");
        var created = await SendAsync(client, HttpMethod.Post, "/api/v1/projects", mikkel, new { id = "service-answers", displayName = "Service Answers" });
        Assert.Equal(HttpStatusCode.Created, created.Status);
        var repo = created.Body!["extensions"]!["agentics.project"]!["repo"]!;
        Assert.Equal("http://localhost:7300/x/agentics/git/service-answers.git", repo["remote"]!.GetValue<string>());
        Assert.Equal("ready", repo["state"]!.GetValue<string>());
        var token = git.Tokens["tangkraft/service-answers"];
        Assert.DoesNotContain(token, created.Body!.ToJsonString());

        var meta = await SendAsync(client, HttpMethod.Get, "/x/agentics/projects/service-answers/git", mikkel);
        Assert.Equal(HttpStatusCode.OK, meta.Status);
        Assert.Equal("http://localhost:7300/x/agentics/git/service-answers.git", meta.Body!["remote"]!.GetValue<string>());
        Assert.Equal("main", meta.Body!["branch"]!.GetValue<string>());
        Assert.Equal("ready", meta.Body!["state"]!.GetValue<string>());
        Assert.Equal("Bearer", meta.Body!["auth"]!["scheme"]!.GetValue<string>());
        Assert.DoesNotContain(token, meta.Body!.ToJsonString());

        // Admin counts as a member of every project; the project key also reads its own metadata.
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(client, HttpMethod.Get, "/x/agentics/projects/service-answers/git", anders)).Status);
        var (_, key, _) = await RegisterAsync(client, mikkel, "service-answers", "answers");
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(client, HttpMethod.Get, "/x/agentics/projects/service-answers/git", key)).Status);
        var list = await SendAsync(client, HttpMethod.Get, "/api/v1/projects", mikkel);
        Assert.Equal("ready", list.Body!["projects"]![0]!["extensions"]!["agentics.project"]!["repo"]!["state"]!.GetValue<string>());

        // Another project's key and someone else's project are invisible; no credential is 401.
        var (_, otherKey, _) = await RegisterAsync(client, anders, "parts-lookup", "lookup");
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(client, HttpMethod.Get, "/x/agentics/projects/service-answers/git", otherKey)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(client, HttpMethod.Get, "/x/agentics/projects/parts-lookup/git", mikkel)).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await SendAsync(client, HttpMethod.Get, "/x/agentics/projects/service-answers/git")).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await SendAsync(client, HttpMethod.Get, "/x/agentics/projects/service-answers/git", Reader)).Status);
    }

    [Fact]
    public async Task Smart_http_lets_the_key_push_and_readers_fetch_and_refuses_everything_else_with_a_bare_403()
    {
        await using var git = new FakeGitHost();
        var (factory, client) = Platform(git);
        using var _ = factory;
        var mikkel = await TokenAsync(client, Mikkel);
        var anders = await TokenAsync(client, Anders, "ai.develop ai.admin");
        var (_, key, _) = await RegisterAsync(client, mikkel, "service-answers", "answers");
        var (_, otherKey, _) = await RegisterAsync(client, anders, "parts-lookup", "lookup");
        var repoToken = git.Tokens["tangkraft/service-answers"];
        const string Refs = "/x/agentics/git/service-answers.git/info/refs?service=";

        // Push with the project key, as Bearer and as Basic password.
        var advert = await GitAsync(client, HttpMethod.Get, Refs + "git-receive-pack", key);
        Assert.Equal(HttpStatusCode.OK, advert.StatusCode);
        Assert.Equal("application/x-git-receive-pack-advertisement", advert.Content.Headers.ContentType?.MediaType);
        Assert.False(advert.Headers.Contains("WWW-Authenticate"));
        Assert.Equal("GET info/refs tangkraft/service-answers 0", await advert.Content.ReadAsStringAsync(Ct));
        Assert.True(git.Seen.TryDequeue(out var seen));
        Assert.Equal("/tangkraft/service-answers.git/info/refs?service=git-receive-pack", seen.Path);
        Assert.Equal($"Bearer {repoToken}", seen.Headers["Authorization"]);
        Assert.DoesNotContain(seen.Headers.Values, v => v.Contains("aip_"));

        var pack = Encoding.ASCII.GetBytes("0000PACK-bytes-of-a-push");
        var push = await GitAsync(client, HttpMethod.Post, "/x/agentics/git/service-answers.git/git-receive-pack", basicPassword: key, body: pack);
        Assert.Equal(HttpStatusCode.OK, push.StatusCode);
        Assert.Equal($"POST git-receive-pack tangkraft/service-answers {pack.Length}", await push.Content.ReadAsStringAsync(Ct));
        Assert.True(git.Seen.TryDequeue(out seen));
        Assert.Equal(pack, seen.Body);

        // Fetch: key, member sign-in, admin, reader secret.
        foreach (var credential in new[] { key, mikkel, anders, Reader })
        {
            Assert.Equal(HttpStatusCode.OK, (await GitAsync(client, HttpMethod.Get, Refs + "git-upload-pack", credential)).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await GitAsync(client, HttpMethod.Post, "/x/agentics/git/service-answers.git/git-upload-pack", credential, body: [1, 2])).StatusCode);
        }

        // Refusals: no credential, another project's key, the reader or a person pushing, a wrong reader,
        // a project that does not exist. All the same bare 403.
        await AssertRefusedAsync(await GitAsync(client, HttpMethod.Get, Refs + "git-upload-pack"));
        await AssertRefusedAsync(await GitAsync(client, HttpMethod.Get, Refs + "git-receive-pack", otherKey));
        await AssertRefusedAsync(await GitAsync(client, HttpMethod.Post, "/x/agentics/git/service-answers.git/git-receive-pack", otherKey, body: pack));
        await AssertRefusedAsync(await GitAsync(client, HttpMethod.Get, Refs + "git-receive-pack", Reader));
        await AssertRefusedAsync(await GitAsync(client, HttpMethod.Post, "/x/agentics/git/service-answers.git/git-receive-pack", Reader, body: pack));
        await AssertRefusedAsync(await GitAsync(client, HttpMethod.Get, Refs + "git-receive-pack", mikkel));
        await AssertRefusedAsync(await GitAsync(client, HttpMethod.Get, Refs + "git-upload-pack", "aipgr_wrong"));
        await AssertRefusedAsync(await GitAsync(client, HttpMethod.Get, "/x/agentics/git/no-such.git/info/refs?service=git-upload-pack", key));
        // A person who is not a member may not fetch.
        await AssertRefusedAsync(await GitAsync(client, HttpMethod.Get, "/x/agentics/git/parts-lookup.git/info/refs?service=git-upload-pack", mikkel));

        // Revoked key: refused.
        var mint = await SendAsync(client, HttpMethod.Post, "/api/v1/projects/service-answers/apps/answers/stages/dev/credentials", mikkel, new { label = "short" });
        var shortKey = mint.Body!["key"]!.GetValue<string>();
        Assert.Equal(HttpStatusCode.OK, (await GitAsync(client, HttpMethod.Get, Refs + "git-receive-pack", shortKey)).StatusCode);
        var revoke = await SendAsync(client, HttpMethod.Delete, $"/api/v1/projects/service-answers/apps/answers/stages/dev/credentials/{mint.Body!["id"]!.GetValue<string>()}", mikkel);
        Assert.True(revoke.Status is HttpStatusCode.OK or HttpStatusCode.NoContent, revoke.Status.ToString());
        await AssertRefusedAsync(await GitAsync(client, HttpMethod.Get, Refs + "git-receive-pack", shortKey));

        // Only smart HTTP is served.
        Assert.Equal(HttpStatusCode.NotFound, (await GitAsync(client, HttpMethod.Get, "/x/agentics/git/service-answers.git/HEAD", key)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await GitAsync(client, HttpMethod.Get, "/x/agentics/git/service-answers.git/info/refs?service=other", key)).StatusCode);
    }

    [Fact]
    public async Task A_repo_that_could_not_be_made_is_pending_until_the_reconcile_loop_makes_it()
    {
        await using var git = new FakeGitHost();
        var (factory, client) = Platform(git);
        using var _ = factory;
        var mikkel = await TokenAsync(client, Mikkel);
        git.Down = true;
        var (_, key, _) = await RegisterAsync(client, mikkel, "service-answers", "answers");
        var meta = await SendAsync(client, HttpMethod.Get, "/x/agentics/projects/service-answers/git", mikkel);
        Assert.Equal("pending", meta.Body!["state"]!.GetValue<string>());
        var waiting = await GitAsync(client, HttpMethod.Get, "/x/agentics/git/service-answers.git/info/refs?service=git-receive-pack", key);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, waiting.StatusCode);
        Assert.False(waiting.Headers.Contains("WWW-Authenticate"));
        Assert.False((await SendAsync(client, HttpMethod.Get, "/healthz")).Body!["git"]!.GetValue<bool>());

        git.Down = false;
        await factory.Services.GetRequiredService<GitHost>().ReconcileAsync(Ct);
        meta = await SendAsync(client, HttpMethod.Get, "/x/agentics/projects/service-answers/git", mikkel);
        Assert.Equal("ready", meta.Body!["state"]!.GetValue<string>());
        Assert.Equal(HttpStatusCode.OK, (await GitAsync(client, HttpMethod.Get, "/x/agentics/git/service-answers.git/info/refs?service=git-receive-pack", key)).StatusCode);

        // The git host lost its repos (volume reset): the proxy answers 503 and the repo comes back.
        git.Tokens.Clear();
        var lost = await GitAsync(client, HttpMethod.Get, "/x/agentics/git/service-answers.git/info/refs?service=git-receive-pack", key);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, lost.StatusCode);
        Assert.False(lost.Headers.Contains("WWW-Authenticate"));
        await factory.Services.GetRequiredService<GitHost>().ReconcileAsync(Ct);
        Assert.Equal(HttpStatusCode.OK, (await GitAsync(client, HttpMethod.Get, "/x/agentics/git/service-answers.git/info/refs?service=git-receive-pack", key)).StatusCode);
    }

    [Fact]
    public async Task Seed_projects_get_a_repo_only_when_they_opt_in_and_an_existing_repo_is_found_again()
    {
        await using var git = new FakeGitHost();
        git.Tokens["tangkraft/with-repo"] = "repo-token-made-before-a-platform-reset";
        var seed = $$"""
            [ { "id": "with-repo", "displayName": "With Repo", "owner": "{{Mikkel}}", "repo": true },
              { "id": "no-repo", "displayName": "No Repo", "owner": "{{Mikkel}}" } ]
            """;
        var (factory, client) = Platform(git, seed);
        using var _ = factory;
        await factory.Services.GetRequiredService<GitHost>().ReconcileAsync(Ct);
        var mikkel = await TokenAsync(client, Mikkel);
        var with = await SendAsync(client, HttpMethod.Get, "/api/v1/projects/with-repo", mikkel);
        Assert.Equal("ready", with.Body!["extensions"]!["agentics.project"]!["repo"]!["state"]!.GetValue<string>());
        var without = await SendAsync(client, HttpMethod.Get, "/api/v1/projects/no-repo", mikkel);
        Assert.Null(without.Body!["extensions"]!["agentics.project"]!["repo"]);
        Assert.Equal("none", (await SendAsync(client, HttpMethod.Get, "/x/agentics/projects/no-repo/git", mikkel)).Body!["state"]!.GetValue<string>());

        Assert.Equal(HttpStatusCode.OK, (await GitAsync(client, HttpMethod.Get, "/x/agentics/git/with-repo.git/info/refs?service=git-upload-pack", Reader)).StatusCode);
        Assert.True(git.Seen.TryDequeue(out var seen));
        Assert.Equal("Bearer repo-token-made-before-a-platform-reset", seen.Headers["Authorization"]);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await GitAsync(client, HttpMethod.Get, "/x/agentics/git/no-repo.git/info/refs?service=git-upload-pack", Reader)).StatusCode);
    }
}
