using System.Text.Json;
using System.Text.Json.Nodes;
using Aspire.Hosting.AI;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Eventing;
using Microsoft.Extensions.DependencyInjection;

namespace Aspire.Hosting.AI.Tests;

/// <summary><c>WithVercelAIGateway(vercel, v => …)</c> against an <c>AddVercelAIGateway(...)</c> resource: the real
/// gateway, or the Vercel AI Gateway emulator under <c>RunAsEmulator</c>, whose address is an endpoint known only at
/// start and whose keys are seeded. The platform's configuration names the emulator's endpoint and the seeded
/// parameters, never a value.</summary>
public sealed class VercelAIGatewayResourceHostingTests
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
        var dir = Path.Combine(AppContext.BaseDirectory, ".local", "vercel-resource", name, Guid.NewGuid().ToString("n"));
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

    private static void Models(VercelOptions v) => v.Models(m => m.Add("chat-fast", "openai/gpt-5-mini").Embeddings("embed", "mistral/mistral-embed"));

    private static async Task<Dictionary<string, object>> EnvironmentAsync(IResourceBuilder<AIGatewayResource> ai)
    {
        var env = new Dictionary<string, object>();
        var resource = ai.Resource.Emulator!;
        var context = new EnvironmentCallbackContext(new DistributedApplicationExecutionContext(DistributedApplicationOperation.Run), resource, env);
        foreach (var callback in resource.Annotations.OfType<EnvironmentCallbackAnnotation>()) await callback.Callback(context);
        return env;
    }

    private static async Task BeforeStartAsync(IDistributedApplicationBuilder builder)
    {
        // DCP's own BeforeStart handler only names resources here; it needs paths, not a running orchestrator.
        builder.Configuration["DcpPublisher:CliPath"] = "/bin/true";
        builder.Configuration["DcpPublisher:DashboardPath"] = "/bin/true";
        using var app = builder.Build();
        await builder.Eventing.PublishAsync(new BeforeStartEvent(app.Services, app.Services.GetRequiredService<DistributedApplicationModel>()));
    }

    [Fact]
    public async Task An_emulator_on_a_dynamic_port_is_reached_by_its_endpoint_with_its_seeded_key()
    {
        var (builder, ai) = Platform("dynamic");
        var vercel = builder.AddVercelAIGateway("vercel").RunAsEmulator(e => e.WithDataDir(DataDir("v-dynamic")));
        ai.WithVercelAIGateway(vercel, Models);

        var upstream = ai.Resource.Catalog.Upstreams.Single(u => u.Id == "vercel");
        Assert.Equal((null, null, null), (upstream.BaseUrl, upstream.AnthropicBaseUrl, upstream.Native!.AdminUrl));
        Assert.True(upstream.AnthropicAtStart);
        Assert.Equal(("vercel-key", "vercel"), (upstream.ApiKeyParameter, upstream.Native.Kind));
        Assert.Null(upstream.Native.AdminKeyParameter);

        var env = await EnvironmentAsync(ai);
        var json = Assert.IsType<ReferenceExpression>(env["AIP_EMULATOR_JSON"]);
        var endpoints = json.ValueProviders.OfType<ReferenceExpression>().SelectMany(r => r.ValueProviders).OfType<EndpointReference>().ToList();
        Assert.Contains(endpoints, e => e.Resource.Name == "vercel-emulator" && e.EndpointName == VercelAIGatewayResource.HttpEndpointName);
        Assert.DoesNotContain("ai-gateway.vercel.sh", json.Format);
        Assert.DoesNotContain("vck_", json.Format);
        Assert.Contains(env.Values, v => ReferenceEquals(v, vercel.Resource.ApiKey));
        Assert.DoesNotContain((await vercel.Resource.ApiKey.GetValueAsync(default))!, json.Format);
    }

    [Fact]
    public async Task A_pool_of_AddKey_keys_follows_the_seeded_keys_whichever_was_called_first_and_the_platform_waits()
    {
        var (builder, ai) = Platform("pool");
        var vercel = builder.AddVercelAIGateway("vercel");
        var realKey = vercel.Resource.ApiKey;
        var early = vercel.AddKey("pool-b");
        ai.WithVercelAIGateway(vercel, v => { v.UpstreamKeys = VercelUpstreamKeys.Pool(early); Models(v); });
        vercel.RunAsEmulator(e => e.WithDataDir(DataDir("v-pool")));
        Assert.NotSame(realKey, vercel.Resource.ApiKey);
        Assert.NotSame(early.Resource, vercel.Resource.Keys["pool-b"]);

        await BeforeStartAsync(builder);
        Assert.Contains(ai.Resource.Emulator!.Annotations.OfType<WaitAnnotation>(), w => w.Resource.Name == "vercel-emulator");
        var upstream = ai.Resource.Catalog.Upstreams.Single(u => u.Id == "vercel");
        Assert.Same(vercel.Resource.ApiKey, upstream.ApiKey);
        Assert.Same(vercel.Resource.Keys["pool-b"], Assert.Single(upstream.Native!.PoolKeys!));
        Assert.Equal(["vercel-key-pool-b"], upstream.Native.PoolKeyParameters!);

        var env = await EnvironmentAsync(ai);
        Assert.Contains(env.Values, v => ReferenceEquals(v, vercel.Resource.ApiKey));
        Assert.Contains(env.Values, v => ReferenceEquals(v, vercel.Resource.Keys["pool-b"]));
        Assert.DoesNotContain(env.Values, v => ReferenceEquals(v, realKey) || ReferenceEquals(v, early.Resource));
        var json = Assert.IsType<ReferenceExpression>(env["AIP_EMULATOR_JSON"]);
        Assert.Contains("\"upstreamKeys\":\"pool\"", json.Format);
    }

    [Fact]
    public void A_pinned_port_puts_literal_urls_in_the_catalog()
    {
        var (builder, ai) = Platform("pinned");
        var vercel = builder.AddVercelAIGateway("vercel").RunAsEmulator(e => e.WithPort(7772).WithDataDir(DataDir("v-pinned")));
        ai.WithVercelAIGateway(vercel, Models);
        var upstream = ai.Resource.Catalog.Upstreams.Single(u => u.Id == "vercel");
        Assert.Equal(("http://localhost:7772/v1", "http://localhost:7772"), (upstream.BaseUrl, upstream.AnthropicBaseUrl));
        Assert.False(upstream.AnthropicAtStart);
    }

    [Fact]
    public async Task The_real_gateway_gets_its_literal_urls_and_its_parameter()
    {
        var (builder, ai) = Platform("real");
        builder.Configuration["Parameters:vercel-key"] = "vck_real-VALUE";
        var vercel = builder.AddVercelAIGateway("vercel");
        ai.WithVercelAIGateway(vercel, Models);

        var upstream = ai.Resource.Catalog.Upstreams.Single(u => u.Id == "vercel");
        Assert.Equal(("https://ai-gateway.vercel.sh/v1", "https://ai-gateway.vercel.sh"), (upstream.BaseUrl, upstream.AnthropicBaseUrl));
        var env = await EnvironmentAsync(ai);
        var json = Assert.IsType<string>(env["AIP_EMULATOR_JSON"]);
        Assert.DoesNotContain("VALUE", json);
        var config = JsonNode.Parse(json)!["upstreams"]!.AsArray().Single(u => u!["id"]!.GetValue<string>() == "vercel")!;
        Assert.Equal(("https://ai-gateway.vercel.sh/v1", "https://ai-gateway.vercel.sh"), (config["baseUrl"]!.GetValue<string>(), config["anthropicBaseUrl"]!.GetValue<string>()));
        Assert.Equal("vercel", config["native"]!["kind"]!.GetValue<string>());
        Assert.Contains(env.Values, v => ReferenceEquals(v, vercel.Resource.ApiKey));
        Assert.DoesNotContain("\"anthropicAtStart\"", JsonSerializer.Serialize(ai.Resource.Catalog, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
    }

    [Fact]
    public void The_url_comes_from_the_resource()
    {
        var (builder, ai) = Platform("urls");
        var vercel = builder.AddVercelAIGateway("vercel").RunAsEmulator(e => e.WithDataDir(DataDir("v-urls")));
        Assert.Contains("leave BaseUrl unset", Assert.ThrowsAny<Exception>(() =>
            ai.WithVercelAIGateway(vercel, v => { v.BaseUrl = "http://elsewhere.test"; Models(v); })).Message);
    }

    [Fact]
    public async Task Per_registration_against_the_emulator_uses_its_account_token_and_its_endpoint_as_the_account_api()
    {
        var (builder, ai) = Platform("perreg");
        var vercel = builder.AddVercelAIGateway("vercel").RunAsEmulator(e => e.WithDataDir(DataDir("v-perreg")).WithKeyRevocationDelay(70_000));
        ai.WithVercelAIGateway(vercel, v => { v.UpstreamKeys = VercelUpstreamKeys.PerRegistration(budgetUsd: 1); Models(v); });

        var token = Assert.IsType<ParameterResource>(vercel.Resource.AccountToken);
        Assert.Equal("vercel-account-token", token.Name);
        Assert.StartsWith("emu_acct_", await token.GetValueAsync(default));
        var upstream = ai.Resource.Catalog.Upstreams.Single(u => u.Id == "vercel");
        Assert.Equal("vercel-account-token", upstream.Native!.AdminKeyParameter);
        Assert.Null(upstream.Native.AdminUrl);   // a dynamic port: bound at start

        var env = await EnvironmentAsync(ai);
        var json = Assert.IsType<ReferenceExpression>(env["AIP_EMULATOR_JSON"]);
        Assert.Contains(env.Values, v => ReferenceEquals(v, token));
        Assert.DoesNotContain("emu_acct_", json.Format);
        Assert.Contains("\"upstreamKeys\":\"registration\"", json.Format);

        // The emulator is seeded with the same token, and with the delays asked for.
        var emulatorEnv = new Dictionary<string, object>();
        var runner = (IResourceWithEnvironment)vercel.Resource.Emulator!.Runner.Resource;
        var context = new EnvironmentCallbackContext(new DistributedApplicationExecutionContext(DistributedApplicationOperation.Run), runner, emulatorEnv);
        foreach (var callback in runner.Annotations.OfType<EnvironmentCallbackAnnotation>()) await callback.Callback(context);
        var seed = JsonNode.Parse(emulatorEnv.Values.OfType<string>().Single(v => v.Contains("\"keys\"", StringComparison.OrdinalIgnoreCase)))!;
        Assert.Equal(await token.GetValueAsync(default), seed["AccountToken"]?.GetValue<string>() ?? seed["accountToken"]!.GetValue<string>());
        Assert.Equal(70_000, (seed["Behaviour"] ?? seed["behaviour"])!["KeyRevocationDelayMs"]?.GetValue<int>() ?? (seed["Behaviour"] ?? seed["behaviour"])!["keyRevocationDelayMs"]!.GetValue<int>());
    }

    [Fact]
    public void Per_registration_against_the_real_gateway_asks_for_an_account_token_parameter_whichever_order()
    {
        var (builder, ai) = Platform("perreg-real");
        var vercel = builder.AddVercelAIGateway("vercel");
        ai.WithVercelAIGateway(vercel, v => { v.UpstreamKeys = VercelUpstreamKeys.PerRegistration(); Models(v); });
        var upstream = ai.Resource.Catalog.Upstreams.Single(u => u.Id == "vercel");
        Assert.Equal(("vercel-account-token", "https://api.vercel.com"), (upstream.Native!.AdminKeyParameter, upstream.Native.AdminUrl));
        Assert.Contains(builder.Resources, r => r is ParameterResource { Name: "vercel-account-token", Secret: true });

        // Declared first, emulated after: the token becomes the emulator's.
        var (b2, ai2) = Platform("perreg-order");
        var v2 = b2.AddVercelAIGateway("vercel").WithAccountToken();
        var real = v2.Resource.AccountToken;
        v2.RunAsEmulator(e => e.WithDataDir(DataDir("v-perreg-order")));
        Assert.NotSame(real, v2.Resource.AccountToken);
        Assert.Single(b2.Resources.OfType<ParameterResource>(), p => p.Name == "vercel-account-token");
    }
}
