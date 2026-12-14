using System.Net;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Mvc.Testing;
using static AIPlatform.Emulator.Tests.PlatformFixture;

namespace AIPlatform.Emulator.Tests;

/// <summary>Draft 3 discovery and header rules: <c>inference.anthropic</c> only when Messages is served (D6.3-1),
/// <c>anthropic-beta</c> as a platform allow-list (D9.1-3), <c>unknown</c> rather than <c>global</c> as a model's and a
/// served geography (D9.6-6).</summary>
[Collection(nameof(PlatformCollection))]
public sealed class Draft3DiscoveryTests(PlatformFixture fx)
{
    /// <summary>The fixture's platform plus a scripted upstream with one Messages model and one OpenAI-only model.</summary>
    internal static string MessagesSeed(string extra = "") => Seed()
        .Replace("""
            { "id": "foundry", "kind": "foundry-emulator",
            """, """
            { "id": "fake", "kind": "fake" },
                { "id": "foundry", "kind": "foundry-emulator",
            """)
        .Replace("""
            "tierDefaults":
            """, extra + """
            "tierDefaults":
            """)
        .Replace("""
            "models": [
            """, """
            "models": [
                { "id": "claude-eu", "family": "claude-fake", "kinds": ["chat"], "protocols": ["anthropic.messages"], "geography": ["SE"], "upstream": "fake", "deployment": "claude-fake" },
                { "id": "claude-anywhere", "family": "claude-fake-2", "kinds": ["chat"], "protocols": ["anthropic.messages"], "geography": ["global"], "upstream": "fake", "deployment": "claude-fake-2" },
            """);

    private HttpClient Platform(string seed) =>
        fx.CreatePlatform(seed, NewDataDir()).CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

    [Fact]
    public async Task Inference_anthropic_is_advertised_only_when_messages_is_served_and_the_grant_echo_follows_its_roles()
    {
        var c = Platform(MessagesSeed());
        var discovery = (await SendAsync(c, HttpMethod.Get, "/.well-known/ai-platform")).Body!;
        Assert.Contains("anthropic.messages", discovery["models"]!["protocols"]!.AsArray().Select(n => n!.GetValue<string>()));
        Assert.Equal(PlatformUrl + "/anthropic", discovery["inference"]!["anthropic"]!["baseUrl"]!.GetValue<string>());

        var token = await TokenAsync(c, Mikkel);
        // A grant whose only role speaks Messages echoes anthropic and not openai.
        var messagesOnly = await RegisterWithoutKeyAsync(c, token, "echo", "messages",
            new { roles = new object[] { new { name = "claude-eu" } }, dataBoundary = new[] { "EU" } });
        Assert.Equal("active", messagesOnly["status"]!.GetValue<string>());
        Assert.Equal(PlatformUrl + "/anthropic", messagesOnly["inference"]!["anthropic"]!.GetValue<string>());
        Assert.False(messagesOnly["inference"]!.AsObject().ContainsKey("openai"));

        // One that speaks only OpenAI protocols echoes openai and not anthropic.
        var openAIOnly = await RegisterWithoutKeyAsync(c, token, "echo", "openai",
            new { roles = new object[] { new { name = "chat-eu" } }, dataBoundary = new[] { "EU" } });
        Assert.Equal(PlatformUrl + "/openai/v1", openAIOnly["inference"]!["openai"]!.GetValue<string>());
        Assert.False(openAIOnly["inference"]!.AsObject().ContainsKey("anthropic"));

        // A denied grant reaches no model, so it echoes neither.
        var denied = await SendAsync(c, HttpMethod.Put, "/api/v1/projects/echo/apps/messages/stages/dev", token,
            new { roles = new object[] { new { name = "claude-anywhere" } }, dataBoundary = new[] { "EU" } });
        Assert.Equal(HttpStatusCode.OK, denied.Status);
        Assert.Equal("denied", denied.Body!["status"]!.GetValue<string>());
        Assert.Empty(denied.Body["inference"]!.AsObject());
    }

    private static async Task<(HttpStatusCode Status, JsonNode? Body, HttpResponseMessage Response)> Messages(HttpClient c, string key, string? beta,
        string path = "/anthropic/v1/messages") =>
        await SendAsync(c, HttpMethod.Post, path, null, new { model = "claude-eu", max_tokens = 16, messages = new[] { new { role = "user", content = "Hej" } } },
            r =>
            {
                r.Headers.TryAddWithoutValidation("x-api-key", key);
                r.Headers.TryAddWithoutValidation("anthropic-version", "2023-06-01");
                if (beta is not null) r.Headers.TryAddWithoutValidation("anthropic-beta", beta);
            });

