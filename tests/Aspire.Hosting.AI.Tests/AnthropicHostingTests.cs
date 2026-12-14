using System.Text.Json;
using System.Text.Json.Nodes;
using Aspire.Hosting.AI;
using Aspire.Hosting.ApplicationModel;

namespace Aspire.Hosting.AI.Tests;

/// <summary><c>WithAnthropic(key, a => …)</c>: shared and pooled keys, the admin key, attribution and the models, in
/// the neutral catalog and in the emulator's configuration, with no key value in either.</summary>
public sealed class AnthropicHostingTests
{
    private static string FakeEmulatorProject()
    {
        var dir = Path.Combine(AppContext.BaseDirectory, ".local", "fake-emulator");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "AIPlatform.Emulator.csproj");
        if (!File.Exists(path)) File.WriteAllText(path, "<Project Sdk=\"Microsoft.NET.Sdk.Web\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>");
        return path;
    }

    private sealed record Keys(IResourceBuilder<ParameterResource> Key, IResourceBuilder<ParameterResource> Admin,
        IResourceBuilder<ParameterResource> Second, IResourceBuilder<ParameterResource> Third, IResourceBuilder<ParameterResource> Plain);

    private static (IResourceBuilder<AIGatewayResource> Gateway, Keys Keys) Sample()
    {
        var builder = DistributedApplication.CreateBuilder(new DistributedApplicationOptions { DisableDashboard = true });
        foreach (var name in new[] { "anthropic-key", "anthropic-admin-key", "anthropic-key-2", "anthropic-key-3", "plain" })
            builder.Configuration[$"Parameters:{name}"] = name + "-VALUE";
        var ai = builder.AddAIGateway("ai").RunAsEmulator(o =>
        {
            o.HostPort = 7775;
            o.SourceProject = FakeEmulatorProject();
            o.DataDir = Path.Combine(AppContext.BaseDirectory, ".local", "ai-data-anthropic");
        });
        return (ai, new Keys(builder.AddParameter("anthropic-key", secret: true), builder.AddParameter("anthropic-admin-key", secret: true),
            builder.AddParameter("anthropic-key-2", secret: true), builder.AddParameter("anthropic-key-3", secret: true), builder.AddParameter("plain")));
    }

    private static async Task<(Dictionary<string, object> Env, JsonNode Config)> ConfigAsync(IResourceBuilder<AIGatewayResource> ai)
    {
        var env = new Dictionary<string, object>();
        var resource = ai.Resource.Emulator!;
        var context = new EnvironmentCallbackContext(new DistributedApplicationExecutionContext(DistributedApplicationOperation.Run), resource, env);
        foreach (var callback in resource.Annotations.OfType<EnvironmentCallbackAnnotation>()) await callback.Callback(context);
        var json = env["AIP_EMULATOR_JSON"] switch { string s => s, IValueProvider p => (await p.GetValueAsync())!, var o => o.ToString()! };
        Assert.DoesNotContain("VALUE", json);
        return (env, JsonNode.Parse(json)!);
    }

    private static async Task<string> ValueAsync(object value) => value switch
    {
        string s => s,
        IValueProvider p => (await p.GetValueAsync())!,
        _ => value.ToString()!,
    };

    private static JsonNode Upstream(JsonNode config) => config["upstreams"]!.AsArray().Single(u => u!["id"]!.GetValue<string>() == "anthropic")!;
    private static string Setting(JsonNode upstream, string key) => upstream["native"]!["settings"]![key]!.GetValue<string>();

    [Fact]
    public async Task A_pool_with_an_admin_key_and_attribution_reaches_the_catalog_and_the_emulator_by_variable_only()
    {
        var (ai, k) = Sample();
        ai.WithAnthropic(k.Key, a =>
        {
            a.AdminKey = k.Admin;
            a.UpstreamKeys = AnthropicUpstreamKeys.Pool(k.Second, k.Third);
            a.Attribution = true;
            a.AllowedBetas.Add("context-management-2026-01-01");
            a.ExpiryWarning = TimeSpan.FromHours(48);
            a.Models(m => m.Add("chat-fast", "claude-haiku-5-5")
                           .Add("chat", "claude-sonnet-5-5", openAIChat: true)
                           .Add("chat-deep", "claude-opus-5-5")
                           .Default("chat", "chat"));
        });

        var upstream = ai.Resource.Catalog.Upstreams.Single(u => u.Id == "anthropic");
        Assert.Equal(("https://api.anthropic.com/v1", "https://api.anthropic.com", false), (upstream.BaseUrl, upstream.AnthropicBaseUrl, upstream.CallerContext));
        Assert.Equal(("anthropic", "anthropic-admin-key", "https://api.anthropic.com/v1/organizations"), (upstream.Native!.Kind, upstream.Native.AdminKeyParameter, upstream.Native.AdminUrl));
        Assert.Equal(["anthropic-key-2", "anthropic-key-3"], upstream.Native.PoolKeyParameters!);
        var models = ai.Resource.Catalog.Models.Where(m => m.Upstream == "anthropic").ToDictionary(m => m.PlatformModel);
        Assert.Equal(("claude-haiku-5-5", "claude-haiku"), (models["chat-fast"].UpstreamModel, models["chat-fast"].Family));
        Assert.Equal(["anthropic.messages"], models["chat-fast"].Protocols);
        Assert.Equal(["anthropic.messages", "openai.chat"], models["chat"].Protocols);
        Assert.All(models.Values, m => Assert.Equal(["unknown"], m.Geography));
        Assert.DoesNotContain("VALUE", JsonSerializer.Serialize(ai.Resource.Catalog, new JsonSerializerOptions(JsonSerializerDefaults.Web)));

        var (env, config) = await ConfigAsync(ai);
        var anthropic = Upstream(config);
        Assert.Equal(("pool", "on", "application", "context-management-2026-01-01", "48"),
            (Setting(anthropic, "upstreamKeys"), Setting(anthropic, "attribution"), Setting(anthropic, "accessType"), Setting(anthropic, "betas"), Setting(anthropic, "expiryWarningHours")));
        var keyVariable = anthropic["apiKeyVariable"]!.GetValue<string>();
        var adminVariable = anthropic["native"]!["adminKeyVariable"]!.GetValue<string>();
        var poolVariables = anthropic["native"]!["poolKeyVariables"]!.AsArray().Select(v => v!.GetValue<string>()).ToList();
        Assert.Equal(2, poolVariables.Count);
        Assert.Equal("anthropic-key-VALUE", await ValueAsync(env[keyVariable]));
        Assert.Equal("anthropic-admin-key-VALUE", await ValueAsync(env[adminVariable]));
        Assert.Equal(["anthropic-key-2-VALUE", "anthropic-key-3-VALUE"], await Task.WhenAll(poolVariables.Select(v => ValueAsync(env[v]))));
    }

    [Fact]
    public async Task Shared_keys_without_an_admin_key_and_with_attribution_off_or_required()
    {
        var (ai, k) = Sample();
        ai.WithAnthropic(k.Key, a => { a.Attribution = false; a.Models(m => m.Add("chat-fast", "claude-haiku-5-5")); });
        var (_, config) = await ConfigAsync(ai);
        var anthropic = Upstream(config);
        Assert.Equal(("shared", "off"), (Setting(anthropic, "upstreamKeys"), Setting(anthropic, "attribution")));
        Assert.Null(anthropic["native"]!["adminKeyVariable"]);
        Assert.Null(anthropic["native"]!["poolKeyVariables"]);

        var (ai2, k2) = Sample();
        ai2.WithAnthropic(k2.Key, a => { a.RequireAttribution = true; a.DataPlane = AIDataPlane.Passthrough; a.Models(m => m.Add("chat-fast", "claude-haiku-5-5")); });
        var strict = Upstream((await ConfigAsync(ai2)).Config);
        Assert.Equal(("required", "passthrough"), (Setting(strict, "attribution"), strict["dataPlane"]!.GetValue<string>()));
    }

    [Fact]
    public async Task The_polyglot_methods_say_the_same()
    {
        var (ai, k) = Sample();
        ai.WithAnthropic(k.Key, a => a.WithAdminKey(k.Admin).AddPoolKey(k.Second).AddPoolKey(k.Third).RequireAttributionForEveryRequest()
            .AllowBeta("one").WithInstance("aip-twin").WithReferencePrefix("aipp-test-").Models(m => m.Add("chat-fast", "claude-haiku-5-5")));
        var anthropic = Upstream((await ConfigAsync(ai)).Config);
        Assert.Equal(("pool", "required", "one", "aip-twin", "aipp-test-"),
            (Setting(anthropic, "upstreamKeys"), Setting(anthropic, "attribution"), Setting(anthropic, "betas"), Setting(anthropic, "instance"),
             Setting(anthropic, "referencePrefix")));
        Assert.Equal(2, anthropic["native"]!["poolKeyVariables"]!.AsArray().Count);
    }

    [Fact]
    public async Task The_platforms_anthropic_beta_list_is_the_emulators_default_until_set()
    {
        var (ai, k) = Sample();
        ai.WithAnthropic(k.Key, a => a.Models(m => m.Add("chat-fast", "claude-haiku-5-5")));
        Assert.Null((await ConfigAsync(ai)).Config["anthropicBetas"]);

        ai.WithAnthropicBetas("context-1m-2025-08-07", "context-1m-2025-08-07");
        Assert.Equal(["context-1m-2025-08-07"], (await ConfigAsync(ai)).Config["anthropicBetas"]!.AsArray().Select(v => v!.GetValue<string>()));
        ai.WithAnthropicBetas();
        Assert.Empty((await ConfigAsync(ai)).Config["anthropicBetas"]!.AsArray());
        Assert.Throws<ArgumentException>(() => ai.WithAnthropicBetas("a,b"));
    }

    [Fact]
    public void Wrong_declarations_fail_at_build()
    {
        void Fails(string expected, Action<AnthropicOptions> configure, bool plainKey = false)
        {
            var (ai, k) = Sample();
            var e = Assert.ThrowsAny<Exception>(() => ai.WithAnthropic(plainKey ? k.Plain : k.Key, configure));
            Assert.Contains(expected, e.Message);
        }

        Fails("offers no models", _ => { });
        Fails("ReferencePrefix 'a b'", a => { a.ReferencePrefix = "a b"; a.Models(m => m.Add("chat-fast", "claude-haiku-5-5")); });
        Fails("ReferencePrefix ''", a => { a.ReferencePrefix = ""; a.Models(m => m.Add("chat-fast", "claude-haiku-5-5")); });
        Fails("secret parameter", a => a.Models(m => m.Add("x", "claude-haiku-5-5")), plainKey: true);
        var (_, keys) = Sample();
        Fails("secret parameter", a => { a.AdminKey = keys.Plain; a.Models(m => m.Add("x", "claude-haiku-5-5")); });
        Fails("declared twice", a => a.Models(m => m.Add("x", "claude-haiku-5-5").Add("x", "claude-sonnet-5-5")));
        Fails("application or passthrough", a => { a.AttributionAccessType = "person"; a.Models(m => m.Add("x", "claude-haiku-5-5")); });
        Fails("one value", a => { a.AllowedBetas.Add("a,b"); a.Models(m => m.Add("x", "claude-haiku-5-5")); });
        Fails("RequireAttribution needs Attribution on", a => { a.RequireAttribution = true; a.Attribution = false; a.Models(m => m.Add("x", "claude-haiku-5-5")); });
        Assert.Throws<ArgumentException>(() => AnthropicUpstreamKeys.Pool());

        var (ai2, k2) = Sample();
        var same = Assert.Throws<DistributedApplicationException>(() => ai2.WithAnthropic(k2.Key, a => { a.AdminKey = k2.Key; a.Models(m => m.Add("x", "claude-haiku-5-5")); }));
        Assert.Contains("same parameter", same.Message);
        var (ai3, k3) = Sample();
        var twice = Assert.Throws<DistributedApplicationException>(() => ai3.WithAnthropic(k3.Key, a => { a.UpstreamKeys = AnthropicUpstreamKeys.Pool(k3.Key); a.Models(m => m.Add("x", "claude-haiku-5-5")); }));
        Assert.Contains("already the upstream's key", twice.Message);
        var (ai4, k4) = Sample();
        var plainPool = Assert.Throws<DistributedApplicationException>(() => ai4.WithAnthropic(k4.Key, a => { a.UpstreamKeys = AnthropicUpstreamKeys.Pool(k4.Plain); a.Models(m => m.Add("x", "claude-haiku-5-5")); }));
        Assert.Contains("secret parameter", plainPool.Message);
    }

    [Fact]
    public void A_global_model_outside_the_data_boundary_is_warned_about_and_not_inside_a_global_one()
    {
        var logger = new ListLogger();
        // Draft 3's `unknown` and a Draft 2 `global` geography alike.
        var models = new (string, IReadOnlyList<string>)[] { ("chat", ["global"]), ("chat-eu", ["EU"]), ("chat-any", ["unknown"]) };
        Assert.Equal(["chat", "chat-any"], AIGatewayHostingExtensions.WarnOutsideBoundary(logger, "ai", ["EU"], models));
        Assert.Contains(logger.Lines, l => l.Contains("chat") && l.Contains("WithDataBoundary"));
        var quiet = new ListLogger();
        Assert.Empty(AIGatewayHostingExtensions.WarnOutsideBoundary(quiet, "ai", ["global"], models));
        Assert.Empty(quiet.Lines);
    }

    private sealed class ListLogger : Microsoft.Extensions.Logging.ILogger
    {
        public List<string> Lines { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel level) => true;
        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel level, Microsoft.Extensions.Logging.EventId id, TState state, Exception? e, Func<TState, Exception?, string> format) =>
            Lines.Add(format(state, e));
    }

    [Theory]
    [InlineData("claude-haiku-5-5", "claude-haiku")]
    [InlineData("claude-sonnet-4-5-20250929", "claude-sonnet")]
    [InlineData("claude-opus-5-5", "claude-opus")]
    [InlineData("claude-fake-large", "claude-fake-large")]
    public void The_family_is_the_model_without_its_version(string model, string family) =>
        Assert.Equal(family, AnthropicModelBuilder.FamilyOf(model));

    [Fact]
    public async Task The_old_overload_still_declares_a_shared_messages_only_upstream()
    {
        var (ai, k) = Sample();
        ai.WithAnthropic(k.Key, m => m.Model("claude", "claude-sonnet-5-5", "claude", ["global"]));
        var (_, config) = await ConfigAsync(ai);
        var anthropic = Upstream(config);
        // A Draft 2 `global` geography reaches the platform as Draft 3's `unknown` (spec §12.1, D9.6-6).
        Assert.Equal(["unknown"], config["models"]!.AsArray().Single(m => m!["id"]!.GetValue<string>() == "claude")!["geography"]!.AsArray().Select(g => g!.GetValue<string>()));
        Assert.Equal("anthropic", anthropic["native"]!["kind"]!.GetValue<string>());
        Assert.Null(anthropic["native"]!["poolKeyVariables"]);
        var (ai2, k2) = Sample();
        Assert.Throws<DistributedApplicationException>(() => ai2.WithAnthropic(k2.Key, m => m.Model("claude", "claude-sonnet-5-5", "claude", ["global"], protocols: ["openai.chat"])));
    }
}
