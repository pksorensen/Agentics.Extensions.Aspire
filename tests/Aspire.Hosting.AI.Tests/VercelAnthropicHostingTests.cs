using System.Text.Json;
using System.Text.Json.Nodes;
using Aspire.Hosting.AI;
using Aspire.Hosting.ApplicationModel;

namespace Aspire.Hosting.AI.Tests;

/// <summary>Two hosted services as upstreams with one platform key (architecture A): <c>WithAnthropic</c>
/// (Messages-native) and <c>WithVercelAIGateway</c> with a data-plane mode, in the neutral catalog and in the
/// emulator's configuration.</summary>
public sealed class VercelAnthropicHostingTests
{
    private static string FakeEmulatorProject()
    {
        var dir = Path.Combine(AppContext.BaseDirectory, ".local", "fake-emulator");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "AIPlatform.Emulator.csproj");
        if (!File.Exists(path)) File.WriteAllText(path, "<Project Sdk=\"Microsoft.NET.Sdk.Web\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>");
        return path;
    }

    private static (IResourceBuilder<AIGatewayResource> Gateway, IResourceBuilder<ParameterResource> Key) Sample()
    {
        var builder = DistributedApplication.CreateBuilder(new DistributedApplicationOptions { DisableDashboard = true });
        builder.Configuration["Parameters:vendor-key"] = "vendor-key-VALUE";
        var key = builder.AddParameter("vendor-key", secret: true);
        var ai = builder.AddAIGateway("ai")
            .RunAsEmulator(o =>
            {
                o.HostPort = 7300;
                o.SourceProject = FakeEmulatorProject();
                o.DataDir = Path.Combine(AppContext.BaseDirectory, ".local", "ai-data-vendors");
            })
            .WithFakeLlm(m => m.Model("chat-fake", "fake-chat", "fake", ["SE"]).Default("chat", "chat-fake"));
        return (ai, key);
    }

    private static async Task<(Dictionary<string, object> Env, JsonNode Config)> ConfigAsync(IResourceBuilder<AIGatewayResource> ai)
    {
        var env = new Dictionary<string, object>();
        var resource = ai.Resource.Emulator!;
        var context = new EnvironmentCallbackContext(new DistributedApplicationExecutionContext(DistributedApplicationOperation.Run), resource, env);
        foreach (var callback in resource.Annotations.OfType<EnvironmentCallbackAnnotation>()) await callback.Callback(context);
        var json = env["AIP_EMULATOR_JSON"] switch { string s => s, IValueProvider p => (await p.GetValueAsync())!, var o => o.ToString()! };
        return (env, JsonNode.Parse(json)!);
    }

    private static JsonNode Upstream(JsonNode config, string id) => config["upstreams"]!.AsArray().Single(u => u!["id"]!.GetValue<string>() == id)!;

    [Fact]
    public async Task WithAnthropic_is_a_Messages_only_upstream_with_one_key_and_the_anthropic_provider()
    {
        var (ai, key) = Sample();
        ai.WithAnthropic(key, m => m.Model("claude", "claude-fake-large", "claude", ["global"]).Default("code", "claude"));

        var upstream = ai.Resource.Catalog.Upstreams.Single(u => u.Id == "anthropic");
        Assert.Equal((AIUpstreamKinds.OpenAICompatible, "https://api.anthropic.com/v1", "https://api.anthropic.com", AIDataPlaneModes.Full),
            (upstream.Kind, upstream.BaseUrl, upstream.AnthropicBaseUrl, upstream.DataPlane));
        // No key API at the provider: the provider kind is named, and there is no admin key to hold.
        Assert.Equal(("anthropic", (string?)null), (upstream.Native!.Kind, upstream.Native.AdminKeyParameter));
        Assert.Equal(["anthropic.messages"], ai.Resource.Catalog.Models.Single(m => m.PlatformModel == "claude").Protocols);
        Assert.DoesNotContain("VALUE", JsonSerializer.Serialize(ai.Resource.Catalog, new JsonSerializerOptions(JsonSerializerDefaults.Web)));

        var (env, config) = await ConfigAsync(ai);
        Assert.DoesNotContain("VALUE", config.ToJsonString());
        var anthropic = Upstream(config, "anthropic");
        Assert.Equal(("openai-compatible", "https://api.anthropic.com", "anthropic"),
            (anthropic["kind"]!.GetValue<string>(), anthropic["anthropicBaseUrl"]!.GetValue<string>(), anthropic["native"]!["kind"]!.GetValue<string>()));
        Assert.False(anthropic["callerContext"]!.GetValue<bool>());
        Assert.False(anthropic.AsObject().ContainsKey("dataPlane"));
        Assert.Null(anthropic["native"]!["adminKeyVariable"]);
        Assert.Same(key.Resource, env[anthropic["apiKeyVariable"]!.GetValue<string>()]);
        var model = config["models"]!.AsArray().Single(m => m!["id"]!.GetValue<string>() == "claude")!;
        Assert.Equal(["anthropic.messages"], model["protocols"]!.AsArray().Select(p => p!.GetValue<string>()));
        Assert.Equal("claude", config["tierDefaults"]!["code"]!.GetValue<string>());
    }

    [Fact]
    public async Task WithAnthropic_takes_a_data_plane_mode_and_another_origin()
    {
        var (ai, key) = Sample();
        ai.WithAnthropic(key, m => m.Model("claude", "claude-fake-large", "claude", ["global"], "declared", "anthropic.messages"),
            name: "claude-direct", dataPlane: AIDataPlane.Passthrough, origin: "http://localhost:7755/");
        var (_, config) = await ConfigAsync(ai);
        var upstream = Upstream(config, "claude-direct");
        Assert.Equal(("passthrough", "http://localhost:7755", "http://localhost:7755/v1"),
            (upstream["dataPlane"]!.GetValue<string>(), upstream["anthropicBaseUrl"]!.GetValue<string>(), upstream["baseUrl"]!.GetValue<string>()));
    }

    [Fact]
    public void WithAnthropic_refuses_an_OpenAI_protocol_and_adds_nothing_when_it_does()
    {
        var (ai, key) = Sample();
        var error = Assert.Throws<DistributedApplicationException>(() => ai.WithAnthropic(key, m => m
            .Model("claude", "claude-fake-large", "claude", ["global"])
            .Model("claude-chat", "claude-fake-large", "claude", ["global"], "declared", "anthropic.messages", "openai.chat")));
        Assert.Contains("openai.chat", error.Message);
        Assert.Contains("anthropic.messages only", error.Message);
        Assert.DoesNotContain(ai.Resource.Catalog.Upstreams, u => u.Id == "anthropic");
        Assert.DoesNotContain(ai.Resource.Catalog.Models, m => m.PlatformModel == "claude");
        Assert.Throws<ArgumentException>(() => ai.WithAnthropic(key, m => m.Model("c", "c", "claude", ["global"]), origin: "not a url"));
    }

    [Fact]
    public async Task WithVercelAIGateway_takes_a_data_plane_mode_and_keeps_one_shared_key()
    {
        var (ai, key) = Sample();
        ai.WithVercelAIGateway(key, m => m.Model("gw-claude", "anthropic/claude-fake-large", "claude", ["EU"], "declared", "openai.chat", "anthropic.messages"))
            .WithDataPlane("vercel", AIDataPlane.Passthrough);
        var (env, config) = await ConfigAsync(ai);
        var vercel = Upstream(config, "vercel");
        Assert.Equal(("passthrough", "https://ai-gateway.vercel.sh/v1", "https://ai-gateway.vercel.sh"),
            (vercel["dataPlane"]!.GetValue<string>(), vercel["baseUrl"]!.GetValue<string>(), vercel["anthropicBaseUrl"]!.GetValue<string>()));
        Assert.False(vercel.AsObject().ContainsKey("native"));        // architecture A: no key per credential
        Assert.False(vercel.AsObject().ContainsKey("callerContext")); // the default for a third party: not sent
        Assert.Same(key.Resource, env[vercel["apiKeyVariable"]!.GetValue<string>()]);
    }
}