    private async Task<(HttpClient Client, string Key)> MessagesKeyAsync(string extra = "")
    {
        var c = Platform(MessagesSeed(extra));
        var token = await TokenAsync(c, Mikkel);
        var (_, key, _) = await RegisterAsync(c, token, "betas", "app",
            new { roles = new object[] { new { name = "claude-eu" } }, dataBoundary = new[] { "EU" } });
        return (c, key);
    }

    [Fact]
    public async Task A_beta_off_the_default_allow_list_is_refused_with_field_not_allowed_on_messages_and_count_tokens()
    {
        var (c, key) = await MessagesKeyAsync();
        Assert.Equal(HttpStatusCode.OK, (await Messages(c, key, null)).Status);
        Assert.Equal(HttpStatusCode.OK, (await Messages(c, key, "claude-code-20250219,interleaved-thinking-2025-05-14")).Status);

        foreach (var path in new[] { "/anthropic/v1/messages", "/anthropic/v1/messages/count_tokens" })
        {
            // A longer cache lifetime is a retention choice: not the caller's to make.
            var refused = await Messages(c, key, "claude-code-20250219, extended-cache-ttl-2025-04-11", path);
            Assert.Equal(HttpStatusCode.BadRequest, refused.Status);
            Assert.Equal("error", refused.Body!["type"]!.GetValue<string>());
            Assert.Equal("invalid_request_error", refused.Body["error"]!["type"]!.GetValue<string>());
            Assert.StartsWith("field_not_allowed: anthropic-beta: 'extended-cache-ttl-2025-04-11'", refused.Body["error"]!["message"]!.GetValue<string>());
        }
        // Two header lines are one list: each value is judged.
        var twoLines = await SendAsync(c, HttpMethod.Post, "/anthropic/v1/messages", null,
            new { model = "claude-eu", max_tokens = 16, messages = new[] { new { role = "user", content = "Hej" } } },
            r =>
            {
                r.Headers.TryAddWithoutValidation("x-api-key", key);
                r.Headers.TryAddWithoutValidation("anthropic-version", "2023-06-01");
                r.Headers.TryAddWithoutValidation("anthropic-beta", "claude-code-20250219");
                r.Headers.TryAddWithoutValidation("anthropic-beta", "files-api-2025-04-14");
            });
        Assert.Equal(HttpStatusCode.BadRequest, twoLines.Status);
    }

    /// <summary>The header of Claude Code 2.1.347's first request, captured verbatim against a local server
    /// (2026-12-14). A default list that refuses it costs every Claude Code session a refusal before it falls back.</summary>
    internal const string ClaudeCodeBetas =
        "claude-code-20250219,interleaved-thinking-2025-05-14,context-management-2025-06-27,thinking-token-count-2026-05-13,advanced-tool-use-2025-11-20";

    [Fact]
    public async Task The_default_list_admits_what_Claude_Code_sends_and_still_refuses_retention_and_price_betas()
    {
        var (c, key) = await MessagesKeyAsync();
        Assert.Equal(HttpStatusCode.OK, (await Messages(c, key, ClaudeCodeBetas)).Status);
        Assert.Equal(HttpStatusCode.OK, (await Messages(c, key, ClaudeCodeBetas, "/anthropic/v1/messages/count_tokens")).Status);
        // What the list deliberately leaves out: retention, a price class, data stored or fetched at the upstream.
        foreach (var beta in new[] { "extended-cache-ttl-2025-04-11", "context-1m-2025-08-07", "files-api-2025-04-14", "mcp-client-2025-04-04", "code-execution-2025-08-25" })
        {
            var refused = await Messages(c, key, ClaudeCodeBetas + "," + beta);
            Assert.Equal(HttpStatusCode.BadRequest, refused.Status);
            Assert.StartsWith($"field_not_allowed: anthropic-beta: '{beta}'", refused.Body!["error"]!["message"]!.GetValue<string>());
        }
    }

    [Fact]
    public async Task The_operator_replaces_the_list_and_an_empty_list_allows_none()
    {
        var (c, key) = await MessagesKeyAsync("""
            "anthropicBetas": [" context-1m-2025-08-07 "],
            """);
        Assert.Equal(HttpStatusCode.OK, (await Messages(c, key, "context-1m-2025-08-07")).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await Messages(c, key, "claude-code-20250219")).Status);

