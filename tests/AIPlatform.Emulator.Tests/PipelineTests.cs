using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using static AIPlatform.Emulator.Tests.PlatformFixture;

namespace AIPlatform.Emulator.Tests;

/// <summary>DEMO → PROD (port contract P§4.3) against the fake git host.</summary>
[Collection(nameof(PlatformCollection))]
public sealed class PipelineTests(PlatformFixture fixture)
{
    private const string Reader = "aipgr_0123456789abcdefABCDEF0123456789";
    private const string HookSecret = "tangkraft-hook-secret-0123456789";
    private const string Repo = "tangkraft/service-answers";

    private (WebApplicationFactory<Program> Factory, HttpClient Client) Platform(FakeGitHost git, bool hook = false)
    {
        var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("AIP_EMULATOR_JSON", Seed(extraSeedProjects: $$"""[ { "id": "no-repo", "displayName": "No Repo", "owner": "{{Mikkel}}" } ]"""));
            b.UseSetting("AIP_DATA_DIR", NewDataDir());
            b.UseSetting("AIPLATFORM_GIT_URL", "http://git.test");
            b.UseSetting("AIPLATFORM_GIT_ADMIN_TOKEN", FakeGitHost.AdminToken);
            b.UseSetting("AIPLATFORM_GIT_OWNER", "tangkraft");
            b.UseSetting("AIPLATFORM_GIT_READER", Reader);
            b.UseSetting("AIPLATFORM_PIPELINE_JSON", """{"service-answers":{"demo":"http://localhost:7373","prod":"http://localhost:7374"}}""");
            if (hook)
            {
                b.UseSetting("AIPLATFORM_GIT_HOOK_URL", "http://ai-emulator:8080/x/agentics/hooks/git");
                b.UseSetting("AIPLATFORM_GIT_HOOK_SECRET", HookSecret);
            }
            b.ConfigureTestServices(s =>
            {
                s.AddHttpClient("upstream").ConfigurePrimaryHttpMessageHandler(() => fixture.FoundryHandler);
                s.AddHttpClient("git").ConfigurePrimaryHttpMessageHandler(() => git.Handler);
            });
            b.ConfigureLogging(l => l.ClearProviders());
        });
        return (factory, factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false }));
    }

    private static string Path(string p = "service-answers", string rest = "") => $"/x/agentics/projects/{p}/pipeline{rest}";

    private static List<ActivityRecord> Activity(WebApplicationFactory<Program> f, string kind) =>
        f.Services.GetRequiredService<PlatformStore>().ActivitySnapshot().Where(a => a.Kind == kind).ToList();

    [Fact]
    public async Task Discovery_lists_the_pipeline_with_git_and_the_hook_only_when_configured()
    {
        await using var git = new FakeGitHost();
        var (factory, client) = Platform(git);
        using var _ = factory;
        var doc = (await SendAsync(client, HttpMethod.Get, "/.well-known/ai-platform")).Body!;
        var endpoints = doc["extensions"]!["agentics"]!["endpoints"]!.AsArray().Select(e => e!.GetValue<string>()).ToList();
        Assert.Contains("projects/{p}/pipeline", endpoints);
        Assert.Contains("projects/{p}/pipeline/approve", endpoints);
        Assert.Contains("projects/{p}/pipeline/environments/{env}/deployed", endpoints);
        Assert.Contains("projects/{p}/pipeline.json", endpoints);
        Assert.DoesNotContain("hooks/git", endpoints);
        var gitMember = doc["extensions"]!["agentics"]!["git"]!;
        Assert.Equal("""["demo","prod"]""", gitMember["environments"]!.ToJsonString());
        Assert.Equal("required", gitMember["approval"]!["prod"]!.GetValue<string>());
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(client, HttpMethod.Post, "/x/agentics/hooks/git", body: new { })).Status);

        var (hooked, hookedClient) = Platform(git, hook: true);
        using var __ = hooked;
        var hookedDoc = (await SendAsync(hookedClient, HttpMethod.Get, "/.well-known/ai-platform")).Body!;
        Assert.Contains("hooks/git", hookedDoc["extensions"]!["agentics"]!["endpoints"]!.AsArray().Select(e => e!.GetValue<string>()));

        var plain = (await SendAsync(fixture.Client, HttpMethod.Get, "/.well-known/ai-platform")).Body!;
        Assert.DoesNotContain("projects/{p}/pipeline",
            plain["extensions"]!["agentics"]!["endpoints"]!.AsArray().Select(e => e!.GetValue<string>()));
        var mikkel = await TokenAsync(fixture.Client, Mikkel);
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(fixture.Client, HttpMethod.Get, Path(), mikkel)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(fixture.Client, HttpMethod.Get, Path(rest: ".json"))).Status);
    }

    [Fact]
    public async Task Demo_follows_main_and_an_admin_approves_exactly_the_commit_demo_runs()
    {
        await using var git = new FakeGitHost();
        var (factory, client) = Platform(git);
        using var _ = factory;
        var mikkel = await TokenAsync(client, Mikkel);
        var anders = await TokenAsync(client, Anders, "ai.develop ai.admin");
        var (_, key, _) = await RegisterAsync(client, mikkel, "service-answers", "answers");

        // Nothing pushed yet: empty, both environments none, approve has nothing to take.
        var empty = await SendAsync(client, HttpMethod.Get, Path(), mikkel);
        Assert.Equal(HttpStatusCode.OK, empty.Status);
        Assert.Equal("service-answers", empty.Body!["project"]!.GetValue<string>());
        Assert.Equal("http://localhost:7300/x/agentics/git/service-answers.git", empty.Body!["remote"]!.GetValue<string>());
        Assert.Empty(empty.Body!["commits"]!.AsArray());
        Assert.Equal("none", empty.Body!["environments"]!["demo"]!["state"]!.GetValue<string>());
        Assert.Null(empty.Body!["environments"]!["demo"]!["url"]);
        Assert.Equal("none", empty.Body!["environments"]!["prod"]!["state"]!.GetValue<string>());
        Assert.Equal(0, empty.Body!["pendingChanges"]!.GetValue<int>());
        var nothing = await SendAsync(client, HttpMethod.Post, Path(rest: "/approve"), anders, new { commit = new string('a', 40) });
        Assert.Equal(HttpStatusCode.Conflict, nothing.Status);
        Assert.Equal("nothing_to_approve", nothing.Body!["code"]!.GetValue<string>());

        // An old commit: DEMO live (nobody reports, 20 s passed); a fresh one on top: deploying.
        var first = git.Push(Repo, "First version of Service Answers", when: DateTimeOffset.UtcNow.AddHours(-1));
        var view = await SendAsync(client, HttpMethod.Get, Path(), mikkel);
        var demo = view.Body!["environments"]!["demo"]!;
        Assert.Equal("live", demo["state"]!.GetValue<string>());
        Assert.Equal(first, demo["commit"]!.GetValue<string>());
        Assert.False(demo["reported"]!.GetValue<bool>());
        Assert.Equal("http://localhost:7373", demo["url"]!.GetValue<string>());
        var c0 = view.Body!["commits"]![0]!;
        Assert.Equal(first[..7], c0["shortSha"]!.GetValue<string>());
        Assert.Equal("First version of Service Answers", c0["message"]!.GetValue<string>()); // first line only
        Assert.Equal("Mikkel Lund", c0["author"]!.GetValue<string>());
        Assert.Equal(1, view.Body!["pendingChanges"]!.GetValue<int>());

        var second = git.Push(Repo, "Answers cite the manual");
        view = await SendAsync(client, HttpMethod.Get, Path(), mikkel);
        Assert.Equal("deploying", view.Body!["environments"]!["demo"]!["state"]!.GetValue<string>());
        Assert.Equal(second, view.Body!["environments"]!["demo"]!["commit"]!.GetValue<string>());
        Assert.Equal(2, view.Body!["pendingChanges"]!.GetValue<int>());

        // Who may look and approve.
        Assert.Equal(HttpStatusCode.Unauthorized, (await SendAsync(client, HttpMethod.Get, Path())).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await SendAsync(client, HttpMethod.Get, Path(), key)).Status);
        var (_, _, _) = await RegisterAsync(client, anders, "parts-lookup", "lookup");
        var noRepo = await SendAsync(client, HttpMethod.Post, Path("no-repo", "/approve"), anders, new { commit = second });
        Assert.Equal(HttpStatusCode.Conflict, noRepo.Status); // a seeded project without a repo: DEMO runs nothing
        Assert.Equal("nothing_to_approve", noRepo.Body!["code"]!.GetValue<string>());
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(client, HttpMethod.Get, Path("parts-lookup"), mikkel)).Status);
        var member = await SendAsync(client, HttpMethod.Post, Path(rest: "/approve"), mikkel, new { commit = second });
        Assert.Equal(HttpStatusCode.Forbidden, member.Status);
        Assert.Equal("scope_required", member.Body!["code"]!.GetValue<string>());
        var bare = await SendAsync(client, HttpMethod.Post, Path(rest: "/approve"), anders, new { });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, bare.Status);
        var stale = await SendAsync(client, HttpMethod.Post, Path(rest: "/approve"), anders, new { commit = first });
        Assert.Equal(HttpStatusCode.Conflict, stale.Status);
        Assert.Equal("commit_not_on_demo", stale.Body!["code"]!.GetValue<string>());
        Assert.Null((await SendAsync(client, HttpMethod.Get, Path(rest: ".json"))).Body!["prod"]);

        var approved = await SendAsync(client, HttpMethod.Post, Path(rest: "/approve"), anders, new { commit = second.ToUpperInvariant(), reason = "Reviewed" });
        Assert.Equal(HttpStatusCode.OK, approved.Status);
        var prod = approved.Body!["environments"]!["prod"]!;
        Assert.Equal("live", prod["state"]!.GetValue<string>());
        Assert.Equal(second, prod["commit"]!.GetValue<string>());
        Assert.Equal("Answers cite the manual", prod["message"]!.GetValue<string>());
        Assert.Equal("Anders Berg", prod["approvedBy"]!.GetValue<string>());
        Assert.Equal(Anders, prod["approvedByUsername"]!.GetValue<string>());
        Assert.Equal("Reviewed", prod["reason"]!.GetValue<string>());
        Assert.Equal("http://localhost:7374", prod["url"]!.GetValue<string>());
        Assert.Equal(0, approved.Body!["pendingChanges"]!.GetValue<int>());

        // The anonymous document Foundry's show_pipeline reads: approval only, nothing else.
        var pub = await SendAsync(client, HttpMethod.Get, Path(rest: ".json"));
        Assert.Equal(HttpStatusCode.OK, pub.Status);
        Assert.Equal(["prod", "domain"], pub.Body!.AsObject().Select(kv => kv.Key));
        Assert.Equal(["commit", "message", "approvedBy", "approvedOn"], pub.Body!["prod"]!.AsObject().Select(kv => kv.Key));
        Assert.Equal(second, pub.Body!["prod"]!["commit"]!.GetValue<string>());
        var fromPortal = await SendAsync(client, HttpMethod.Get, Path(rest: ".json"), tweak: r => r.Headers.Add("Origin", PortalOrigin));
        Assert.False(fromPortal.Response.Headers.Contains("Access-Control-Allow-Origin")); // never CORS: Foundry reads it server-side
        var preflight = await SendAsync(client, HttpMethod.Options, Path(rest: "/approve"), tweak: r =>
        {
            r.Headers.Add("Origin", PortalOrigin);
            r.Headers.Add("Access-Control-Request-Method", "POST");
        });
        Assert.Equal(HttpStatusCode.NoContent, preflight.Status);
        Assert.Contains("POST", preflight.Response.Headers.GetValues("Access-Control-Allow-Methods").Single());
        Assert.Equal(PortalOrigin, preflight.Response.Headers.GetValues("Access-Control-Allow-Origin").Single());
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(client, HttpMethod.Get, Path("no-such-project", ".json"))).Status);

        // A newer push leaves PROD where it is and counts what waits.
        git.Push(Repo, "Third");
        view = await SendAsync(client, HttpMethod.Get, Path(), mikkel);
        Assert.Equal(second, view.Body!["environments"]!["prod"]!["commit"]!.GetValue<string>());
        Assert.Equal(1, view.Body!["pendingChanges"]!.GetValue<int>());

        var approvals = Activity(factory, "pipeline.approved");
        Assert.Single(approvals);
        Assert.Equal("service-answers", approvals[0].Project);
        Assert.Equal(3, Activity(factory, "pipeline.commit").Count); // one per new head, never repeated
        await factory.Services.GetRequiredService<Pipelines>().PollAsync(Ct);
        Assert.Equal(3, Activity(factory, "pipeline.commit").Count);
        var file = await File.ReadAllBytesAsync(System.IO.Path.Combine(factory.Services.GetRequiredService<PlatformStore>().DataDir, "activity.jsonl"), Ct);
        Assert.NotEqual(0xEF, file[0]); // no BOM: each line parses on its own
    }

    [Fact]
    public async Task A_deployer_reports_with_the_reader_or_the_project_key()
    {
        await using var git = new FakeGitHost();
        var (factory, client) = Platform(git);
        using var _ = factory;
        var mikkel = await TokenAsync(client, Mikkel);
        var anders = await TokenAsync(client, Anders, "ai.develop ai.admin");
        var (_, key, _) = await RegisterAsync(client, mikkel, "service-answers", "answers");
        var (_, otherKey, _) = await RegisterAsync(client, anders, "parts-lookup", "lookup");
        var head = git.Push(Repo, "First version");
        var demoDeployed = Path(rest: "/environments/demo/deployed");

        Assert.Equal("deploying", (await SendAsync(client, HttpMethod.Get, Path(), mikkel)).Body!["environments"]!["demo"]!["state"]!.GetValue<string>());
        Assert.Equal(HttpStatusCode.Unauthorized, (await SendAsync(client, HttpMethod.Post, demoDeployed, body: new { commit = head })).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(client, HttpMethod.Post, demoDeployed, otherKey, new { commit = head })).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await SendAsync(client, HttpMethod.Post, demoDeployed, "aipgr_wrong", new { commit = head })).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(client, HttpMethod.Post, demoDeployed, mikkel, new { commit = head })).Status);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await SendAsync(client, HttpMethod.Post, demoDeployed, Reader, new { commit = "abc" })).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(client, HttpMethod.Post, Path(rest: "/environments/test/deployed"), Reader, new { commit = head })).Status);

        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(client, HttpMethod.Post, demoDeployed, Reader, new { commit = head })).Status);
        var demo = (await SendAsync(client, HttpMethod.Get, Path(), mikkel)).Body!["environments"]!["demo"]!;
        Assert.Equal("live", demo["state"]!.GetValue<string>());
        Assert.True(demo["reported"]!.GetValue<bool>());

        // Once a deployer reports, an old unreported commit still waits for it (no 20 s guess).
        var next = git.Push(Repo, "Second", when: DateTimeOffset.UtcNow.AddHours(-1));
        demo = (await SendAsync(client, HttpMethod.Get, Path(), mikkel)).Body!["environments"]!["demo"]!;
        Assert.Equal("deploying", demo["state"]!.GetValue<string>());
        Assert.False(demo["reported"]!.GetValue<bool>());
        // The key in the api-key header counts too.
        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(client, HttpMethod.Post, demoDeployed, body: new { commit = next },
            tweak: r => r.Headers.Add("api-key", key))).Status);
        Assert.Equal("live", (await SendAsync(client, HttpMethod.Get, Path(), mikkel)).Body!["environments"]!["demo"]!["state"]!.GetValue<string>());

        var prodDeployed = Path(rest: "/environments/prod/deployed");
        var unapproved = await SendAsync(client, HttpMethod.Post, prodDeployed, Reader, new { commit = next });
        Assert.Equal(HttpStatusCode.Conflict, unapproved.Status);
        Assert.Equal("commit_not_approved", unapproved.Body!["code"]!.GetValue<string>());
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(client, HttpMethod.Post, Path(rest: "/approve"), anders, new { commit = next })).Status);
        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(client, HttpMethod.Post, prodDeployed, Reader, new { commit = next })).Status);
        Assert.Equal(HttpStatusCode.Conflict, (await SendAsync(client, HttpMethod.Post, prodDeployed, Reader, new { commit = head })).Status);
    }

    [Fact]
    public async Task Git_down_keeps_the_approval_and_refuses_to_approve_blind()
    {
        await using var git = new FakeGitHost();
        var (factory, client) = Platform(git);
        using var _ = factory;
        var mikkel = await TokenAsync(client, Mikkel);
        var anders = await TokenAsync(client, Anders, "ai.develop ai.admin");
        await RegisterAsync(client, mikkel, "service-answers", "answers");
        var head = git.Push(Repo, "First version");
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(client, HttpMethod.Post, Path(rest: "/approve"), anders, new { commit = head })).Status);

        git.Down = true;
        var view = await SendAsync(client, HttpMethod.Get, Path(), mikkel);
        Assert.Equal(HttpStatusCode.OK, view.Status);
        Assert.Empty(view.Body!["commits"]!.AsArray());
        Assert.Equal("none", view.Body!["environments"]!["demo"]!["state"]!.GetValue<string>());
        Assert.Equal(head, view.Body!["environments"]!["prod"]!["commit"]!.GetValue<string>());
        var blind = await SendAsync(client, HttpMethod.Post, Path(rest: "/approve"), anders, new { commit = head });
        Assert.Equal(HttpStatusCode.ServiceUnavailable, blind.Status);
        Assert.Equal("git_unavailable", blind.Body!["code"]!.GetValue<string>());
    }

    [Fact]
    public async Task The_signed_push_webhook_is_registered_and_verified()
    {
        await using var git = new FakeGitHost();
        var (factory, client) = Platform(git, hook: true);
        using var _ = factory;
        var mikkel = await TokenAsync(client, Mikkel);
        await RegisterAsync(client, mikkel, "service-answers", "answers");
        await factory.Services.GetRequiredService<Pipelines>().PollAsync(Ct);
        Assert.Equal(("http://ai-emulator:8080/x/agentics/hooks/git", HookSecret), git.Webhooks[Repo]);

        var head = git.Push(Repo, "Pushed while the platform listens");
        var body = $$"""{"id":"d1","type":"repository.pushed","occurredAt":"2026-12-09T10:00:00Z","owner":"tangkraft","project":"service-answers","repository":{"repoId":"repo"},"updates":[{"ref":"refs/heads/main","before":"{{new string('0', 40)}}","after":"{{head}}"}]}""";
        Task<HttpResponseMessage> Deliver(string secret, long ts)
        {
            var request = new HttpRequestMessage(HttpMethod.Post, "/x/agentics/hooks/git") { Content = new StringContent(body, Encoding.UTF8, "application/json") };
            var mac = HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes($"{ts}.{body}"));
            request.Headers.Add("X-Agentics-Timestamp", ts.ToString(System.Globalization.CultureInfo.InvariantCulture));
            request.Headers.Add("X-Agentics-Signature", "sha256=" + Convert.ToHexString(mac).ToLowerInvariant());
            return client.SendAsync(request, Ct);
        }
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        Assert.Equal(HttpStatusCode.Unauthorized, (await Deliver("wrong-secret-wrong-secret", now)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Deliver(HookSecret, now - 600)).StatusCode);
        Assert.Empty(Activity(factory, "pipeline.commit"));
        Assert.Equal(HttpStatusCode.NoContent, (await Deliver(HookSecret, now)).StatusCode);
        var commits = Activity(factory, "pipeline.commit");
        Assert.Single(commits);
        Assert.Contains(head[..7], commits[0].Text);
        Assert.Equal(HttpStatusCode.NoContent, (await Deliver(HookSecret, now)).StatusCode); // redelivery
        Assert.Single(Activity(factory, "pipeline.commit"));
    }
}
