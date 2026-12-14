using System.Text.Json;
using System.Text.Json.Nodes;
using Aspire.Hosting.AI;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Eventing;
using Microsoft.Extensions.DependencyInjection;

namespace Aspire.Hosting.AI.Tests;

/// <summary><c>WithOpenAIOrganization(openai, o => …)</c> against an <c>AddOpenAIOrganization(...)</c> resource: the
/// real API, or the OpenAI emulator under <c>RunAsEmulator</c>, whose address is an endpoint known only at start and
/// whose keys are seeded. The platform's configuration names the emulator's endpoint and the seeded parameters, never
/// a value. Nothing starts and no port is bound.</summary>
public sealed class OpenAIOrganizationResourceHostingTests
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
        var dir = Path.Combine(AppContext.BaseDirectory, ".local", "openai-resource", name, Guid.NewGuid().ToString("n"));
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

    private static void Models(OpenAIOptions o) => o.Models(m => m.Add("chat-fast", "gpt-6.1-terra").Embeddings("embed", "text-embedding-3-small"));

    private static async Task<Dictionary<string, object>> EnvironmentAsync(IResourceBuilder<AIGatewayResource> ai)
    {
        var env = new Dictionary<string, object>();
        var resource = ai.Resource.Emulator!;
        var context = new EnvironmentCallbackContext(new DistributedApplicationExecutionContext(DistributedApplicationOperation.Run), resource, env);
        foreach (var callback in resource.Annotations.OfType<EnvironmentCallbackAnnotation>()) await callback.Callback(context);
        return env;
    }

    private static JsonNode OpenAI(JsonNode config) => config["upstreams"]!.AsArray().Single(u => u!["id"]!.GetValue<string>() == "openai")!;

    public static TheoryData<string> Modes => ["shared", "pool", "registration", "project"];

    private static void Mode(OpenAIOptions o, string mode) => o.UpstreamKeys = mode switch
    {
        "pool" => OpenAIUpstreamKeys.Pool(2),
        "registration" => OpenAIUpstreamKeys.PerRegistration(),
        "project" => OpenAIUpstreamKeys.ProjectPerRegistration(),
        _ => OpenAIUpstreamKeys.Shared,
    };

    [Theory]
    [MemberData(nameof(Modes))]
    public async Task An_emulator_on_a_dynamic_port_is_reached_by_its_endpoint_with_its_seeded_keys_in_every_mode(string mode)
    {
        var (builder, ai) = Platform("dynamic-" + mode);
        var openai = builder.AddOpenAIOrganization("openai").RunAsEmulator(e => e.WithDataDir(DataDir("oa-dynamic")));
        ai.WithOpenAIOrganization(openai, o => { Mode(o, mode); Models(o); });

        var upstream = ai.Resource.Catalog.Upstreams.Single(u => u.Id == "openai");
        Assert.Equal((null, null), (upstream.BaseUrl, upstream.Native!.AdminUrl));
        Assert.False(upstream.SpeaksAnthropic);
        // Against an emulator the admin key is there in every mode, shared too (for the usage report).
        Assert.Equal(("openai-key", "openai-admin-key"), (upstream.ApiKeyParameter, upstream.Native.AdminKeyParameter));
        Assert.Equal(AIGatewayOpenAIProjectsExtensions.Kind, upstream.Native.Kind);
        Assert.Equal(mode, upstream.Native.Settings!["upstreamKeys"]);

        var env = await EnvironmentAsync(ai);
        var json = Assert.IsType<ReferenceExpression>(env["AIP_EMULATOR_JSON"]);
        var endpoints = json.ValueProviders.OfType<ReferenceExpression>().SelectMany(r => r.ValueProviders).OfType<EndpointReference>().ToList();
        Assert.Contains(endpoints, e => e.Resource.Name == "openai-emulator" && e.EndpointName == OpenAIOrganizationResource.EndpointName);
        Assert.DoesNotContain("__AIP_UPSTREAM_", json.Format);
        Assert.DoesNotContain("api.openai.com", json.Format);
        Assert.DoesNotContain("sk-", json.Format);

        var seededKey = openai.Resource.ApiKey;
        var seededAdmin = openai.Resource.AdminKey;
        Assert.Contains(env.Values, v => ReferenceEquals(v, seededKey));
        Assert.Contains(env.Values, v => ReferenceEquals(v, seededAdmin));
        Assert.DoesNotContain((await seededKey.GetValueAsync(default))!, json.Format);
        Assert.DoesNotContain((await seededAdmin.GetValueAsync(default))!, json.Format);
    }

    [Fact]
    public async Task RunAsEmulator_after_the_verb_still_wins_and_the_platform_waits_for_the_emulator()
    {
        var (builder, ai) = Platform("late");
        var openai = builder.AddOpenAIOrganization("openai");
        var realKey = openai.Resource.ApiKey;
        var realAdmin = openai.Resource.AdminKey;
        ai.WithOpenAIOrganization(openai, o => { o.UpstreamKeys = OpenAIUpstreamKeys.PerRegistration(); Models(o); });
        openai.RunAsEmulator(e => e.WithDataDir(DataDir("oa-late")));
        Assert.NotSame(realKey, openai.Resource.ApiKey);

        var env = await EnvironmentAsync(ai);
        Assert.Contains(env.Values, v => ReferenceEquals(v, openai.Resource.ApiKey));
        Assert.Contains(env.Values, v => ReferenceEquals(v, openai.Resource.AdminKey));
        Assert.DoesNotContain(env.Values, v => ReferenceEquals(v, realKey) || ReferenceEquals(v, realAdmin));
        var json = Assert.IsType<ReferenceExpression>(env["AIP_EMULATOR_JSON"]);
        Assert.DoesNotContain("api.openai.com", json.Format);

        builder.Configuration["DcpPublisher:CliPath"] = "/bin/true";
        builder.Configuration["DcpPublisher:DashboardPath"] = "/bin/true";
        using var app = builder.Build();
        await builder.Eventing.PublishAsync(new BeforeStartEvent(app.Services, app.Services.GetRequiredService<DistributedApplicationModel>()));
        Assert.Contains(ai.Resource.Emulator!.Annotations.OfType<WaitAnnotation>(), w => w.Resource.Name == "openai-emulator");
        var upstream = ai.Resource.Catalog.Upstreams.Single(u => u.Id == "openai");
        Assert.Equal((null, null), (upstream.BaseUrl, upstream.Native!.AdminUrl));
        Assert.Same(openai.Resource.ApiKey, upstream.ApiKey);
        Assert.Same(openai.Resource.AdminKey, upstream.Native.AdminKey);
    }

    [Fact]
    public async Task A_pinned_port_puts_the_literal_url_in_the_catalog()
    {
        var (builder, ai) = Platform("pinned");
        var openai = builder.AddOpenAIOrganization("openai").RunAsEmulator(e => e.WithPort(7772).WithDataDir(DataDir("oa-pinned")));
        ai.WithOpenAIOrganization(openai, Models);

        var upstream = ai.Resource.Catalog.Upstreams.Single(u => u.Id == "openai");
        Assert.Equal(("http://localhost:7772/v1", "http://localhost:7772/v1"), (upstream.BaseUrl, upstream.Native!.AdminUrl));
        Assert.Equal("openai-admin-key", upstream.Native.AdminKeyParameter);
        var env = await EnvironmentAsync(ai);
        Assert.IsType<ReferenceExpression>(env["AIP_EMULATOR_JSON"]);
    }

    [Fact]
    public async Task The_real_api_gets_its_literal_url_and_shared_mode_asks_for_no_admin_key()
    {
        var (builder, ai) = Platform("real");
        builder.Configuration["Parameters:openai-key"] = "sk-proj-real-VALUE";
        builder.Configuration["Parameters:openai-admin-key"] = "sk-admin-real-VALUE";
        var openai = builder.AddOpenAIOrganization("openai");
        ai.WithOpenAIOrganization(openai, Models);

        var upstream = ai.Resource.Catalog.Upstreams.Single(u => u.Id == "openai");
        Assert.Equal("https://api.openai.com/v1", upstream.BaseUrl);
        Assert.Null(upstream.Native!.AdminKeyParameter);

        var env = await EnvironmentAsync(ai);
        var json = Assert.IsType<string>(env["AIP_EMULATOR_JSON"]);
        Assert.DoesNotContain("VALUE", json);
        var config = OpenAI(JsonNode.Parse(json)!);
        Assert.Equal("https://api.openai.com/v1", config["baseUrl"]!.GetValue<string>());
        Assert.Equal("https://api.openai.com/v1", config["native"]!["adminUrl"]!.GetValue<string>());
        Assert.Null(config["native"]!["adminKeyVariable"]);
        Assert.Contains(env.Values, v => ReferenceEquals(v, openai.Resource.ApiKey));
        Assert.DoesNotContain(env.Values, v => ReferenceEquals(v, openai.Resource.AdminKey));
    }

    [Fact]
    public async Task The_real_api_in_a_minting_mode_uses_the_resources_admin_key_unless_given_one()
    {
        var (builder, ai) = Platform("real-mint");
        var openai = builder.AddOpenAIOrganization("openai");
        ai.WithOpenAIOrganization(openai, o => { o.UpstreamKeys = OpenAIUpstreamKeys.Pool(2); Models(o); });
        Assert.Equal("openai-admin-key", ai.Resource.Catalog.Upstreams.Single(u => u.Id == "openai").Native!.AdminKeyParameter);

        var (builder2, ai2) = Platform("real-own");
        var own = builder2.AddParameter("tangkraft-admin", secret: true);
        ai2.WithOpenAIOrganization(builder2.AddOpenAIOrganization("openai"), o => { o.AdminKey = own; o.UpstreamKeys = OpenAIUpstreamKeys.ProjectPerRegistration(); Models(o); });
        Assert.Equal("tangkraft-admin", ai2.Resource.Catalog.Upstreams.Single(u => u.Id == "openai").Native!.AdminKeyParameter);
        var env = await EnvironmentAsync(ai2);
        Assert.Contains(env.Values, v => ReferenceEquals(v, own.Resource));
    }

    [Fact]
    public void Urls_come_from_the_resource()
    {
        var (builder, ai) = Platform("urls");
        var openai = builder.AddOpenAIOrganization("openai").RunAsEmulator(e => e.WithDataDir(DataDir("oa-urls")));
        Assert.Contains("leave ApiUrl and AdminUrl unset", Assert.ThrowsAny<Exception>(() =>
            ai.WithOpenAIOrganization(openai, o => { o.ApiUrl = "http://elsewhere.test/v1"; Models(o); })).Message);
    }
}
