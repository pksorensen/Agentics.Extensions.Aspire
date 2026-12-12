using System.Text.Json;
using Aspire.Hosting.AI;
using Aspire.Hosting.ApplicationModel;

namespace Aspire.Hosting.AI.Tests;

/// <summary>The With* verbs build an implementation-neutral catalog: plain data, no emulator, no key values.</summary>
public sealed class CatalogNeutralityTests
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private static AIGatewayCatalog Build()
    {
        var builder = DistributedApplication.CreateBuilder(new DistributedApplicationOptions { DisableDashboard = true });
        builder.Configuration["Parameters:openai-key"] = "sk-test-openai-VALUE";
        builder.Configuration["Parameters:hetzner-key"] = "hz-test-VALUE";
        var openaiKey = builder.AddParameter("openai-key", secret: true);
        var hetznerKey = builder.AddParameter("hetzner-key", secret: true);
        var foundry = builder.AddContainer("foundry", "example/foundry").WithHttpEndpoint(name: "http");
        // No RunAsEmulator: the catalog must not depend on an implementation.
        var ai = builder.AddAIGateway("ai")
            .WithFakeLlm(m => m.Model("chat-fake", "fake-chat", "fake", ["SE"]).Default("chat", "chat-fake"))
            .WithOpenAI(openaiKey, m => m.Model("gpt-eu", "gpt-5-mini", "gpt-5-mini", ["EU"]))
            .WithHetzner(hetznerKey, m => m.Model("open-eu", "some-open-model", "open", ["DE"]))
            .WithFoundry(foundry.GetEndpoint("http"), "tangkraft", "foundry-ACCOUNT-KEY", m => m.Model("gpt-foundry", "gpt-4o", "gpt-4o", ["SE"]));
        return ai.Resource.Catalog;
    }

    [Fact]
    public void Catalog_is_plain_data_that_round_trips_and_names_keys_without_their_values()
    {
        var catalog = Build();
        var json = JsonSerializer.Serialize(catalog, Web);

        Assert.DoesNotContain("VALUE", json);
        Assert.DoesNotContain("ACCOUNT-KEY", json);
        Assert.Contains("\"apiKeyParameter\":\"openai-key\"", json);
        Assert.Contains("\"apiKeyParameter\":\"hetzner-key\"", json);

        var back = JsonSerializer.Deserialize<AIGatewayCatalog>(json, Web)!;
        Assert.Equal(catalog.Upstreams.Select(u => u with { ApiKey = null }), back.Upstreams);
        Assert.Equal(catalog.Models.Select(m => (m.PlatformModel, m.Upstream, m.UpstreamModel)), back.Models.Select(m => (m.PlatformModel, m.Upstream, m.UpstreamModel)));
        Assert.Equal("chat-fake", back.TierDefaults["chat"]);
        Assert.Equal(["fake", "openai", "hetzner", "foundry"], back.Upstreams.Select(u => u.Id));
        Assert.Equal([AIUpstreamKinds.Fake, AIUpstreamKinds.OpenAICompatible, AIUpstreamKinds.OpenAICompatible, AIUpstreamKinds.Foundry], back.Upstreams.Select(u => u.Kind));
        Assert.Null(back.Upstreams[3].BaseUrl); // Foundry's address is only known at start
    }

    [Fact]
    public void A_second_consumer_can_project_the_catalog_into_a_model_list()
    {
        var catalog = Build();
        // The shape a LiteLLM config.yaml model_list takes: platform name → upstream model + base + key reference.
        var list = catalog.Models
            .Select(m => (Route: m, Upstream: catalog.Upstreams.Single(u => u.Id == m.Upstream)))
            .Where(x => x.Upstream.Kind == AIUpstreamKinds.OpenAICompatible)
            .Select(x => new
            {
                model_name = x.Route.PlatformModel,
                model = $"openai/{x.Route.UpstreamModel}",
                api_base = x.Upstream.BaseUrl,
                api_key = $"os.environ/{x.Upstream.ApiKeyParameter}",
            })
            .ToList();

        Assert.Equal(2, list.Count);
        Assert.Equal(("gpt-eu", "openai/gpt-5-mini", "https://api.openai.com/v1", "os.environ/openai-key"),
            (list[0].model_name, list[0].model, list[0].api_base, list[0].api_key));
        Assert.Equal("https://inference.hetzner.com/v1", list[1].api_base);
        Assert.IsType<ParameterResource>(catalog.Upstreams[1].ApiKey); // the implementation binds the parameter itself
    }
}
