using System.Net;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Mvc.Testing;
using static AIPlatform.Emulator.Tests.PlatformFixture;

namespace AIPlatform.Emulator.Tests;

/// <summary>Draft 3 discovery and header rules: <c>inference.anthropic</c> only when Messages is served (D6.3-1).</summary>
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
}
