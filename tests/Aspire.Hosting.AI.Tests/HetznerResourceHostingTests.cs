using System.Text.Json;
using System.Text.Json.Nodes;
using Aspire.Hosting.AI;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Eventing;
using Microsoft.Extensions.DependencyInjection;

namespace Aspire.Hosting.AI.Tests;

/// <summary><c>WithHetzner(hetzner, h => …)</c> against an <c>AddHetzner(...)</c> resource: the real service, or the
/// Hetzner emulator under <c>RunAsEmulator</c>, whose address is an endpoint known only at start and whose keys are
/// seeded. The platform's configuration names the emulator's endpoints and the seeded parameters, never a value.</summary>
public sealed class HetznerResourceHostingTests
{
    private static string FakeEmulatorProject()
    {
        var dir = Path.Combine(AppContext.BaseDirectory, ".local", "fake-emulator");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "AIPlatform.Emulator.csproj");
        if (!File.Exists(path)) File.WriteAllText(path, "<Project Sdk=\"Microsoft.NET.Sdk.Web\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>");
        return path;
    }

    private static string DataDir(string name)
    {
        var dir = Path.Combine(AppContext.BaseDirectory, ".local", "hetzner-resource", name, Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static (IDistributedApplicationBuilder Builder, IResourceBuilder<AIGatewayResource> Gateway) Platform(string dataName)
    {
        var builder = DistributedApplication.CreateBuilder(new DistributedApplicationOptions { DisableDashboard = true });
        var ai = builder.AddAIGateway("ai").RunAsEmulator(o =>
        {
            o.HostPort = 7774;
            o.SourceProject = FakeEmulatorProject();
            o.DataDir = DataDir(dataName);
        });
        return (builder, ai);
    }

    private static void Models(HetznerOptions h) => h.Models(m => m.Add("chat-eu", "zai-org/GLM-5.3-Flash").Embeddings("embed-eu", "BAAI/bge-m3"));

    /// <summary>The platform's environment, unresolved: endpoint expressions stay expressions.</summary>
    private static async Task<Dictionary<string, object>> EnvironmentAsync(IResourceBuilder<AIGatewayResource> ai)
    {
        var env = new Dictionary<string, object>();
        var resource = ai.Resource.Emulator!;
        var context = new EnvironmentCallbackContext(new DistributedApplicationExecutionContext(DistributedApplicationOperation.Run), resource, env);
        foreach (var callback in resource.Annotations.OfType<EnvironmentCallbackAnnotation>()) await callback.Callback(context);
        return env;
    }

    private static JsonNode Hetzner(JsonNode config) => config["upstreams"]!.AsArray().Single(u => u!["id"]!.GetValue<string>() == "hetzner")!;

    [Fact]
    public async Task An_emulator_on_dynamic_ports_is_reached_by_its_endpoints_with_its_seeded_keys()
    {
        var (builder, ai) = Platform("dynamic");
        var hetzner = builder.AddHetzner("hetzner").RunAsEmulator(e => e.WithDataDir(DataDir("hz-dynamic")));
        ai.WithHetzner(hetzner, h => { h.UpstreamKeys = HetznerUpstreamKeys.Pool(2); Models(h); });

        // Neutral catalog: the address is not known before start, as for Foundry; Messages still declared.
        var upstream = ai.Resource.Catalog.Upstreams.Single(u => u.Id == "hetzner");
        Assert.Equal((null, null, null), (upstream.BaseUrl, upstream.AnthropicBaseUrl, upstream.Native!.AdminUrl));
        Assert.True(upstream.SpeaksAnthropic);
        Assert.Equal(("hetzner-key", "hetzner-api-token"), (upstream.ApiKeyParameter, upstream.Native.AdminKeyParameter));
        Assert.Contains(ai.Resource.Catalog.Models, m => m.PlatformModel == "chat-eu" && m.Protocols.Contains("anthropic.messages"));

        var env = await EnvironmentAsync(ai);
        // The JSON is an expression whose holes are the emulator's two endpoints.
        var json = Assert.IsType<ReferenceExpression>(env["AIP_EMULATOR_JSON"]);
        var endpoints = json.ValueProviders.OfType<ReferenceExpression>().SelectMany(r => r.ValueProviders).OfType<EndpointReference>().ToList();
        Assert.Contains(endpoints, e => e.Resource.Name == "hetzner-emulator" && e.EndpointName == HetznerResource.InferenceEndpointName);
        Assert.Contains(endpoints, e => e.Resource.Name == "hetzner-emulator" && e.EndpointName == HetznerResource.ManagementEndpointName);
        Assert.DoesNotContain("__AIP_UPSTREAM_", json.Format);
        Assert.DoesNotContain("inference.hetzner.com", json.Format);
        Assert.DoesNotContain("api.hetzner.com", json.Format);
        Assert.DoesNotContain("hit_", json.Format);

        // The keys are the seeded parameters, bound by reference; their values are not in the JSON.
        var seededKey = hetzner.Resource.InferenceKey;
        var seededApi = hetzner.Resource.ApiToken;
        Assert.Contains(env.Values, v => ReferenceEquals(v, seededKey));
        Assert.Contains(env.Values, v => ReferenceEquals(v, seededApi));
        Assert.True(seededKey.Secret && seededApi.Secret);
        Assert.DoesNotContain((await seededKey.GetValueAsync(default))!, json.Format);
    }

    [Fact]
    public async Task RunAsEmulator_after_the_verb_still_wins_and_the_platform_waits_for_the_emulator()
    {
        var (builder, ai) = Platform("late");
        var hetzner = builder.AddHetzner("hetzner");
        var realKey = hetzner.Resource.InferenceKey;
        ai.WithHetzner(hetzner, h => { h.UpstreamKeys = HetznerUpstreamKeys.PerRegistration(); Models(h); });
        hetzner.RunAsEmulator(e => e.WithDataDir(DataDir("hz-late")));
        Assert.NotSame(realKey, hetzner.Resource.InferenceKey);

        var env = await EnvironmentAsync(ai);
        Assert.Contains(env.Values, v => ReferenceEquals(v, hetzner.Resource.InferenceKey));
        Assert.DoesNotContain(env.Values, v => ReferenceEquals(v, realKey));
        var json = Assert.IsType<ReferenceExpression>(env["AIP_EMULATOR_JSON"]);
        Assert.DoesNotContain("inference.hetzner.com", json.Format);

        // DCP's own BeforeStart handler only names resources here; it needs paths, not a running orchestrator.
        builder.Configuration["DcpPublisher:CliPath"] = "/bin/true";
        builder.Configuration["DcpPublisher:DashboardPath"] = "/bin/true";
        using var app = builder.Build();
        await builder.Eventing.PublishAsync(new BeforeStartEvent(app.Services, app.Services.GetRequiredService<DistributedApplicationModel>()));
        Assert.Contains(ai.Resource.Emulator!.Annotations.OfType<WaitAnnotation>(), w => w.Resource.Name == "hetzner-emulator");
        // The neutral catalog is stamped again before start: no longer the real service or its removed parameter.
        var upstream = ai.Resource.Catalog.Upstreams.Single(u => u.Id == "hetzner");
        Assert.Equal((null, null, null), (upstream.BaseUrl, upstream.AnthropicBaseUrl, upstream.Native!.AdminUrl));
        Assert.True(upstream.AnthropicAtStart);
        Assert.Same(hetzner.Resource.InferenceKey, upstream.ApiKey);
        Assert.Same(hetzner.Resource.ApiToken, upstream.Native.AdminKey);
    }

    [Fact]
    public async Task Pinned_ports_put_literal_urls_in_the_catalog()
    {
        var (builder, ai) = Platform("pinned");
        var hetzner = builder.AddHetzner("hetzner").RunAsEmulator(e => e.WithInferencePort(7772).WithManagementPort(7773).WithDataDir(DataDir("hz-pinned")));
        ai.WithHetzner(hetzner, h => Models(h));

        var upstream = ai.Resource.Catalog.Upstreams.Single(u => u.Id == "hetzner");
        Assert.Equal(("http://localhost:7772/v1", "http://localhost:7772", "http://localhost:7773/v1"),
            (upstream.BaseUrl, upstream.AnthropicBaseUrl, upstream.Native!.AdminUrl));
        Assert.False(upstream.AnthropicAtStart);
        // Shared mode against an emulator still hands the platform the seeded API token, for the usage report.
        Assert.Equal("hetzner-api-token", upstream.Native.AdminKeyParameter);
        var env = await EnvironmentAsync(ai);
        Assert.Contains(env.Values, v => ReferenceEquals(v, hetzner.Resource.ApiToken));
        // The platform itself still reads the endpoint, which Aspire resolves per network (a containerised platform too).
        Assert.IsType<ReferenceExpression>(env["AIP_EMULATOR_JSON"]);
        Assert.DoesNotContain("\"anthropicAtStart\"", JsonSerializer.Serialize(ai.Resource.Catalog, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
    }

    [Fact]
    public async Task The_real_service_gets_its_literal_urls_and_its_parameters()
    {
        var (builder, ai) = Platform("real");
        builder.Configuration["Parameters:hetzner-key"] = "hit_real-VALUE";
        builder.Configuration["Parameters:hetzner-api-token"] = "api-real-VALUE";
        var hetzner = builder.AddHetzner("hetzner");
        ai.WithHetzner(hetzner, h => Models(h));

        var upstream = ai.Resource.Catalog.Upstreams.Single(u => u.Id == "hetzner");
        Assert.Equal(("https://inference.hetzner.com/v1", "https://inference.hetzner.com"), (upstream.BaseUrl, upstream.AnthropicBaseUrl));
        // Shared mode against the real service asks for no API token.
        Assert.Null(upstream.Native!.AdminKeyParameter);

        var env = await EnvironmentAsync(ai);
        var json = Assert.IsType<string>(env["AIP_EMULATOR_JSON"]);
        Assert.DoesNotContain("VALUE", json);
        var config = Hetzner(JsonNode.Parse(json)!);
        Assert.Equal(("https://inference.hetzner.com/v1", "https://inference.hetzner.com", "https://api.hetzner.com/v1"),
            (config["baseUrl"]!.GetValue<string>(), config["anthropicBaseUrl"]!.GetValue<string>(), config["native"]!["adminUrl"]!.GetValue<string>()));
        Assert.Null(config["native"]!["adminKeyVariable"]);
        Assert.Contains(env.Values, v => ReferenceEquals(v, hetzner.Resource.InferenceKey));
    }

    [Fact]
    public void Urls_come_from_the_resource()
    {
        var (builder, ai) = Platform("urls");
        var hetzner = builder.AddHetzner("hetzner").RunAsEmulator(e => e.WithDataDir(DataDir("hz-urls")));
        Assert.Contains("leave InferenceUrl and ApiUrl unset", Assert.ThrowsAny<Exception>(() =>
            ai.WithHetzner(hetzner, h => { h.InferenceUrl = "http://elsewhere.test"; Models(h); })).Message);
    }
}
