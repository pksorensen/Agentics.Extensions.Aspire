using System.Text.Json.Nodes;
using Aspire.Hosting.AI;
using Aspire.Hosting.ApplicationModel;

namespace Aspire.Hosting.AI.Tests;

/// <summary>The model-source verbs beside WithFoundry: the fake, OpenAI and the OpenAI-compatible services.</summary>
public sealed class MultiUpstreamHostingTests
{
    private static string FakeEmulatorProject()
    {
        var dir = Path.Combine(AppContext.BaseDirectory, ".local", "fake-emulator");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "AIPlatform.Emulator.csproj");
        if (!File.Exists(path)) File.WriteAllText(path, "<Project Sdk=\"Microsoft.NET.Sdk.Web\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>");
        return path;
    }

    private static (IDistributedApplicationBuilder Builder, IResourceBuilder<AIGatewayResource> Ai) Platform()
    {
        var builder = DistributedApplication.CreateBuilder(new DistributedApplicationOptions { DisableDashboard = true });
        builder.Configuration["Parameters:openai-key"] = "sk-test-openai";
        builder.Configuration["Parameters:vercel-key"] = "vck-test";
        var ai = builder.AddAIGateway("ai").RunAsEmulator(o =>
        {
            o.HostPort = 7300;
            o.SourceProject = FakeEmulatorProject();
            o.DataDir = Path.Combine(AppContext.BaseDirectory, ".local", "ai-data-multi");
        });
        return (builder, ai);
    }

    private static async Task<(JsonObject Config, Dictionary<string, object> Env)> ConfigAsync(IResourceBuilder<AIGatewayResource> ai)
    {
        foreach (var e in ai.Resource.Emulator!.Annotations.OfType<EndpointAnnotation>())
            e.AllocatedEndpoint = new AllocatedEndpoint(e, "localhost", 7300);
        var env = new Dictionary<string, object>();
        var context = new EnvironmentCallbackContext(new DistributedApplicationExecutionContext(DistributedApplicationOperation.Run), ai.Resource.Emulator!, env);
        foreach (var callback in ai.Resource.Emulator!.Annotations.OfType<EnvironmentCallbackAnnotation>()) await callback.Callback(context);
        var json = (string)env[AIGatewayHostingExtensions.EnvConfig];
        return (JsonNode.Parse(json)!.AsObject(), env);
    }

    [Fact]
    public async Task Fake_and_keyed_upstreams_reach_the_config_and_the_keys_stay_out_of_it()
    {
        var (builder, ai) = Platform();
        var openaiKey = builder.AddParameter("openai-key", secret: true);
        var vercelKey = builder.AddParameter("vercel-key", secret: true);
        ai.WithFakeLlm(m => m.Model("chat-eu", "fake-chat", "fake", ["SE"]).Default("chat", "chat-eu"))
          .WithFakeLlm(m => m.Model("chat-de", "fake-chat-de", "fake", ["DE"], protocols: "openai.chat"), name: "fake-de", reply: "DE: {prompt}")
          .WithOpenAI(openaiKey, m => m.Model("gpt-eu", "gpt-5-mini", "gpt-5-mini", ["EU"]))
          .WithVercelAIGateway(vercelKey, m => m.Model("claude-any", "anthropic/claude-sonnet-4.5", "claude", ["global"], "declared", "openai.chat", "anthropic.messages"));

        var (config, env) = await ConfigAsync(ai);
        var upstreams = config["upstreams"]!.AsArray();
        Assert.Equal(["fake", "fake-de", "openai", "vercel"], upstreams.Select(u => u!["id"]!.GetValue<string>()));
        Assert.Equal(["fake", "fake", "openai-compatible", "openai-compatible"], upstreams.Select(u => u!["kind"]!.GetValue<string>()));
        Assert.Equal("DE: {prompt}", upstreams[1]!["reply"]!.GetValue<string>());
        Assert.Equal("https://api.openai.com/v1", upstreams[2]!["baseUrl"]!.GetValue<string>());
        Assert.Equal("https://ai-gateway.vercel.sh/v1", upstreams[3]!["baseUrl"]!.GetValue<string>());
        Assert.Equal("https://ai-gateway.vercel.sh", upstreams[3]!["anthropicBaseUrl"]!.GetValue<string>());

        // The keys are in their own variables, bound to the secret parameters; never in the JSON.
        var openaiVar = upstreams[2]!["apiKeyVariable"]!.GetValue<string>();
        Assert.Same(openaiKey.Resource, env[openaiVar]);
        Assert.Same(vercelKey.Resource, env[upstreams[3]!["apiKeyVariable"]!.GetValue<string>()]);
        Assert.DoesNotContain("sk-test-openai", config.ToJsonString());
        Assert.DoesNotContain("vck-test", config.ToJsonString());

        var models = config["models"]!.AsArray().ToDictionary(m => m!["id"]!.GetValue<string>(), m => m!.AsObject());
        Assert.Equal(["openai.chat", "openai.responses", "anthropic.messages"], Protocols(models["chat-eu"]));
        Assert.Equal(["openai.chat"], Protocols(models["chat-de"]));
        Assert.Equal(["openai.chat", "openai.responses"], Protocols(models["gpt-eu"]));
        Assert.Equal("fake-de", models["chat-de"]["upstream"]!.GetValue<string>());
        Assert.Equal("vercel", models["claude-any"]["upstream"]!.GetValue<string>());
        Assert.Equal("anthropic/claude-sonnet-4.5", models["claude-any"]["deployment"]!.GetValue<string>());
        Assert.Equal("chat-eu", config["tierDefaults"]!["chat"]!.GetValue<string>());
        Assert.Equal(["EU"], config["projectPolicy"]!["dataBoundary"]!.AsArray().Select(b => b!.GetValue<string>()));

        // A fake or a URL upstream is not a resource the emulator waits for.
        Assert.DoesNotContain(ai.Resource.Emulator!.Annotations.OfType<WaitAnnotation>(), w => !w.Resource.Name.StartsWith("__", StringComparison.Ordinal));
    }

    private static IEnumerable<string> Protocols(JsonObject model) => model["protocols"]!.AsArray().Select(p => p!.GetValue<string>());

    [Theory]
    [InlineData("scaleway", "https://api.scaleway.ai/v1")]
    [InlineData("hetzner", "https://inference.hetzner.com/v1")]
    [InlineData("custom", "https://llm.tangkraft.test/v1")]
    public async Task Each_named_service_is_an_openai_compatible_upstream_at_its_address(string name, string url)
    {
        var (builder, ai) = Platform();
        var key = builder.AddParameter($"{name}-key", secret: true);
        Action<AIModelCatalogBuilder> models = m => m.Model("chat-eu", "vendor-model", "vendor", ["EU"]);
        _ = name switch
        {
            "scaleway" => ai.WithScaleway(key, models),
            "hetzner" => ai.WithHetzner(key, models),
            _ => ai.WithOpenAICompatible(name, url, key, models),
        };
        var (config, _) = await ConfigAsync(ai);
        var upstream = Assert.Single(config["upstreams"]!.AsArray())!;
        Assert.Equal(name, upstream["id"]!.GetValue<string>());
        Assert.Equal(url, upstream["baseUrl"]!.GetValue<string>());
        Assert.Null(upstream["anthropicBaseUrl"]);
        Assert.Equal(["openai.chat"], Protocols(config["models"]![0]!.AsObject()));
    }

    [Fact]
    public void Configuration_mistakes_fail_at_build()
    {
        var (builder, ai) = Platform();
        var plain = builder.AddParameter("plain", "not-secret");
        var key = builder.AddParameter("key", secret: true);
        Assert.Throws<DistributedApplicationException>(() => ai.WithOpenAI(plain, m => m.Model("x", "y", "z", ["EU"])));
        // Scaleway does not speak Messages; asking for it is refused rather than translated (spec §10.3).
        Assert.Throws<DistributedApplicationException>(() => ai.WithScaleway(key, m => m.Model("x", "y", "z", ["EU"], "declared", "anthropic.messages")));
        ai.WithFakeLlm(m => m.Model("chat-eu", "fake", "fake", ["SE"]));
        Assert.Throws<DistributedApplicationException>(() => ai.WithFakeLlm(m => m.Model("other", "fake", "fake", ["SE"])));          // name "fake" twice
        Assert.Throws<DistributedApplicationException>(() => ai.WithFakeLlm(m => m.Model("chat-eu", "fake", "fake", ["SE"]), name: "b")); // model twice
        Assert.Throws<ArgumentException>(() => ai.WithOpenAICompatible("bad", "not a url", key, m => { }));
    }
}
