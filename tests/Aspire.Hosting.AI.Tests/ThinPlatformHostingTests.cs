using System.Text.Json;
using System.Text.Json.Nodes;
using Aspire.Hosting.AI;
using Aspire.Hosting.ApplicationModel;

namespace Aspire.Hosting.AI.Tests;

/// <summary>The thin-platform verbs: data-plane mode and native keys per upstream, in the neutral catalog and in
/// the emulator's configuration.</summary>
public sealed class ThinPlatformHostingTests
{
    private const string Shared = "gw-shared-VALUE";
    private const string Admin = "gw-admin-VALUE";

    private static string FakeEmulatorProject()
    {
        var dir = Path.Combine(AppContext.BaseDirectory, ".local", "fake-emulator");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "AIPlatform.Emulator.csproj");
        if (!File.Exists(path)) File.WriteAllText(path, "<Project Sdk=\"Microsoft.NET.Sdk.Web\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>");
        return path;
    }

    private static (IDistributedApplicationBuilder Builder, IResourceBuilder<AIGatewayResource> Gateway,
        IResourceBuilder<ParameterResource> Key, IResourceBuilder<ParameterResource> AdminKey) Sample()
    {
        var builder = DistributedApplication.CreateBuilder(new DistributedApplicationOptions { DisableDashboard = true });
        builder.Configuration["Parameters:gw-key"] = Shared;
        builder.Configuration["Parameters:gw-admin"] = Admin;
        var key = builder.AddParameter("gw-key", secret: true);
        var admin = builder.AddParameter("gw-admin", secret: true);
        var ai = builder.AddAIGateway("ai")
            .RunAsEmulator(o =>
            {
                o.HostPort = 7300;
                o.SourceProject = FakeEmulatorProject();
                o.DataDir = Path.Combine(AppContext.BaseDirectory, ".local", "ai-data-thin");
            })
            .WithFakeLlm(m => m.Model("chat-fake", "fake-chat", "fake", ["SE"]).Default("chat", "chat-fake"));
        return (builder, ai, key, admin);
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
    public async Task Passthrough_and_native_keys_reach_the_catalog_and_the_emulator_without_a_key_value()
    {
        var (_, ai, key, admin) = Sample();
        ai.WithOpenAICompatible("gw", "http://localhost:7714/v1", key, m => m.Model("gw-chat", "vendor/chat", "gw", ["DE"]), o =>
        {
            o.DataPlane = AIDataPlane.Passthrough;
            o.AnthropicBaseUrl = "http://localhost:7714";
            o.UpstreamOnlyHeaders.Add("x-fakegw-");
            o.CallerContext = true;
        }).WithNativeKeys("gw", "fake-gateway", admin, settings: new Dictionary<string, string> { ["team"] = "tangkraft" });

        // The neutral catalog is the single source, and it is still plain data.
        var upstream = ai.Resource.Catalog.Upstreams.Single(u => u.Id == "gw");
        Assert.Equal((AIDataPlaneModes.Passthrough, "fake-gateway", AINativeKeyModes.Mirrored, "gw-admin"),
            (upstream.DataPlane, upstream.Native!.Kind, upstream.Native.Keys, upstream.Native.AdminKeyParameter));
        var neutral = JsonSerializer.Serialize(ai.Resource.Catalog, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.DoesNotContain("VALUE", neutral);
        Assert.Contains("\"dataPlane\":\"passthrough\"", neutral);
        Assert.Equal(AIDataPlaneModes.Full, ai.Resource.Catalog.Upstreams.Single(u => u.Id == "fake").DataPlane);

        var (env, config) = await ConfigAsync(ai);
        Assert.DoesNotContain("VALUE", config.ToJsonString());
        var gw = config["upstreams"]!.AsArray().Single(u => u!["id"]!.GetValue<string>() == "gw")!;
        Assert.Equal("passthrough", gw["dataPlane"]!.GetValue<string>());
        Assert.Equal("http://localhost:7714", gw["anthropicBaseUrl"]!.GetValue<string>());
        Assert.Equal("x-fakegw-", gw["upstreamOnlyHeaders"]![0]!.GetValue<string>());
        Assert.True(gw["callerContext"]!.GetValue<bool>());
        Assert.Equal(("fake-gateway", "mirrored", "tangkraft"),
            (gw["native"]!["kind"]!.GetValue<string>(), gw["native"]!["keys"]!.GetValue<string>(), gw["native"]!["settings"]!["team"]!.GetValue<string>()));
        // Both keys travel in variables of their own, bound to the secret parameters.
        Assert.Same(key.Resource, env[gw["apiKeyVariable"]!.GetValue<string>()]);
        Assert.Same(admin.Resource, env[gw["native"]!["adminKeyVariable"]!.GetValue<string>()]);
        // An upstream nobody touched serialises as before.
        var fake = config["upstreams"]!.AsArray().Single(u => u!["id"]!.GetValue<string>() == "fake")!.AsObject();
        Assert.False(fake.ContainsKey("dataPlane"));
        Assert.False(fake.ContainsKey("native"));
    }

    [Fact]
    public async Task The_mode_can_be_set_on_an_upstream_declared_by_another_verb()
    {
        var (_, ai, key, admin) = Sample();
        ai.WithHetzner(key, m => m.Model("open-eu", "some-open-model", "open", ["DE"]))
            .WithDataPlane("hetzner", AIDataPlane.Passthrough)
            .WithNativeKeys("hetzner", "fake-gateway", admin, adminUrl: "http://localhost:7714/", keys: AINativeKeys.Caller);
        var (_, config) = await ConfigAsync(ai);
        var hetzner = config["upstreams"]!.AsArray().Single(u => u!["id"]!.GetValue<string>() == "hetzner")!;
        Assert.Equal(("passthrough", "caller", "http://localhost:7714"),
            (hetzner["dataPlane"]!.GetValue<string>(), hetzner["native"]!["keys"]!.GetValue<string>(), hetzner["native"]!["adminUrl"]!.GetValue<string>()));

        ai.WithDataPlane("hetzner", AIDataPlane.Full);
        (_, config) = await ConfigAsync(ai);
        Assert.False(config["upstreams"]!.AsArray().Single(u => u!["id"]!.GetValue<string>() == "hetzner")!.AsObject().ContainsKey("dataPlane"));
    }

    [Fact]
    public async Task The_operators_request_field_rules_reach_the_platform_as_written()
    {
        var (_, ai, key, _) = Sample();
        ai.WithHetzner(key, m => m.Model("open-eu", "some-open-model", "open", ["DE"]))
            .WithRequestField("hetzner", "prompt_cache_retention", AIRequestFieldAction.Pin, ["in_memory"], "Tangkraft keeps no cache beyond memory")
            .WithRequestField("hetzner", "service_tier", AIRequestFieldAction.Allow, ["auto", "default", "flex"], protocols: "openai.responses")
            .WithRequestField("hetzner", "metadata", AIRequestFieldAction.Strip)
            .WithRequestField("hetzner", "tools[*]{type=web_search*}", AIRequestFieldAction.Allow, reason: "Tangkraft pays for search")
            .WithRequestField("hetzner", "input[*].content[*].prompt_cache_breakpoint.ttl", AIRequestFieldAction.Refuse);
        var (_, config) = await ConfigAsync(ai);
        var fields = config["upstreams"]!.AsArray().Single(u => u!["id"]!.GetValue<string>() == "hetzner")!["requestFields"]!;
        Assert.Equal(("pin", "in_memory", "Tangkraft keeps no cache beyond memory"),
            (fields["prompt_cache_retention"]!["action"]!.GetValue<string>(), fields["prompt_cache_retention"]!["value"]!.GetValue<string>(), fields["prompt_cache_retention"]!["reason"]!.GetValue<string>()));
        Assert.Equal(["auto", "default", "flex"], fields["service_tier"]!["values"]!.AsArray().Select(v => v!.GetValue<string>()));
        Assert.Equal(["openai.responses"], fields["service_tier"]!["protocols"]!.AsArray().Select(v => v!.GetValue<string>()));
        Assert.Equal("strip", fields["metadata"]!["action"]!.GetValue<string>());
        // Paths below the top two levels and type families are written as given; the platform parses them at start.
        Assert.Equal("allow", fields["tools[*]{type=web_search*}"]!["action"]!.GetValue<string>());
        Assert.Equal("refuse", fields["input[*].content[*].prompt_cache_breakpoint.ttl"]!["action"]!.GetValue<string>());
        // Untouched upstreams carry none.
        Assert.False(config["upstreams"]!.AsArray().Single(u => u!["id"]!.GetValue<string>() == "fake")!.AsObject().ContainsKey("requestFields"));
        Assert.Throws<ArgumentException>(() => ai.WithRequestField("hetzner", "speed", AIRequestFieldAction.Allow));
        Assert.Throws<ArgumentException>(() => ai.WithRequestField("hetzner", "speed", AIRequestFieldAction.Pin, ["a", "b"]));
        Assert.Contains("no upstream 'nope'", Assert.Throws<DistributedApplicationException>(() => ai.WithRequestField("nope", "store", AIRequestFieldAction.Refuse)).Message);
    }

    [Fact]
    public void What_cannot_work_is_refused_when_the_AppHost_is_built()
    {
        var (builder, ai, _, admin) = Sample();
        Assert.Contains("openai-compatible", Assert.Throws<DistributedApplicationException>(() => ai.WithDataPlane("fake", AIDataPlane.Passthrough)).Message);
        Assert.Contains("openai-compatible", Assert.Throws<DistributedApplicationException>(() => ai.WithNativeKeys("fake", "fake-gateway", admin)).Message);
        Assert.Contains("no upstream 'nope'", Assert.Throws<DistributedApplicationException>(() => ai.WithDataPlane("nope", AIDataPlane.Passthrough)).Message);
        var plain = builder.AddParameter("plain");
        var key = builder.AddParameter("k", secret: true);
        ai.WithScaleway(key, m => m.Model("s", "s-model", "s", ["FR"]));
        Assert.Contains("secret", Assert.Throws<DistributedApplicationException>(() => ai.WithNativeKeys("scaleway", "fake-gateway", plain)).Message);
        Assert.Throws<ArgumentException>(() => ai.WithNativeKeys("scaleway", "fake-gateway", adminUrl: "not a url"));
    }
}