        var (none, noneKey) = await MessagesKeyAsync("""
            "anthropicBetas": [],
            """);
        Assert.Equal(HttpStatusCode.OK, (await Messages(none, noneKey, null)).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await Messages(none, noneKey, "claude-code-20250219")).Status);
    }

    [Fact]
    public void A_list_value_with_a_comma_stops_the_platform()
    {
        var failure = StartFailure(() => fx.CreatePlatform(MessagesSeed("""
            "anthropicBetas": ["a,b"],
            """), NewDataDir()), []);
        Assert.Contains("anthropicBetas", failure.ToString());
    }

    [Fact]
    public async Task A_model_declared_global_is_published_and_served_as_unknown_and_lies_only_within_a_global_boundary()
    {
        // The project policy must admit it too: an EU policy keeps every unknown model out of every grant.
        var c = Platform(MessagesSeed().Replace("\"projectPolicy\": { \"dataBoundary\": [\"EU\"]", "\"projectPolicy\": { \"dataBoundary\": [\"EU\", \"global\"]"));
        var discovery = (await SendAsync(c, HttpMethod.Get, "/.well-known/ai-platform")).Body!;
        var dataPlane = discovery["dataBoundary"]!["dataPlane"]!.AsArray().Select(g => g!.GetValue<string>()).ToList();
        Assert.DoesNotContain("global", dataPlane);
        Assert.DoesNotContain("unknown", dataPlane);

        var token = await TokenAsync(c, Mikkel);
        var catalogue = (await SendAsync(c, HttpMethod.Get, "/api/v1/models", token)).Body!;
        var all = catalogue["models"]!.AsArray().SelectMany(m => m!["geography"]!.AsArray().Select(g => g!.GetValue<string>())).ToList();
        Assert.DoesNotContain("global", all);
        var anywhere = catalogue["models"]!.AsArray().Single(m => m!["id"]!.GetValue<string>() == "claude-anywhere")!;
        Assert.Equal(["unknown"], anywhere["geography"]!.AsArray().Select(g => g!.GetValue<string>()));
        // The fixture's OpenAI model declared global too.
        Assert.Equal(["unknown"], catalogue["models"]!.AsArray().Single(m => m!["id"]!.GetValue<string>() == "chat-global")!["geography"]!.AsArray().Select(g => g!.GetValue<string>()));

        // Within a global boundary it is granted, and the served-geography header says unknown, never global.
        var (grant, key, _) = await RegisterAsync(c, token, "geo", "app",
            new { roles = new object[] { new { name = "claude-anywhere" } }, dataBoundary = new[] { "global" } });
        Assert.Equal(["unknown"], grant["roles"]!["claude-anywhere"]!["geography"]!.AsArray().Select(g => g!.GetValue<string>()));
        var answer = await SendAsync(c, HttpMethod.Post, "/anthropic/v1/messages", null,
            new { model = "claude-anywhere", max_tokens = 16, messages = new[] { new { role = "user", content = "Hej" } } },
            r => { r.Headers.TryAddWithoutValidation("x-api-key", key); r.Headers.TryAddWithoutValidation("anthropic-version", "2023-06-01"); });
        Assert.Equal(HttpStatusCode.OK, answer.Status);
        Assert.Equal("unknown", answer.Response.Headers.GetValues("ai-platform-geography").Single());
    }

    [Theory]
    [InlineData("unknown", "global", true)]
    [InlineData("unknown", "EU", false)]
    [InlineData("unknown", "unknown", false)]
    [InlineData("global", "EU", false)]
    [InlineData("global", "global", true)]
    [InlineData("SE", "EU", true)]
    [InlineData("local", "local", true)]
    public void Unknown_is_within_no_geography_but_global(string geography, string boundary, bool within) =>
        Assert.Equal(within, Geo.Within([geography], [boundary]));

    [Theory]
    [InlineData("global", "unknown")]
    [InlineData("SE", "SE")]
    [InlineData("global,unknown", "unknown")]
    [InlineData("", "")]
    public void A_usage_row_recorded_before_draft_3_reads_global_as_unknown(string stored, string published) =>
        Assert.Equal(published, Geo.Served(stored));

    [Fact]
    public void A_role_granted_before_draft_3_with_global_in_state_is_rendered_as_unknown()
    {
        var config = new EmulatorConfig();
        var reg = new RegistrationRecord
        {
            Project = "p", App = "a", Stage = "dev", Status = "active",
            Roles = { ["chat"] = new GrantedRole { Model = "m", Geography = ["global"], Attestation = "declared", Protocols = ["openai.chat"] } },
        };
        var rendered = Grants.Render(config, reg);
        Assert.Equal(["unknown"], rendered["roles"]!["chat"]!["geography"]!.AsArray().Select(g => g!.GetValue<string>()));
    }
}
