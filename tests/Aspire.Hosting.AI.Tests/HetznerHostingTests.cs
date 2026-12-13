using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Aspire.Hosting.AI;
using Aspire.Hosting.ApplicationModel;

namespace Aspire.Hosting.AI.Tests;

/// <summary><c>WithHetzner(key, h => …)</c>: the three key modes, both surfaces and the models, in the neutral catalog
/// and in the emulator's configuration, with no key value in either.</summary>
public sealed class HetznerHostingTests
{
    private const string Key = "hit_inference-VALUE";
    private const string Api = "hetzner-api-VALUE";

    private static string FakeEmulatorProject()
    {
        var dir = Path.Combine(AppContext.BaseDirectory, ".local", "fake-emulator");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "AIPlatform.Emulator.csproj");
        if (!File.Exists(path)) File.WriteAllText(path, "<Project Sdk=\"Microsoft.NET.Sdk.Web\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>");
        return path;
    }

    private static (IResourceBuilder<AIGatewayResource> Gateway, IResourceBuilder<ParameterResource> Key, IResourceBuilder<ParameterResource> Api) Sample()
    {
        var builder = DistributedApplication.CreateBuilder(new DistributedApplicationOptions { DisableDashboard = true });
        builder.Configuration["Parameters:hetzner-key"] = Key;
        builder.Configuration["Parameters:hetzner-api-token"] = Api;
        var ai = builder.AddAIGateway("ai").RunAsEmulator(o =>
        {
            o.HostPort = 7774;
            o.SourceProject = FakeEmulatorProject();
            o.DataDir = Path.Combine(AppContext.BaseDirectory, ".local", "ai-data-hetzner");
        });
        return (ai, builder.AddParameter("hetzner-key", secret: true), builder.AddParameter("hetzner-api-token", secret: true));
    }

    private static async Task<JsonNode> ConfigAsync(IResourceBuilder<AIGatewayResource> ai)
    {
        var env = new Dictionary<string, object>();
        var resource = ai.Resource.Emulator!;
        var context = new EnvironmentCallbackContext(new DistributedApplicationExecutionContext(DistributedApplicationOperation.Run), resource, env);
        foreach (var callback in resource.Annotations.OfType<EnvironmentCallbackAnnotation>()) await callback.Callback(context);
        var json = env["AIP_EMULATOR_JSON"] switch { string s => s, IValueProvider p => (await p.GetValueAsync())!, var o => o.ToString()! };
        Assert.DoesNotContain("VALUE", json);
        return JsonNode.Parse(json)!;
    }

    private static JsonNode Upstream(JsonNode config) => config["upstreams"]!.AsArray().Single(u => u!["id"]!.GetValue<string>() == "hetzner")!;
    private static string Setting(JsonNode upstream, string key) => upstream["native"]!["settings"]![key]!.GetValue<string>();

    [Fact]
    public async Task A_pool_with_chat_and_embeddings_reaches_the_catalog_and_the_emulator()
    {
        var (ai, key, api) = Sample();
        ai.WithHetzner(key, h =>
        {
            h.ApiToken = api;
            h.UpstreamKeys = HetznerUpstreamKeys.Pool(2);
            h.Models(m => m.Add("chat-eu", "zai-org/GLM-5.3-Flash").Add("chat-de", "Aleph-Alpha/Kolibri-1").Embeddings("embed-eu", "BAAI/bge-m3"));
        });

        var upstream = ai.Resource.Catalog.Upstreams.Single(u => u.Id == "hetzner");
        Assert.Equal(("https://inference.hetzner.com/v1", "https://inference.hetzner.com"), (upstream.BaseUrl, upstream.AnthropicBaseUrl));
        Assert.Equal(("hetzner", AINativeKeyModes.Mirrored, "hetzner-api-token"), (upstream.Native!.Kind, upstream.Native.Keys, upstream.Native.AdminKeyParameter));
        Assert.Contains("x-llm-d-", upstream.UpstreamOnlyHeaders!);
        var models = ai.Resource.Catalog.Models.Where(m => m.Upstream == "hetzner").ToDictionary(m => m.PlatformModel);
        Assert.Equal(["chat-de", "chat-eu", "embed-eu"], models.Keys.Order());
        Assert.Equal(("zai-org/GLM-5.3-Flash", "glm-5.3-flash"), (models["chat-eu"].UpstreamModel, models["chat-eu"].Family));
        Assert.Equal(["openai.chat", "openai.responses", "anthropic.messages"], models["chat-de"].Protocols);
        Assert.Equal(["openai.embeddings"], models["embed-eu"].Protocols);
        Assert.All(models.Values, m => Assert.Equal(["EU"], m.Geography));
        Assert.DoesNotContain("VALUE", JsonSerializer.Serialize(ai.Resource.Catalog, new JsonSerializerOptions(JsonSerializerDefaults.Web)));

        var config = await ConfigAsync(ai);
        var hetzner = Upstream(config);
        Assert.Equal(("openai-compatible", "https://inference.hetzner.com/v1", "https://inference.hetzner.com"),
            (hetzner["kind"]!.GetValue<string>(), hetzner["baseUrl"]!.GetValue<string>(), hetzner["anthropicBaseUrl"]!.GetValue<string>()));
        Assert.Equal("hetzner", hetzner["native"]!["kind"]!.GetValue<string>());
        Assert.NotNull(hetzner["native"]!["adminKeyVariable"]);
        Assert.Equal(("pool", "2", "10.00", "60"), (Setting(hetzner, "upstreamKeys"), Setting(hetzner, "poolSize"), Setting(hetzner, "costCap"), Setting(hetzner, "graceSeconds")));
        Assert.Null(hetzner["native"]!["settings"]!["rotateMinutes"]);
        var embed = config["models"]!.AsArray().Single(m => m!["id"]!.GetValue<string>() == "embed-eu")!;
        Assert.Equal("embedding", Assert.Single(embed["kinds"]!.AsArray())!.GetValue<string>());
        Assert.Equal("BAAI/bge-m3", embed["deployment"]!.GetValue<string>());
    }

    [Fact]
    public async Task Shared_mode_needs_no_api_token_and_says_shared()
    {
        var (ai, key, _) = Sample();
        ai.WithHetzner(key, h => h.Models(m => m.Add("chat-eu", "zai-org/GLM-5.3-Flash")));
        var hetzner = Upstream(await ConfigAsync(ai));
        Assert.Equal("shared", Setting(hetzner, "upstreamKeys"));
        Assert.Null(hetzner["native"]!["adminKeyVariable"]);
        Assert.NotNull(hetzner["apiKeyVariable"]);
    }

    [Fact]
    public async Task Shared_mode_with_an_api_token_passes_it_on_so_earlier_mode_tokens_are_cleaned_up()
    {
        var (ai, key, api) = Sample();
        ai.WithHetzner(key, h => { h.ApiToken = api; h.Models(m => m.Add("chat-eu", "zai-org/GLM-5.3-Flash")); });
        var hetzner = Upstream(await ConfigAsync(ai));
        Assert.Equal("shared", Setting(hetzner, "upstreamKeys"));
        Assert.False(string.IsNullOrEmpty(hetzner["native"]!["adminKeyVariable"]?.GetValue<string>()));
    }

    [Fact]
    public async Task Per_registration_carries_its_price_cap_labels_and_instance_in_the_invariant_culture()
    {
        var culture = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = new CultureInfo("da-DK");
        try
        {
            var (ai, key, api) = Sample();
            ai.WithHetzner(key, h =>
            {
                h.ApiToken = api;
                h.UpstreamKeys = HetznerUpstreamKeys.PerRegistration(eurPerMillionTokens: 0.45m, costCap: 25m);
                h.Labels["purpose"] = "demo";
                h.Instance = "tangkraft-twin";
                h.DataPlane = AIDataPlane.Passthrough;
                h.Models(m => m.Add("chat-eu", "zai-org/GLM-5.3-Flash").Default("chat", "chat-eu"));
            });
            var config = await ConfigAsync(ai);
            var hetzner = Upstream(config);
            Assert.Equal(("registration", "0.45", "25.00", "purpose=demo", "tangkraft-twin"),
                (Setting(hetzner, "upstreamKeys"), Setting(hetzner, "eurPerMillionTokens"), Setting(hetzner, "costCap"), Setting(hetzner, "labels"), Setting(hetzner, "instance")));
            Assert.Equal("passthrough", hetzner["dataPlane"]!.GetValue<string>());
            Assert.Equal("chat-eu", config["tierDefaults"]!["chat"]!.GetValue<string>());
        }
        finally { CultureInfo.CurrentCulture = culture; }
    }

    [Fact]
    public async Task A_rotating_pool_says_how_often()
    {
        var (ai, key, api) = Sample();
        ai.WithHetzner(key, h =>
        {
            h.WithApiToken(api).PooledKeys(3, rotateMinutes: 1440, costCap: 5).Label("purpose", "demo");
            h.Models(m => m.Add("chat-eu", "zai-org/GLM-5.3-Flash", protocols: ["openai.chat"]));
        });
        var hetzner = Upstream(await ConfigAsync(ai));
        Assert.Equal(("pool", "3", "1440", "5.00"), (Setting(hetzner, "upstreamKeys"), Setting(hetzner, "poolSize"), Setting(hetzner, "rotateMinutes"), Setting(hetzner, "costCap")));
    }

    [Fact]
    public void Mistakes_fail_at_build()
    {
        var (ai, key, api) = Sample();
        Assert.Contains("needs a Hetzner API token", Assert.ThrowsAny<Exception>(() =>
            ai.WithHetzner(key, h => { h.UpstreamKeys = HetznerUpstreamKeys.Pool(2); h.Models(m => m.Add("chat-eu", "zai-org/GLM-5.3-Flash")); })).Message);
        Assert.Contains("no models", Assert.ThrowsAny<Exception>(() => ai.WithHetzner(key, (HetznerOptions _) => { })).Message);
        Assert.Contains("aip-", Assert.ThrowsAny<Exception>(() =>
            ai.WithHetzner(key, h => { h.Labels["aip-platform"] = "x"; h.Models(m => m.Add("chat-eu", "zai-org/GLM-5.3-Flash")); })).Message);
        // Hetzner's label-key syntax is checked at build time, not at the first mint.
        foreach (var bad in new[] { "cost center", "-lead", "hetzner.cloud/x", "Bad_Prefix/x", new string('k', 64) })
            Assert.Contains("Hetzner accepts", Assert.ThrowsAny<Exception>(() =>
                ai.WithHetzner(key, h => { h.Labels[bad] = "x"; h.Models(m => m.Add("chat-eu", "zai-org/GLM-5.3-Flash")); })).Message);
        foreach (var good in new[] { "team", "example.com/cost-center", "a", "Cost.Center_1" })
            Assert.True(AIGatewayHetznerExtensions.IsHetznerLabelKey(good), good);
        Assert.Throws<ArgumentOutOfRangeException>(() => HetznerUpstreamKeys.Pool(21));
        Assert.Throws<ArgumentOutOfRangeException>(() => HetznerUpstreamKeys.Pool(2, costCap: 0.5m));
        Assert.Throws<ArgumentOutOfRangeException>(() => HetznerUpstreamKeys.PerRegistration(costCap: 20000.01m));

        var plain = ai.ApplicationBuilder.AddParameter("hetzner-api-plain");
        Assert.Contains("secret", Assert.ThrowsAny<Exception>(() =>
            ai.WithHetzner(key, h => { h.ApiToken = plain; h.UpstreamKeys = HetznerUpstreamKeys.Pool(1); h.Models(m => m.Add("chat-x", "zai-org/GLM-5.3")); }, name: "hetzner-2")).Message);
    }

    [Fact]
    public void The_plain_overload_still_declares_a_chat_only_upstream()
    {
        var (ai, key, _) = Sample();
        ai.WithHetzner(key, m => m.Model("open-eu", "zai-org/GLM-5.3-Flash", "glm-5.3-flash", ["EU"]));
        var upstream = ai.Resource.Catalog.Upstreams.Single(u => u.Id == "hetzner");
        Assert.Null(upstream.Native);
        Assert.Equal("https://inference.hetzner.com/v1", upstream.BaseUrl);
    }
}
