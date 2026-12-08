using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using static AIPlatform.Emulator.Tests.PlatformFixture;

namespace AIPlatform.Emulator.Tests;

/// <summary><c>/x/agentics/mcp</c> (port contract P§4.4) in front of the real Foundry emulator's MCP server, and the key mirror's git context (P§4.5).</summary>
[Collection(nameof(PlatformCollection))]
public sealed class McpTests(PlatformFixture fixture)
{
    private const string Theme = """
        { "cssVars": { "--accent": "#1f6f5c", "bad": "x", "--evil": "red; } body { display:none" },
          "dark": { "--accent": "#7fd1b9" },
          "mark": { "bg": "#0b2e26", "fg": "#f4c95d" },
          "words": { "Repository klar": "Repo klar hos Tangkraft" } }
        """;

    private (WebApplicationFactory<Program> Factory, HttpClient Client) Platform(FakeGitHost? git = null, bool theme = false, bool foundry = true)
    {
        var seed = JsonNode.Parse(Seed())!.AsObject();
        if (theme) seed["mcp"] = new JsonObject { ["cardTheme"] = JsonNode.Parse(Theme) };
        if (!foundry) seed["upstreams"]![0]!["kind"] = "openai";
        var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("AIP_EMULATOR_JSON", seed.ToJsonString());
            b.UseSetting("AIP_DATA_DIR", NewDataDir());
            if (git is not null)
            {
                b.UseSetting("AIPLATFORM_GIT_URL", "http://git.test");
                b.UseSetting("AIPLATFORM_GIT_ADMIN_TOKEN", FakeGitHost.AdminToken);
                b.UseSetting("AIPLATFORM_GIT_OWNER", "tangkraft");
                b.UseSetting("AIPLATFORM_GIT_READER", "aipgr_0123456789abcdefABCDEF0123456789");
            }
            b.ConfigureTestServices(s =>
            {
                s.AddHttpClient("upstream").ConfigurePrimaryHttpMessageHandler(() => fixture.FoundryHandler);
                if (git is not null) s.AddHttpClient("git").ConfigurePrimaryHttpMessageHandler(() => git.Handler);
            });
            b.ConfigureLogging(l => l.ClearProviders());
        });
        return (factory, factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false }));
    }

    private static async Task<(HttpStatusCode Status, string Text, HttpResponseMessage Response)> Mcp(HttpClient client, string? key, object message, string header = "api-key")
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/x/agentics/mcp") { Content = JsonContent.Create(message) };
        request.Headers.Accept.ParseAdd("application/json, text/event-stream");
        if (key is not null)
        {
            if (header == "authorization") request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
            else request.Headers.TryAddWithoutValidation(header, key);
        }
        var response = await client.SendAsync(request, Ct);
        return (response.StatusCode, await response.Content.ReadAsStringAsync(Ct), response);
    }

    private static JsonNode Result(string text) => JsonNode.Parse(text)!["result"]!;

    [Fact]
    public async Task Discovery_lists_mcp_only_with_a_foundry_upstream_and_the_root_mcp_stays_404()
    {
        var doc = (await SendAsync(fixture.Client, HttpMethod.Get, "/.well-known/ai-platform")).Body!;
        var agentics = doc["extensions"]!["agentics"]!;
        Assert.Contains("mcp", agentics["endpoints"]!.AsArray().Select(e => e!.GetValue<string>()));
        Assert.Equal($"{PlatformUrl}/x/agentics/mcp", agentics["mcp"]!["url"]!.GetValue<string>());
        Assert.Equal("home", agentics["mcp"]!["serverName"]!.GetValue<string>());
        Assert.Equal("streamable-http", agentics["mcp"]!["transport"]!.GetValue<string>());
        Assert.Equal("key", agentics["mcp"]!["auth"]!.GetValue<string>());
        Assert.Equal("""["choose_project","show_pipeline"]""", agentics["mcp"]!["tools"]!.ToJsonString());
        Assert.True(agentics["mcp"]!["apps"]!.GetValue<bool>());
        Assert.Null(doc["inference"]!["mcp"]);
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(fixture.Client, HttpMethod.Post, "/mcp", body: new { })).Status);
        Assert.Equal(HttpStatusCode.MethodNotAllowed, (await SendAsync(fixture.Client, HttpMethod.Get, "/x/agentics/mcp")).Status);

        var (other, otherClient) = Platform(foundry: false);
        using var _ = other;
        var plain = (await SendAsync(otherClient, HttpMethod.Get, "/.well-known/ai-platform")).Body!;
        Assert.DoesNotContain("mcp", plain["extensions"]!["agentics"]!["endpoints"]!.AsArray().Select(e => e!.GetValue<string>()));
        Assert.Null(plain["extensions"]!["agentics"]!["mcp"]);
        Assert.Equal(HttpStatusCode.NotFound, (await Mcp(otherClient, "aip_x", new { jsonrpc = "2.0", id = 1, method = "ping" })).Status);
    }

    [Fact]
    public async Task A_key_reaches_homes_tools_and_the_picker_lists_the_keys_own_project_first()
    {
        await using var git = new FakeGitHost();
        var (factory, client) = Platform(git);
        using var _ = factory;
        var mikkel = await TokenAsync(client, Mikkel);
        // Two projects with a repo; the key on the MCP call is the second one's.
        await RegisterAsync(client, mikkel, "parts-lookup", "codex");
        var (_, key, _) = await RegisterAsync(client, mikkel, "service-answers", "codex");

        var init = await Mcp(client, key, new { jsonrpc = "2.0", id = 1, method = "initialize", @params = new { protocolVersion = "2025-06-18", capabilities = new { }, clientInfo = new { name = "test", version = "1" } } });
        Assert.Equal(HttpStatusCode.OK, init.Status);
        Assert.Equal("home", Result(init.Text)["serverInfo"]!["name"]!.GetValue<string>());
        Assert.False(init.Response.Headers.Contains("Mcp-Session-Id"));

        // A notification: the upstream's empty 202 passes through.
        var note = await Mcp(client, key, new { jsonrpc = "2.0", method = "notifications/initialized" });
        Assert.Equal(HttpStatusCode.Accepted, note.Status);
        Assert.Equal("", note.Text);

        var tools = Result((await Mcp(client, key, new { jsonrpc = "2.0", id = 2, method = "tools/list" }, "authorization")).Text);
        Assert.Equal(["choose_project", "show_pipeline"], tools["tools"]!.AsArray().Select(t => t!["name"]!.GetValue<string>()));

        var picked = Result((await Mcp(client, key, new { jsonrpc = "2.0", id = 3, method = "tools/call", @params = new { name = "choose_project", arguments = new { } } }, "x-api-key")).Text);
        var projects = picked["structuredContent"]!["projects"]!.AsArray();
        // The fixture's Foundry is shared, so Mikkel's keys from other tests may follow; the key's own project leads.
        Assert.Equal("service-answers", projects[0]!["label"]!.GetValue<string>());
        Assert.InRange(projects.Count, 2, 3);
        Assert.Equal(1, projects[0]!["number"]!.GetValue<int>());
        Assert.True(projects[0]!["hasRepository"]!.GetValue<bool>());

        // Nothing is metered: MCP calls never reach the usage ledger.
        Assert.DoesNotContain(factory.Services.GetRequiredService<PlatformStore>().UsageSnapshot(), u => u.Project == "service-answers");
    }

    [Fact]
    public async Task Refusals_are_problems_without_a_challenge_and_a_suspended_registration_is_403()
    {
        var none = await Mcp(fixture.Client, null, new { jsonrpc = "2.0", id = 1, method = "ping" });
        Assert.Equal(HttpStatusCode.Unauthorized, none.Status);
        Assert.Equal("invalid_credential", JsonNode.Parse(none.Text)!["code"]!.GetValue<string>());
        Assert.False(none.Response.Headers.Contains("WWW-Authenticate"));
        var wrong = await Mcp(fixture.Client, "aip_not-a-key", new { jsonrpc = "2.0", id = 1, method = "ping" }, "authorization");
        Assert.Equal(HttpStatusCode.Unauthorized, wrong.Status);
        Assert.False(wrong.Response.Headers.Contains("WWW-Authenticate"));

        var mikkel = await TokenAsync(fixture.Client, Mikkel);
        var anders = await TokenAsync(fixture.Client, Anders, "ai.admin");
        var (_, key, _) = await RegisterAsync(fixture.Client, mikkel, "mcp-kill", "codex");
        Assert.Equal(HttpStatusCode.OK, (await Mcp(fixture.Client, key, new { jsonrpc = "2.0", id = 1, method = "ping" })).Status);
        var suspended = await SendAsync(fixture.Client, HttpMethod.Post, "/api/v1/projects/mcp-kill/apps/codex/stages/dev/suspend", anders, new { reason = "MCP test by Anders Berg" });
        Assert.Equal(HttpStatusCode.OK, suspended.Status);
        var refused = await Mcp(fixture.Client, key, new { jsonrpc = "2.0", id = 2, method = "ping" });
        Assert.Equal(HttpStatusCode.Forbidden, refused.Status);
        Assert.Equal("registration_suspended", JsonNode.Parse(refused.Text)!["code"]!.GetValue<string>());
    }

    [Fact]
    public async Task An_upstream_that_forgot_the_key_is_mirrored_again_and_the_call_retried()
    {
        var mikkel = await TokenAsync(fixture.Client, Mikkel);
        var (_, key, credentialId) = await RegisterAsync(fixture.Client, mikkel, "mcp-forgot", "codex");
        var removed = await fixture.Foundry.SendAsync(new HttpRequestMessage(HttpMethod.Delete, $"/_emulator/keys/{credentialId}"), Ct);
        Assert.Equal(HttpStatusCode.OK, removed.StatusCode);
        var again = await Mcp(fixture.Client, key, new { jsonrpc = "2.0", id = 1, method = "tools/list" });
        Assert.Equal(HttpStatusCode.OK, again.Status);
        Assert.NotNull(Result(again.Text)["tools"]);
    }

    [Fact]
    public async Task The_card_theme_colours_and_rewords_home_cards_and_nothing_else()
    {
        var (factory, client) = Platform(theme: true);
        using var _ = factory;
        var mikkel = await TokenAsync(client, Mikkel);
        var (_, key, _) = await RegisterAsync(client, mikkel, "themed", "codex");

        var read = await Mcp(client, key, new { jsonrpc = "2.0", id = 1, method = "resources/read", @params = new { uri = "ui://home/choose-project.html" } });
        Assert.Equal(HttpStatusCode.OK, read.Status);
        Assert.Equal(read.Text.Length > 0 ? System.Text.Encoding.UTF8.GetByteCount(read.Text) : 0, (int)read.Response.Content.Headers.ContentLength!);
        var html = Result(read.Text)["contents"]![0]!["text"]!.GetValue<string>();
        var themeAt = html.IndexOf(":root { --accent: #1f6f5c; }", StringComparison.Ordinal);
        Assert.True(themeAt > 0 && themeAt < html.IndexOf("</style>", StringComparison.Ordinal), "the theme sits before the first </style>");
        Assert.Contains("@media (prefers-color-scheme: dark) { :root:not([data-theme=\"light\"]) { --accent: #7fd1b9; } }", html);
        Assert.Contains(":root[data-theme=\"dark\"] { --accent: #7fd1b9; }", html);
        Assert.Contains(".mark { background: #0b2e26; color: #f4c95d; }", html);
        Assert.Contains("Repo klar hos Tangkraft", html);
        Assert.DoesNotContain("Repository klar", html);
        // A name that is no custom property, or a value that would close the rule, is left out.
        Assert.DoesNotContain("display:none", html);
        Assert.DoesNotContain("bad:", html);

        var tools = await Mcp(client, key, new { jsonrpc = "2.0", id = 2, method = "tools/list" });
        Assert.DoesNotContain("#1f6f5c", tools.Text);

        // Without a theme the card is the upstream's, byte for byte.
        var (_, plainKey, _) = await RegisterAsync(fixture.Client, await TokenAsync(fixture.Client, Mikkel), "unthemed", "codex");
        var plain = await Mcp(fixture.Client, plainKey, new { jsonrpc = "2.0", id = 3, method = "resources/read", @params = new { uri = "ui://home/choose-project.html" } });
        var direct = await fixture.Foundry.SendAsync(new HttpRequestMessage(HttpMethod.Post, "/tangkraft-se/mcp")
        {
            Content = JsonContent.Create(new { jsonrpc = "2.0", id = 3, method = "resources/read", @params = new { uri = "ui://home/choose-project.html" } }),
            Headers = { { "api-key", AccountKey } },
        }, Ct);
        Assert.Equal(await direct.Content.ReadAsStringAsync(Ct), plain.Text);
    }

    [Fact]
    public async Task The_key_mirror_carries_git_remote_and_pipeline_url_only_for_a_project_with_a_repo()
    {
        await using var git = new FakeGitHost();
        var (factory, client) = Platform(git);
        using var _ = factory;
        var mikkel = await TokenAsync(client, Mikkel);
        var (_, _, withRepo) = await RegisterAsync(client, mikkel, "mirror-repo", "codex");
        var (_, _, plainId) = await RegisterAsync(fixture.Client, await TokenAsync(fixture.Client, Mikkel), "mirror-plain", "codex");

        var keys = JsonNode.Parse(await fixture.Foundry.GetStringAsync("/_emulator/keys", Ct))!.AsArray();
        JsonNode Context(string id) => keys.Single(k => k!["subscriptionId"]!.GetValue<string>() == id)!["context"]!;
        Assert.Equal("mirror-repo", Context(withRepo)["label"]!.GetValue<string>());
        Assert.Equal($"{PlatformUrl}/x/agentics/git/mirror-repo.git", Context(withRepo)["gitRemote"]!.GetValue<string>());
        Assert.Equal($"{PlatformUrl}/x/agentics/projects/mirror-repo/pipeline.json", Context(withRepo)["pipelineUrl"]!.GetValue<string>());
        Assert.Equal("", Context(plainId)["gitRemote"]!.GetValue<string>());
        Assert.Equal("", Context(plainId)["pipelineUrl"]!.GetValue<string>());
        // Token-free: neither the repo token nor the admin token is in the mirror.
        Assert.DoesNotContain(FakeGitHost.AdminToken, keys.ToJsonString());
        Assert.DoesNotContain("aipgr_", keys.ToJsonString());
    }
}
