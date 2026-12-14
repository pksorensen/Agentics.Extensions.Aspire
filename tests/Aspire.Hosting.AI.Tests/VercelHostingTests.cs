using System.Text.Json;
using System.Text.Json.Nodes;
using Aspire.Hosting.AI;
using Aspire.Hosting.ApplicationModel;

namespace Aspire.Hosting.AI.Tests;

/// <summary><c>WithVercelAIGateway(key, v => …)</c>: shared and pooled keys, the platform's pins, the models, in the
/// neutral catalog and in the emulator's configuration, with no key value in either; and the older overload unchanged.</summary>
public sealed class VercelHostingTests
{
    private const string Key = "vck_shared-VALUE";
    private const string Key2 = "vck_second-VALUE";

    private static string FakeEmulatorProject()
    {
        var dir = Path.Combine(AppContext.BaseDirectory, ".local", "fake-emulator");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "AIPlatform.Emulator.csproj");
        if (!File.Exists(path)) File.WriteAllText(path, "<Project Sdk=\"Microsoft.NET.Sdk.Web\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>");
        return path;
    }

    private static (IResourceBuilder<AIGatewayResource> Gateway, IResourceBuilder<ParameterResource> Key, IResourceBuilder<ParameterResource> Key2, IDistributedApplicationBuilder Builder) Sample()
    {
        var builder = DistributedApplication.CreateBuilder(new DistributedApplicationOptions { DisableDashboard = true });
        builder.Configuration["Parameters:vercel-key"] = Key;
        builder.Configuration["Parameters:vercel-key-2"] = Key2;
        builder.Configuration["Parameters:not-secret"] = "plain";
        var ai = builder.AddAIGateway("ai").RunAsEmulator(o =>
        {
            o.HostPort = 7775;
            o.SourceProject = FakeEmulatorProject();
            o.DataDir = Path.Combine(AppContext.BaseDirectory, ".local", "ai-data-vercel");
        });
        return (ai, builder.AddParameter("vercel-key", secret: true), builder.AddParameter("vercel-key-2", secret: true), builder);
    }

    private static async Task<(JsonNode Config, Dictionary<string, object> Env)> ConfigAsync(IResourceBuilder<AIGatewayResource> ai)
    {
        var env = new Dictionary<string, object>();
        var resource = ai.Resource.Emulator!;
        var context = new EnvironmentCallbackContext(new DistributedApplicationExecutionContext(DistributedApplicationOperation.Run), resource, env);
        foreach (var callback in resource.Annotations.OfType<EnvironmentCallbackAnnotation>()) await callback.Callback(context);
        var json = env["AIP_EMULATOR_JSON"] switch { string s => s, IValueProvider p => (await p.GetValueAsync())!, var o => o.ToString()! };
        Assert.DoesNotContain("VALUE", json);
        Assert.DoesNotContain("vck_", json);
        return (JsonNode.Parse(json)!, env);
    }

    private static JsonNode Upstream(JsonNode config) => config["upstreams"]!.AsArray().Single(u => u!["id"]!.GetValue<string>() == "vercel")!;
    private static string Setting(JsonNode upstream, string key) => upstream["native"]!["settings"]![key]!.GetValue<string>();

    [Fact]
    public async Task Shared_mode_with_chat_and_embeddings_reaches_the_catalog_and_the_emulator()
    {
        var (ai, key, _, _) = Sample();
        ai.WithVercelAIGateway(key, v =>
        {
            v.Attribution = true;
            v.Models(m => m.Add("chat-fast", "openai/gpt-5-mini").Add("claude", "anthropic/claude-haiku-5.5", protocols: ["openai.chat", "anthropic.messages"])
                           .Embeddings("embed", "openai/text-embedding-3-small").Default("chat", "chat-fast"));
        });

        var upstream = ai.Resource.Catalog.Upstreams.Single(u => u.Id == "vercel");
        Assert.Equal(("https://ai-gateway.vercel.sh/v1", "https://ai-gateway.vercel.sh"), (upstream.BaseUrl, upstream.AnthropicBaseUrl));
        Assert.Equal(("vercel", AINativeKeyModes.Mirrored, null), (upstream.Native!.Kind, upstream.Native.Keys, upstream.Native.AdminKeyParameter));
        Assert.Equal(AIDataPlaneModes.Full, upstream.DataPlane);
        Assert.Null(upstream.Native.PoolKeyParameters);
        var models = ai.Resource.Catalog.Models.Where(m => m.Upstream == "vercel").ToDictionary(m => m.PlatformModel);
        Assert.Equal(["chat-fast", "claude", "embed"], models.Keys.Order());
        Assert.Equal(("openai/gpt-5-mini", "gpt-5-mini"), (models["chat-fast"].UpstreamModel, models["chat-fast"].Family));
        Assert.Equal(["openai.chat", "openai.responses", "anthropic.messages"], models["chat-fast"].Protocols);
        Assert.Equal(["openai.chat", "anthropic.messages"], models["claude"].Protocols);
        Assert.Equal(["openai.embeddings"], models["embed"].Protocols);
        Assert.All(models.Values, m => Assert.Equal(["unknown"], m.Geography));
        Assert.Equal("chat-fast", ai.Resource.Catalog.TierDefaults["chat"]);
        Assert.DoesNotContain("VALUE", JsonSerializer.Serialize(ai.Resource.Catalog, new JsonSerializerOptions(JsonSerializerDefaults.Web)));

        var (config, env) = await ConfigAsync(ai);
        var vercel = Upstream(config);
        Assert.Equal("vercel", vercel["native"]!["kind"]!.GetValue<string>());
        Assert.Null(vercel["dataPlane"]);   // full
        Assert.Equal("shared", Setting(vercel, "upstreamKeys"));
        Assert.Equal("true", Setting(vercel, "attribution"));
        Assert.Equal("true", Setting(vercel, "adoptCatalog"));
        Assert.Equal("error", Setting(vercel, "unknownModels"));
        Assert.Equal("false", Setting(vercel, "spendReport"));
        Assert.Null(vercel["native"]!["settings"]!["inferenceRegion"]);
        Assert.Null(vercel["native"]!["settings"]!["poolKeyVariables"]);
        Assert.Same(key.Resource, env[vercel["apiKeyVariable"]!.GetValue<string>()]);
        Assert.DoesNotContain(env.Keys, k => k.StartsWith("AIP_UPSTREAM_POOL_KEY_", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_pool_binds_each_further_key_to_its_own_variable_and_names_them_for_the_provider()
    {
        var (ai, key, key2, _) = Sample();
        ai.WithVercelAIGateway(key, v =>
        {
            v.UpstreamKeys = VercelUpstreamKeys.Pool(key2);
            v.Models(m => m.Add("chat-fast", "openai/gpt-5-mini"));
        });
        var native = ai.Resource.Catalog.Upstreams.Single(u => u.Id == "vercel").Native!;
        Assert.Equal(["vercel-key-2"], native.PoolKeyParameters!);
        Assert.DoesNotContain("VALUE", JsonSerializer.Serialize(ai.Resource.Catalog, new JsonSerializerOptions(JsonSerializerDefaults.Web)));

        var (config, env) = await ConfigAsync(ai);
        var vercel = Upstream(config);
        Assert.Equal("pool", Setting(vercel, "upstreamKeys"));
        Assert.Null(vercel["native"]!["settings"]!["poolKeyVariables"]);
        var variable = Assert.Single(vercel["native"]!["poolKeyVariables"]!.AsArray()).GetValue<string>();
        Assert.StartsWith("AIP_UPSTREAM_POOL_KEY_", variable);
        Assert.Same(key2.Resource, env[variable]);
        Assert.Same(key.Resource, env[vercel["apiKeyVariable"]!.GetValue<string>()]);
    }

    [Fact]
    public async Task A_pinned_region_is_the_published_geography_and_the_pins_reach_the_provider()
    {
        var (ai, key, _, _) = Sample();
        ai.WithVercelAIGateway(key, v =>
        {
            v.InferenceRegion = "EU";
            v.DisallowPromptTraining = true;
            v.ZeroDataRetention = true;
            v.SpendReport = true;
            v.AdoptCatalog = false;
            v.UnknownModels = VercelUnknownModels.Warn;
            v.Models(m => m.Embeddings("embed-eu", "mistral/mistral-embed"));
        });
        Assert.Equal(["EU"], ai.Resource.Catalog.Models.Single(m => m.Upstream == "vercel").Geography);
        var vercel = Upstream((await ConfigAsync(ai)).Config);
        Assert.Equal("eu", Setting(vercel, "inferenceRegion"));
        Assert.Equal("true", Setting(vercel, "disallowPromptTraining"));
        Assert.Equal("true", Setting(vercel, "zeroDataRetention"));
        Assert.Equal("true", Setting(vercel, "spendReport"));
        Assert.Equal("false", Setting(vercel, "adoptCatalog"));
        Assert.Equal("warn", Setting(vercel, "unknownModels"));
    }

    [Fact]
    public async Task The_polyglot_methods_say_the_same()
    {
        var (ai, key, key2, _) = Sample();
        ai.WithVercelAIGateway(key, v => v.PoolKey(key2).WithAttribution().PinRegion("us").NoPromptTraining().RequireZeroDataRetention()
            .WithoutCatalogCheck().WarnOnUnknownModels().WithSpendReport().BudgetRetry(900).KeyRejectedRetry(60).Models(m => m.Add("chat-us", "openai/gpt-5-mini")));
        var vercel = Upstream((await ConfigAsync(ai)).Config);
        // The retry settings are options, not a second WithNativeKeys (which would replace the pool's keys).
        Assert.Equal(("900", "60"), (Setting(vercel, "budgetRetrySeconds"), Setting(vercel, "keyRejectedSeconds")));
        Assert.NotNull(ai.Resource.Catalog.Upstreams.Single(u => u.Id == "vercel").Native!.PoolKeyParameters);
        Assert.Equal(("pool", "true", "us", "false", "warn"),
            (Setting(vercel, "upstreamKeys"), Setting(vercel, "attribution"), Setting(vercel, "inferenceRegion"), Setting(vercel, "adoptCatalog"), Setting(vercel, "unknownModels")));
        Assert.Equal(["US"], ai.Resource.Catalog.Models.Single(m => m.Upstream == "vercel").Geography);
        ai.WithVercelAIGateway(key, v => v.PoolKey(key2).SharedKeys().Models(m => m.Add("chat-2", "openai/gpt-5-mini")), "vercel-2");
        Assert.Null(ai.Resource.Catalog.Upstreams.Single(u => u.Id == "vercel-2").Native!.PoolKeyParameters);
    }

    [Fact]
    public void Mistakes_fail_at_build()
    {
        var (ai, key, key2, builder) = Sample();
        var plain = builder.AddParameter("not-secret");
        Assert.Contains("offers no models", Assert.Throws<DistributedApplicationException>(() => ai.WithVercelAIGateway(key, (VercelOptions _) => { })).Message);
        Assert.Contains("creator/model", Assert.Throws<DistributedApplicationException>(() =>
            ai.WithVercelAIGateway(key, v => v.Models(m => m.Add("chat", "gpt-5-mini")))).Message);
        Assert.Contains("must be a secret parameter", Assert.Throws<DistributedApplicationException>(() =>
            ai.WithVercelAIGateway(plain, v => v.Models(m => m.Add("chat", "openai/gpt-5-mini")))).Message);
        Assert.Contains("Pool key 'not-secret'", Assert.Throws<DistributedApplicationException>(() =>
            ai.WithVercelAIGateway(key, v => { v.UpstreamKeys = VercelUpstreamKeys.Pool(plain); v.Models(m => m.Add("chat", "openai/gpt-5-mini")); })).Message);
        Assert.Contains("same key parameter twice", Assert.Throws<DistributedApplicationException>(() =>
            ai.WithVercelAIGateway(key, v => { v.UpstreamKeys = VercelUpstreamKeys.Pool(key2, key); v.Models(m => m.Add("chat", "openai/gpt-5-mini")); })).Message);
        Assert.Contains("eu, us, au, jp", Assert.Throws<DistributedApplicationException>(() =>
            ai.WithVercelAIGateway(key, v => { v.InferenceRegion = "mars"; v.Models(m => m.Add("chat", "openai/gpt-5-mini")); })).Message);
        Assert.Contains("at least 1", Assert.Throws<DistributedApplicationException>(() =>
            ai.WithVercelAIGateway(key, v => v.BudgetRetry(0).Models(m => m.Add("chat", "openai/gpt-5-mini")))).Message);
        Assert.Throws<ArgumentException>(() => VercelUpstreamKeys.Pool());
        Assert.Empty(ai.Resource.Catalog.Upstreams.Where(u => u.Id == "vercel"));
    }

    [Fact]
    public void The_plain_overload_still_declares_a_chat_only_upstream_without_a_provider()
    {
        var (ai, key, _, _) = Sample();
        ai.WithVercelAIGateway(key, m => m.Model("chat-fast", "openai/gpt-5-mini", "gpt-5-mini", ["global"]));
        var upstream = ai.Resource.Catalog.Upstreams.Single(u => u.Id == "vercel");
        Assert.Null(upstream.Native);
        Assert.Equal(("https://ai-gateway.vercel.sh/v1", "https://ai-gateway.vercel.sh"), (upstream.BaseUrl, upstream.AnthropicBaseUrl));
        Assert.Equal(["openai.chat"], ai.Resource.Catalog.Models.Single(m => m.Upstream == "vercel").Protocols);
    }

    private static void Models(VercelOptions v) => v.Models(m => m.Add("chat-fast", "openai/gpt-5-mini"));

    [Fact]
    public async Task Per_registration_keys_carry_the_account_token_as_the_admin_key_and_their_budget_as_settings()
    {
        var (ai, key, _, builder) = Sample();
        builder.Configuration["Parameters:vercel-account-token"] = "account-VALUE";
        var token = builder.AddParameter("vercel-account-token", secret: true);
        ai.WithVercelAIGateway(key, v =>
        {
            v.UpstreamKeys = VercelUpstreamKeys.PerRegistration(budgetUsd: 2.5m, readySeconds: 5);
            v.AccountToken = token;
            v.Instance = "tangkraft-test";
            Models(v);
        });
        var catalog = ai.Resource.Catalog.Upstreams.Single(u => u.Id == "vercel").Native!;
        Assert.Equal(("vercel-account-token", "https://api.vercel.com"), (catalog.AdminKeyParameter, catalog.AdminUrl));

        var (config, env) = await ConfigAsync(ai);
        Assert.DoesNotContain("account-VALUE", config.ToJsonString());
        Assert.Contains(env.Values, v => ReferenceEquals(v, token.Resource));
        var upstream = Upstream(config);
        Assert.Equal("registration", Setting(upstream, "upstreamKeys"));
        Assert.Equal("2.50", Setting(upstream, "budgetUsd"));
        Assert.Equal("5", Setting(upstream, "readySeconds"));
        Assert.Equal("aipp-", Setting(upstream, "keyPrefix"));
        Assert.Equal("tangkraft-test", Setting(upstream, "instance"));
        Assert.Null(upstream["native"]!["settings"]!["usdPerMillionTokens"]);

        // With a price the budget mirrors tokensPerMonth instead.
        var (ai2, key2, _, b2) = Sample();
        ai2.WithVercelAIGateway(key2, v => { v.UpstreamKeys = VercelUpstreamKeys.PerRegistration(usdPerMillionTokens: 0.75m); v.AccountToken = b2.AddParameter("t", secret: true); Models(v); });
        var mirrored = Upstream((await ConfigAsync(ai2)).Config);
        Assert.Equal("0.75", Setting(mirrored, "usdPerMillionTokens"));
        Assert.Null(mirrored["native"]!["settings"]!["budgetUsd"]);
    }

    [Fact]
    public void Per_registration_keys_without_an_account_token_or_with_bad_values_stop_the_apphost()
    {
        var (ai, key, _, builder) = Sample();
        Assert.Contains("needs a Vercel account access token", Assert.ThrowsAny<Exception>(() =>
            ai.WithVercelAIGateway(key, v => { v.UpstreamKeys = VercelUpstreamKeys.PerRegistration(); Models(v); })).Message);
        Assert.Contains("must be a secret parameter", Assert.ThrowsAny<Exception>(() =>
            ai.WithVercelAIGateway(key, v => { v.UpstreamKeys = VercelUpstreamKeys.PerRegistration(); v.AccountToken = builder.AddParameter("not-secret"); Models(v); }, "vercel-b")).Message);
        Assert.Contains("different secrets", Assert.ThrowsAny<Exception>(() =>
            ai.WithVercelAIGateway(key, v => { v.UpstreamKeys = VercelUpstreamKeys.PerRegistration(); v.AccountToken = key; Models(v); }, "vercel-c")).Message);
        Assert.Throws<ArgumentOutOfRangeException>(() => VercelUpstreamKeys.PerRegistration(budgetUsd: 0.5m));
        Assert.Throws<ArgumentOutOfRangeException>(() => VercelUpstreamKeys.PerRegistration(readySeconds: 31));
        Assert.Throws<ArgumentOutOfRangeException>(() => VercelUpstreamKeys.PerRegistration(usdPerMillionTokens: 0));
        Assert.Throws<ArgumentException>(() => VercelUpstreamKeys.PerRegistration(keyPrefix: "AIPP_"));
    }
}
