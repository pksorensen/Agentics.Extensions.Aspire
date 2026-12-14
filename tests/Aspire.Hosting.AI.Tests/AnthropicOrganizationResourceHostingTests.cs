using System.Text.Json.Nodes;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Eventing;
using Microsoft.Extensions.DependencyInjection;

namespace Aspire.Hosting.AI.Tests;

/// <summary><c>WithAnthropic(anthropic, a => …)</c> against an <c>AddAnthropicOrganization(...)</c> resource: the real
/// API, or the Anthropic emulator under <c>RunAsEmulator</c>, whose origin is an endpoint known only at start and whose
/// keys are seeded. The platform's configuration names the emulator's endpoint and the seeded parameters, never a value.</summary>
public sealed class AnthropicOrganizationResourceHostingTests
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
        var dir = Path.Combine(AppContext.BaseDirectory, ".local", "anthropic-resource", name, Guid.NewGuid().ToString("n"));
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

    private static void Models(AnthropicOptions a) => a.Models(m => m.Add("chat-fast", "claude-haiku-5-5"));

    private static async Task<Dictionary<string, object>> EnvironmentAsync(IResourceBuilder<AIGatewayResource> ai)
    {
        var env = new Dictionary<string, object>();
        var resource = ai.Resource.Emulator!;
        var context = new EnvironmentCallbackContext(new DistributedApplicationExecutionContext(DistributedApplicationOperation.Run), resource, env);
        foreach (var callback in resource.Annotations.OfType<EnvironmentCallbackAnnotation>()) await callback.Callback(context);
        return env;
    }

    private static JsonNode Anthropic(JsonNode config) => config["upstreams"]!.AsArray().Single(u => u!["id"]!.GetValue<string>() == "anthropic")!;

    [Fact]
    public async Task An_emulator_on_a_dynamic_port_is_reached_by_its_endpoint_with_its_seeded_keys_in_pool_mode()
    {
        var (builder, ai) = Platform("dynamic");
        var anthropic = builder.AddAnthropicOrganization("anthropic").WithPoolKey("b").RunAsEmulator(e => e.WithDataDir(DataDir("an-dynamic")));
        ai.WithAnthropic(anthropic, a => { a.UpstreamKeys = anthropic.PoolUpstreamKeys(); Models(a); });

        var upstream = ai.Resource.Catalog.Upstreams.Single(u => u.Id == "anthropic");
        Assert.Equal((null, null, null), (upstream.BaseUrl, upstream.AnthropicBaseUrl, upstream.Native!.AdminUrl));
        Assert.Equal(("anthropic-key", "anthropic-admin-key"), (upstream.ApiKeyParameter, upstream.Native.AdminKeyParameter));
        Assert.Equal(["anthropic-key-b"], upstream.Native.PoolKeyParameters!);

        var env = await EnvironmentAsync(ai);
        var json = Assert.IsType<ReferenceExpression>(env["AIP_EMULATOR_JSON"]);
        var endpoints = json.ValueProviders.OfType<ReferenceExpression>().SelectMany(r => r.ValueProviders).OfType<EndpointReference>().ToList();
        Assert.Contains(endpoints, e => e.Resource.Name == "anthropic-emulator" && e.EndpointName == AnthropicOrganizationResource.EndpointName);
        Assert.DoesNotContain("api.anthropic.com", json.Format);
        Assert.DoesNotContain("sk-ant-", json.Format);
        Assert.Contains("\"upstreamKeys\":\"pool\"", json.Format);

        var resource = anthropic.Resource;
        Assert.Contains(env.Values, v => ReferenceEquals(v, resource.ApiKey));
        Assert.Contains(env.Values, v => ReferenceEquals(v, resource.AdminKey));
        Assert.Contains(env.Values, v => ReferenceEquals(v, resource.PoolKeys["b"]));
        Assert.DoesNotContain((await resource.ApiKey.GetValueAsync(default))!, json.Format);
    }

    [Fact]
    public async Task RunAsEmulator_after_the_verb_still_wins_with_admin_and_pool_keys_and_the_platform_waits_for_the_emulator()
    {
        var (builder, ai) = Platform("late");
        var anthropic = builder.AddAnthropicOrganization("anthropic").WithPoolKey("b");
        var realKey = anthropic.Resource.ApiKey;
        var realPool = anthropic.Resource.PoolKeys["b"];
        ai.WithAnthropic(anthropic, a => { a.UpstreamKeys = anthropic.PoolUpstreamKeys(); Models(a); });
        // Real mode had no admin key; the emulator always has one.
        Assert.Null(ai.Resource.Catalog.Upstreams.Single(u => u.Id == "anthropic").Native!.AdminKey);
        anthropic.RunAsEmulator(e => e.WithDataDir(DataDir("an-late")));
        Assert.NotSame(realKey, anthropic.Resource.ApiKey);
        Assert.NotSame(realPool, anthropic.Resource.PoolKeys["b"]);
        Assert.DoesNotContain(builder.Resources, r => ReferenceEquals(r, realKey) || ReferenceEquals(r, realPool));

        // Before start the binding already hands over the seeded key and admin key.
        var early = await EnvironmentAsync(ai);
        Assert.Contains(early.Values, v => ReferenceEquals(v, anthropic.Resource.ApiKey));
        Assert.Contains(early.Values, v => ReferenceEquals(v, anthropic.Resource.AdminKey));
        Assert.DoesNotContain(early.Values, v => ReferenceEquals(v, realKey));

        builder.Configuration["DcpPublisher:CliPath"] = "/bin/true";
        builder.Configuration["DcpPublisher:DashboardPath"] = "/bin/true";
        using var app = builder.Build();
        await builder.Eventing.PublishAsync(new BeforeStartEvent(app.Services, app.Services.GetRequiredService<DistributedApplicationModel>()));
        Assert.Contains(ai.Resource.Emulator!.Annotations.OfType<WaitAnnotation>(), w => w.Resource.Name == "anthropic-emulator");
        var upstream = ai.Resource.Catalog.Upstreams.Single(u => u.Id == "anthropic");
        Assert.Equal((null, null, null), (upstream.BaseUrl, upstream.AnthropicBaseUrl, upstream.Native!.AdminUrl));
        Assert.True(upstream.AnthropicAtStart);
        Assert.Same(anthropic.Resource.ApiKey, upstream.ApiKey);
        Assert.Same(anthropic.Resource.AdminKey, upstream.Native.AdminKey);
        Assert.Same(anthropic.Resource.PoolKeys["b"], Assert.Single(upstream.Native.PoolKeys!));

        // The environment the platform starts with (evaluated after BeforeStart, as Aspire does): every key seeded.
        var env = await EnvironmentAsync(ai);
        Assert.Contains(env.Values, v => ReferenceEquals(v, anthropic.Resource.PoolKeys["b"]));
        Assert.DoesNotContain(env.Values, v => ReferenceEquals(v, realKey) || ReferenceEquals(v, realPool));
        var json = Assert.IsType<ReferenceExpression>(env["AIP_EMULATOR_JSON"]);
        Assert.DoesNotContain("api.anthropic.com", json.Format);
    }

    [Fact]
    public void A_pinned_port_puts_literal_urls_in_the_catalog()
    {
        var (builder, ai) = Platform("pinned");
        var anthropic = builder.AddAnthropicOrganization("anthropic").RunAsEmulator(e => e.WithPort(7772).WithDataDir(DataDir("an-pinned")));
        ai.WithAnthropic(anthropic, a => Models(a));
        var upstream = ai.Resource.Catalog.Upstreams.Single(u => u.Id == "anthropic");
        Assert.Equal(("http://localhost:7772/v1", "http://localhost:7772", "http://localhost:7772/v1/organizations"),
            (upstream.BaseUrl, upstream.AnthropicBaseUrl, upstream.Native!.AdminUrl));
        Assert.False(upstream.AnthropicAtStart);
        Assert.Equal("anthropic-admin-key", upstream.Native.AdminKeyParameter);
    }

    [Fact]
    public async Task The_real_api_gets_its_literal_urls_and_its_parameters_and_no_admin_key_unless_the_resource_has_one()
    {
        var (builder, ai) = Platform("real");
        builder.Configuration["Parameters:anthropic-key"] = "real-VALUE";
        var anthropic = builder.AddAnthropicOrganization("anthropic");
        ai.WithAnthropic(anthropic, a => Models(a));

        var upstream = ai.Resource.Catalog.Upstreams.Single(u => u.Id == "anthropic");
        Assert.Equal(("https://api.anthropic.com/v1", "https://api.anthropic.com"), (upstream.BaseUrl, upstream.AnthropicBaseUrl));
        Assert.Null(upstream.Native!.AdminKeyParameter);

        var env = await EnvironmentAsync(ai);
        var json = Assert.IsType<string>(env["AIP_EMULATOR_JSON"]);
        Assert.DoesNotContain("VALUE", json);
        var config = Anthropic(JsonNode.Parse(json)!);
        Assert.Equal(("https://api.anthropic.com/v1", "https://api.anthropic.com", "https://api.anthropic.com/v1/organizations"),
            (config["baseUrl"]!.GetValue<string>(), config["anthropicBaseUrl"]!.GetValue<string>(), config["native"]!["adminUrl"]!.GetValue<string>()));
        Assert.Null(config["native"]!["adminKeyVariable"]);
        Assert.Contains(env.Values, v => ReferenceEquals(v, anthropic.Resource.ApiKey));

        // With an admin key on the resource, the platform gets it for key status and the usage report.
        var (builder2, ai2) = Platform("real-admin");
        var withAdmin = builder2.AddAnthropicOrganization("anthropic").WithAdminKey();
        ai2.WithAnthropic(withAdmin, a => Models(a));
        Assert.Equal("anthropic-admin-key", ai2.Resource.Catalog.Upstreams.Single(u => u.Id == "anthropic").Native!.AdminKeyParameter);
    }

    [Fact]
    public void Urls_come_from_the_resource()
    {
        var (builder, ai) = Platform("urls");
        var anthropic = builder.AddAnthropicOrganization("anthropic").RunAsEmulator(e => e.WithDataDir(DataDir("an-urls")));
        Assert.Contains("leave Origin and AdminUrl unset", Assert.ThrowsAny<Exception>(() =>
            ai.WithAnthropic(anthropic, a => { a.Origin = "http://elsewhere.test"; Models(a); })).Message);
    }
}
