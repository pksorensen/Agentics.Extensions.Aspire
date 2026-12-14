using System.Net;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Mvc.Testing;
using static AIPlatform.Emulator.Tests.PlatformFixture;

namespace AIPlatform.Emulator.Tests;

/// <summary>Draft 3 discovery and header rules: <c>inference.anthropic</c> only when Messages is served (D6.3-1),
/// <c>anthropic-beta</c> as a platform allow-list (D9.1-3).</summary>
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
}
