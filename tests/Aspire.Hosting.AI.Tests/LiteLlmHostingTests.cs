using System.Text.Json;
using System.Text.Json.Nodes;
using Aspire.Hosting.AI;
using Aspire.Hosting.ApplicationModel;

namespace Aspire.Hosting.AI.Tests;

/// <summary>LiteLLM behind the platform: a proxy the AppHost runs (<c>AsLiteLlm</c>), a proxy that runs elsewhere
/// (<c>WithLiteLlm</c>), and reading the catalogue of one that already has a <c>model_list</c>.</summary>
public sealed class LiteLlmHostingTests
{
    private static string FakeEmulatorProject()
    {
        var dir = Path.Combine(AppContext.BaseDirectory, ".local", "fake-emulator");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "AIPlatform.Emulator.csproj");
        if (!File.Exists(path)) File.WriteAllText(path, "<Project Sdk=\"Microsoft.NET.Sdk.Web\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>");
        return path;
    }

    private static (IDistributedApplicationBuilder Builder, IResourceBuilder<AIGatewayResource> Gateway,
        IResourceBuilder<ParameterResource> Master, IResourceBuilder<ParameterResource> Provider) Sample()
    {
        var builder = DistributedApplication.CreateBuilder(new DistributedApplicationOptions { DisableDashboard = true });
        builder.Configuration["Parameters:litellm-master"] = "sk-master-VALUE";
        builder.Configuration["Parameters:provider-key"] = "provider-VALUE";
        var master = builder.AddParameter("litellm-master", secret: true);
        var provider = builder.AddParameter("provider-key", secret: true);
        var ai = builder.AddAIGateway("ai")
            .RunAsEmulator(o =>
            {
                o.HostPort = 7300;
                o.SourceProject = FakeEmulatorProject();
                o.DataDir = Path.Combine(AppContext.BaseDirectory, ".local", "ai-data-litellm");
            })
            .WithFakeLlm(m => m.Model("chat-fake", "fake-chat", "fake", ["SE"]).Default("chat", "chat-fake"));
        return (builder, ai, master, provider);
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

    [Fact]
    public async Task AsLiteLlm_routes_the_openai_compatible_upstreams_through_one_proxy_and_writes_its_config_from_the_catalog()
    {
        var (builder, ai, master, provider) = Sample();
        var dataDir = Path.Combine(AppContext.BaseDirectory, ".local", "litellm-" + Guid.NewGuid().ToString("n"));
        ai.WithOpenAICompatible("backend", "http://localhost:7724/v1", provider, m => m
                .Model("chat-de", "vendor/chat", "vendor", ["DE"], "declared", "openai.chat", "anthropic.messages")
                .Model("small-de", "vendor/small", "vendor", ["DE", "FR"]), o => o.AnthropicBaseUrl = "http://localhost:7724")
            .WithScaleway(provider, m => m.Model("llama-fr", "llama-3.3-70b-instruct", "llama", ["FR"]))
            .AsLiteLlm(master, o => { o.HostPort = 7722; o.DataDir = dataDir; o.DataPlane = AIDataPlane.Passthrough; });

        // The catalog: the fake stays, the two services are one upstream with native keys, models keep their platform names.
        var catalog = ai.Resource.Catalog;
        Assert.Equal(["fake", "litellm"], catalog.Upstreams.Select(u => u.Id));
        var upstream = catalog.Upstreams[1];
        Assert.Equal(("http://localhost:7722/v1", "http://localhost:7722", AIDataPlaneModes.Passthrough, "litellm", AINativeKeyModes.Mirrored, "litellm-master"),
            (upstream.BaseUrl, upstream.AnthropicBaseUrl, upstream.DataPlane, upstream.Native!.Kind, upstream.Native.Keys, upstream.Native.AdminKeyParameter));
        var routed = catalog.Models.Where(m => m.Upstream == "litellm").ToList();
        Assert.Equal(["chat-de", "small-de", "llama-fr"], routed.Select(m => m.PlatformModel));
        Assert.All(routed, m => Assert.Equal(m.PlatformModel, m.UpstreamModel));
        // The proxy would translate Messages to the provider's OpenAI API; without the operator's word that protocol goes.
        Assert.All(routed, m => Assert.DoesNotContain("anthropic.messages", m.Protocols));

        // config.yaml: one entry per model, keys by name only.
        var yaml = File.ReadAllText(Path.Combine(dataDir, "config.yaml"));
        Assert.DoesNotContain("VALUE", yaml);
        Assert.Contains("""
              - model_name: "chat-de"
                litellm_params:
                  model: "openai/vendor/chat"
                  api_base: "http://host.docker.internal:7724/v1"
                  api_key: "os.environ/AIP_LITELLM_KEY_0"
                model_info:
                  aip_geography: ["DE"]
                  aip_family: "vendor"
                  aip_upstream: "backend"
            """.Replace("\r\n", "\n"), yaml);
        Assert.Contains("api_base: \"https://api.scaleway.ai/v1\"\n      api_key: \"os.environ/AIP_LITELLM_KEY_1\"", yaml);
        Assert.Contains("aip_geography: [\"DE\", \"FR\"]", yaml);
        Assert.Contains("budget_exceeded_status_code: 429", yaml);
        Assert.Contains("master_key: \"os.environ/LITELLM_MASTER_KEY\"", yaml);

        // The emulator: one openai-compatible upstream with the litellm key API, no key value in the document.
        var (env, config) = await ConfigAsync(ai);
        Assert.DoesNotContain("VALUE", config.ToJsonString());
        var litellm = config["upstreams"]!.AsArray().Single(u => u!["id"]!.GetValue<string>() == "litellm")!;
        Assert.Equal(("openai-compatible", "passthrough", "litellm"), (litellm["kind"]!.GetValue<string>(), litellm["dataPlane"]!.GetValue<string>(), litellm["native"]!["kind"]!.GetValue<string>()));
        Assert.Same(master.Resource, env[litellm["native"]!["adminKeyVariable"]!.GetValue<string>()]);

        // The containers: pinned by digest, the proxy on the fixed port, the database without a host port.
        var proxy = builder.Resources.OfType<ContainerResource>().Single(r => r.Name == "litellm");
        var image = proxy.Annotations.OfType<ContainerImageAnnotation>().Single();
        Assert.Equal(("ghcr.io/berriai/litellm", "81d3e9bd0f7f2009b8da0fcf2c047f8b83b1dabbd040e62db613cb43ea597bed"), ($"{image.Registry}/{image.Image}".TrimStart('/'), image.SHA256));
        Assert.Equal(7722, proxy.Annotations.OfType<EndpointAnnotation>().Single().Port);
        var db = builder.Resources.OfType<ContainerResource>().Single(r => r.Name == "litellm-db");
        Assert.Empty(db.Annotations.OfType<EndpointAnnotation>());
        Assert.NotNull(db.Annotations.OfType<ContainerImageAnnotation>().Single().SHA256);
        Assert.Contains(ai.Resource.Emulator!.Annotations.OfType<WaitAnnotation>(), w => ReferenceEquals(w.Resource, proxy));
        Directory.Delete(dataDir, recursive: true);
    }

    [Fact]
    public void AsLiteLlm_keeps_messages_when_the_operator_accepts_translation_and_refuses_what_cannot_work()
    {
        var (builder, ai, master, provider) = Sample();
        Assert.Contains("no OpenAI-compatible upstream", Assert.Throws<DistributedApplicationException>(() => ai.AsLiteLlm(master, o => o.HostPort = 7722)).Message);
        ai.WithOpenAICompatible("backend", "http://localhost:7724/v1", provider, m => m
            .Model("chat-de", "vendor/chat", "vendor", ["DE"], "declared", "openai.chat", "anthropic.messages"), o => o.AnthropicBaseUrl = "http://localhost:7724");
        Assert.Contains("HostPort", Assert.Throws<DistributedApplicationException>(() => ai.AsLiteLlm(master, _ => { })).Message);
        Assert.Contains("secret", Assert.Throws<DistributedApplicationException>(() => ai.AsLiteLlm(builder.AddParameter("plain"), o => o.HostPort = 7722)).Message);
        ai.AsLiteLlm(master, o =>
        {
            o.HostPort = 7722;
            o.TranslatedMessages = true;
            o.DataDir = Path.Combine(AppContext.BaseDirectory, ".local", "litellm-" + Guid.NewGuid().ToString("n"));
        });
        Assert.Contains("anthropic.messages", ai.Resource.Catalog.Models.Single(m => m.PlatformModel == "chat-de").Protocols);
    }

    [Fact]
    public async Task WithLiteLlm_declares_a_proxy_that_runs_elsewhere_with_its_own_keys()
    {
        var (_, ai, master, _) = Sample();
        ai.WithLiteLlm("llm", "https://llm.tangkraft.test/v1/", master, m => m.Model("chat-de", "chat-de", "vendor", ["DE"]),
            o => { o.DataPlane = AIDataPlane.Passthrough; o.Keys = AINativeKeys.Caller; });
        var (_, config) = await ConfigAsync(ai);
        var llm = config["upstreams"]!.AsArray().Single(u => u!["id"]!.GetValue<string>() == "llm")!;
        Assert.Equal(("https://llm.tangkraft.test/v1", "https://llm.tangkraft.test", "passthrough", "litellm", "caller"),
            (llm["baseUrl"]!.GetValue<string>(), llm["anthropicBaseUrl"]!.GetValue<string>(), llm["dataPlane"]!.GetValue<string>(),
             llm["native"]!["kind"]!.GetValue<string>(), llm["native"]!["keys"]!.GetValue<string>()));
    }

    [Fact]
    public void A_model_list_is_read_as_a_catalogue_and_what_cannot_be_a_platform_model_is_named()
    {
        // The shape of GET /model/info as v1.113.4 answers it, cut down to what is read.
        var info = JsonNode.Parse("""
            { "data": [
              { "model_name": "chat-de", "litellm_params": { "model": "openai/vendor/chat", "api_base": "http://provider.test/v1" },
                "model_info": { "id": "a", "aip_geography": ["DE"], "aip_family": "vendor", "mode": null } },
              { "model_name": "chat-de", "litellm_params": { "model": "openai/vendor/chat" }, "model_info": { "id": "b", "aip_geography": ["FR"] } },
              { "model_name": "plain", "litellm_params": { "model": "azure/gpt-large" }, "model_info": { "id": "c", "mode": "chat" } },
              { "model_name": "claude", "litellm_params": { "model": "anthropic/claude-large" }, "model_info": { "id": "d", "aip_geography": "US" } },
              { "model_name": "embed", "litellm_params": { "model": "openai/embed" }, "model_info": { "id": "e", "mode": "embedding" } },
              { "model_name": "gpt-large", "litellm_params": { "model": "openai/gpt-large" }, "model_info": { "id": "f", "mode": "chat", "aip_geography": ["US"] } },
              { "model_name": "gpt-small", "litellm_params": { "model": "openai/gpt-small" }, "model_info": { "id": "f", "mode": "chat", "aip_geography": ["US"] } },
              { "model_name": "Team/GPT", "litellm_params": { "model": "openai/gpt" }, "model_info": { "id": "g" } }
            ] }
            """)!;

        var strict = AILiteLlmCatalog.Read(info, new AILiteLlmImportOptions());
        Assert.Equal(["chat-de", "claude"], strict.Models.Select(m => m.ModelName));
        Assert.Equal("DE,FR|vendor|openai.chat", Flat(strict.Models[0]));
        Assert.Equal("US|claude-large|openai.chat,anthropic.messages", Flat(strict.Models[1]));
        // "f" is one deployment under two names: how v1.113.4 lists a wildcard entry, even one with valid-looking names.
        Assert.Equal(["gpt-*", "plain", "embed", "Team/GPT"], strict.Skipped.Select(s => s.ModelName));
        Assert.Contains("wildcard deployment (2 names", strict.Skipped[0].Reason);
        Assert.Contains("geography", strict.Skipped[1].Reason);

        var lenient = AILiteLlmCatalog.Read(info, new AILiteLlmImportOptions { Geography = ["EU"], TranslatedMessages = true, Include = n => n != "claude" });
        Assert.Equal(["chat-de", "plain"], lenient.Models.Select(m => m.ModelName));
        Assert.Equal("EU|gpt-large|openai.chat,anthropic.messages", Flat(lenient.Models[1]));
        Assert.All(lenient.Models, m => Assert.Contains("anthropic.messages", m.Protocols));

        static string Flat(AILiteLlmModel m) => $"{string.Join(",", m.Geography)}|{m.Family}|{string.Join(",", m.Protocols)}";
    }

    [Fact]
    public void WithLiteLlmCatalog_declares_the_upstream_now_and_the_tier_defaults_it_was_given()
    {
        var (_, ai, master, _) = Sample();
        ai.WithLiteLlmCatalog("llm", "http://localhost:7722", master, o => o.Default("code", "chat-de"));
        var catalog = ai.Resource.Catalog;
        Assert.Equal("litellm", catalog.Upstreams.Single(u => u.Id == "llm").Native!.Kind);
        Assert.Equal("chat-de", catalog.TierDefaults["code"]);
        Assert.DoesNotContain(catalog.Models, m => m.Upstream == "llm");   // read from the proxy when the AppHost starts
    }
}
