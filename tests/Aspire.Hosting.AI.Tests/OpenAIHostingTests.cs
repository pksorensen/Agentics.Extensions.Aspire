using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Aspire.Hosting.AI;
using Aspire.Hosting.ApplicationModel;

namespace Aspire.Hosting.AI.Tests;

/// <summary><c>WithOpenAI(apiKey, o =&gt; …)</c>: OpenAI with its upstream-key toggle, in the neutral catalog and in the
/// emulator's configuration. Configuration only: nothing binds a port.</summary>
public sealed class OpenAIHostingTests
{
    private const string Shared = "openai-shared-VALUE";
    private const string Admin = "openai-admin-VALUE";

    private static string FakeEmulatorProject()
    {
        var dir = Path.Combine(AppContext.BaseDirectory, ".local", "fake-emulator");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "AIPlatform.Emulator.csproj");
        if (!File.Exists(path)) File.WriteAllText(path, "<Project Sdk=\"Microsoft.NET.Sdk.Web\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>");
        return path;
    }

    private static (IResourceBuilder<AIGatewayResource> Gateway, IResourceBuilder<ParameterResource> Key, IResourceBuilder<ParameterResource> AdminKey, IDistributedApplicationBuilder Builder) Sample()
    {
        var builder = DistributedApplication.CreateBuilder(new DistributedApplicationOptions { DisableDashboard = true });
        builder.Configuration["Parameters:openai-key"] = Shared;
        builder.Configuration["Parameters:openai-admin-key"] = Admin;
        var ai = builder.AddAIGateway("ai").RunAsEmulator(o =>
        {
            o.HostPort = 7776;
            o.SourceProject = FakeEmulatorProject();
            o.DataDir = Path.Combine(AppContext.BaseDirectory, ".local", "ai-data-openai-keys");
        });
        return (ai, builder.AddParameter("openai-key", secret: true), builder.AddParameter("openai-admin-key", secret: true), builder);
    }

    private static async Task<(JsonNode Config, Dictionary<string, object> Env)> ConfigAsync(IResourceBuilder<AIGatewayResource> ai)
    {
        var env = new Dictionary<string, object>();
        var resource = ai.Resource.Emulator!;
        var context = new EnvironmentCallbackContext(new DistributedApplicationExecutionContext(DistributedApplicationOperation.Run), resource, env);
        foreach (var callback in resource.Annotations.OfType<EnvironmentCallbackAnnotation>()) await callback.Callback(context);
        var json = env["AIP_EMULATOR_JSON"] switch { string s => s, IValueProvider p => (await p.GetValueAsync())!, var o => o.ToString()! };
        return (JsonNode.Parse(json)!, env);
    }

    private static JsonNode Upstream(JsonNode config, string id = "openai") => config["upstreams"]!.AsArray().Single(u => u!["id"]!.GetValue<string>() == id)!;

    private static Action<OpenAIModelBuilder> Models => m => m.Add("chat-fast", "gpt-5-mini").Add("chat-big", "gpt-5.1").Embeddings("embed", "text-embedding-3-small").Default("chat", "chat-fast");

    [Fact]
    public async Task Shared_mode_is_the_default_and_needs_only_the_project_key()
    {
        var (ai, key, _, _) = Sample();
        ai.WithOpenAI(key, o => o.Models(Models));

        var (config, env) = await ConfigAsync(ai);
        Assert.DoesNotContain("VALUE", config.ToJsonString());
        var upstream = Upstream(config);
        Assert.Equal("https://api.openai.com/v1", upstream["baseUrl"]!.GetValue<string>());
        Assert.NotNull(upstream["apiKeyVariable"]);
        Assert.True(env.ContainsKey(upstream["apiKeyVariable"]!.GetValue<string>()));
        var native = upstream["native"]!;
        Assert.Equal("openai", native["kind"]!.GetValue<string>());
        Assert.Null(native["adminKeyVariable"]);
        Assert.Equal("shared", native["settings"]!["upstreamKeys"]!.GetValue<string>());
        var models = config["models"]!.AsArray();
        Assert.Equal(["openai.chat", "openai.responses"], models.Single(m => m!["id"]!.GetValue<string>() == "chat-fast")!["protocols"]!.AsArray().Select(p => p!.GetValue<string>()));
        Assert.Equal(["openai.embeddings"], models.Single(m => m!["id"]!.GetValue<string>() == "embed")!["protocols"]!.AsArray().Select(p => p!.GetValue<string>()));
        Assert.Equal("gpt-5-mini", models.Single(m => m!["id"]!.GetValue<string>() == "chat-fast")!["deployment"]!.GetValue<string>());
    }

    [Fact]
    public async Task Pool_mode_needs_no_project_key_and_writes_its_settings_invariantly()
    {
        var culture = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = new CultureInfo("da-DK");   // 12,50 would break the emulator's parsing
        try
        {
            var (ai, _, admin, _) = Sample();
            ai.WithOpenAI(null, o =>
            {
                o.AdminKey = admin;
                o.UpstreamKeys = OpenAIUpstreamKeys.Pool(3, rotateEvery: TimeSpan.FromHours(24), spendLimitUsd: 12.5m, grace: TimeSpan.FromMinutes(2));
                o.ProjectName = "aipp-tangkraft-twin";
                o.Instance = "twin";
                o.Models(Models);
            });

            var (config, env) = await ConfigAsync(ai);
            Assert.DoesNotContain("VALUE", config.ToJsonString());
            var upstream = Upstream(config);
            Assert.Null(upstream["apiKeyVariable"]);   // no operator key exists or is needed
            var native = upstream["native"]!;
            Assert.True(env.ContainsKey(native["adminKeyVariable"]!.GetValue<string>()));
            var s = native["settings"]!;
            Assert.Equal(("pool", "3", "1440", "120", "12.50"),
                (s["upstreamKeys"]!.GetValue<string>(), s["poolSize"]!.GetValue<string>(), s["rotateMinutes"]!.GetValue<string>(), s["graceSeconds"]!.GetValue<string>(), s["spendLimitUsd"]!.GetValue<string>()));
            Assert.Equal(("aipp-tangkraft-twin", "twin"), (s["projectName"]!.GetValue<string>(), s["instance"]!.GetValue<string>()));
        }
        finally { CultureInfo.CurrentCulture = culture; }
    }

    [Fact]
    public async Task Per_registration_and_project_modes_write_their_price_and_an_operator_project()
    {
        var (ai, _, admin, _) = Sample();
        ai.WithOpenAI(null, o =>
        {
            o.AdminKey = admin;
            o.UpstreamKeys = OpenAIUpstreamKeys.PerRegistration(usdPerMillionTokens: 2.25m);
            o.ProjectId = "proj_tangkraft0000001";
            o.Models(Models);
        });
        var s = Upstream((await ConfigAsync(ai)).Config)["native"]!["settings"]!;
        Assert.Equal(("registration", "2.25", "10.00", "proj_tangkraft0000001"),
            (s["upstreamKeys"]!.GetValue<string>(), s["usdPerMillionTokens"]!.GetValue<string>(), s["spendLimitUsd"]!.GetValue<string>(), s["projectId"]!.GetValue<string>()));

        // A price below a millionth of a dollar is still positive in the settings the emulator reads (it refuses 0).
        var (tiny, _, tinyAdmin, _) = Sample();
        tiny.WithOpenAI(null, (OpenAIOptions o) =>
        {
            o.AdminKey = tinyAdmin;
            o.UpstreamKeys = OpenAIUpstreamKeys.PerRegistration(usdPerMillionTokens: 0.0000001m);
            o.Models(Models);
        });
        Assert.Equal("0.0000001", Upstream((await ConfigAsync(tiny)).Config)["native"]!["settings"]!["usdPerMillionTokens"]!.GetValue<string>());

        var (other, _, otherAdmin, _) = Sample();
        other.WithOpenAI(null, o => o.WithAdminKey(otherAdmin).ProjectPerRegistration().Models(Models));
        var p = Upstream((await ConfigAsync(other)).Config)["native"]!["settings"]!;
        Assert.Equal("project", p["upstreamKeys"]!.GetValue<string>());
        Assert.Null(p["spendLimitUsd"]);
    }

    [Fact]
    public async Task The_polyglot_methods_say_the_same()
    {
        var (ai, _, admin, _) = Sample();
        ai.WithOpenAI(null, o => o.WithAdminKey(admin).PooledKeys(2, rotateMinutes: 60, spendLimitUsd: 5).WithInstance("twin").Passthrough().Models(Models));
        var upstream = Upstream((await ConfigAsync(ai)).Config);
        var s = upstream["native"]!["settings"]!;
        Assert.Equal(("pool", "2", "60", "5.00", "twin"),
            (s["upstreamKeys"]!.GetValue<string>(), s["poolSize"]!.GetValue<string>(), s["rotateMinutes"]!.GetValue<string>(), s["spendLimitUsd"]!.GetValue<string>(), s["instance"]!.GetValue<string>()));
        Assert.Equal("passthrough", upstream["dataPlane"]!.GetValue<string>());
    }

    [Fact]
    public async Task WithOpenAIProjects_is_the_project_mode_and_keeps_its_old_project_names()
    {
        var (ai, key, admin, _) = Sample();
        ai.WithOpenAI(key, m => m.Model("chat-global", "gpt-5-mini", "gpt-5-mini", ["global"])).WithOpenAIProjects(admin);
        var s = Upstream((await ConfigAsync(ai)).Config)["native"]!["settings"]!;
        Assert.Equal(("project", "aip"), (s["upstreamKeys"]!.GetValue<string>(), s["projectPrefix"]!.GetValue<string>()));
    }

    [Fact]
    public void A_misdeclared_openai_upstream_fails_at_build()
    {
        string Fails(Action<IResourceBuilder<AIGatewayResource>, IResourceBuilder<ParameterResource>, IResourceBuilder<ParameterResource>, IDistributedApplicationBuilder> declare)
        {
            var (ai, key, admin, builder) = Sample();
            return Assert.ThrowsAny<Exception>(() => declare(ai, key, admin, builder)).Message;
        }

        Assert.Contains("offers no models", Fails((ai, key, _, _) => ai.WithOpenAI(key, (OpenAIOptions o) => { })));
        Assert.Contains("needs it", Fails((ai, _, _, _) => ai.WithOpenAI(null, o => o.Models(Models))));
        Assert.Contains("needs an admin key", Fails((ai, _, _, _) => ai.WithOpenAI(null, o => { o.UpstreamKeys = OpenAIUpstreamKeys.Pool(2); o.Models(Models); })));
        Assert.Contains("needs an admin key", Fails((ai, _, _, _) => ai.WithOpenAI(null, o => { o.UpstreamKeys = OpenAIUpstreamKeys.PerRegistration(); o.Models(Models); })));
        Assert.Contains("must be a secret", Fails((ai, _, _, b) => ai.WithOpenAI(null, o => { o.AdminKey = b.AddParameter("plain", "x"); o.UpstreamKeys = OpenAIUpstreamKeys.Pool(2); o.Models(Models); })));
        Assert.Contains("must be a secret", Fails((ai, _, _, b) => ai.WithOpenAI(b.AddParameter("plain-key", "x"), o => o.Models(Models))));
        Assert.Contains("not an OpenAI project id", Fails((ai, _, admin, _) => ai.WithOpenAI(null, o => { o.AdminKey = admin; o.UpstreamKeys = OpenAIUpstreamKeys.Pool(2); o.ProjectId = "Tangkraft"; o.Models(Models); })));
        Assert.Contains("cannot also use ProjectId", Fails((ai, _, admin, _) => ai.WithOpenAI(null, o => { o.AdminKey = admin; o.UpstreamKeys = OpenAIUpstreamKeys.ProjectPerRegistration(); o.ProjectId = "proj_x1"; o.Models(Models); })));
        Assert.Contains("only applies when the platform mints", Fails((ai, key, _, _) => ai.WithOpenAI(key, o => { o.ProjectId = "proj_x1"; o.Models(Models); })));
        Assert.Contains("Messages API", Fails((ai, key, _, _) => ai.WithOpenAI(key, o => o.Models(m => m.Add("chat", "gpt-5-mini", protocols: ["openai.chat", "anthropic.messages"])))));
        Assert.Contains("at least one geography", Fails((ai, key, _, _) => ai.WithOpenAI(key, o => { o.Geography = []; o.Models(Models); })));
        Assert.Contains("added twice", Fails((ai, key, _, _) => ai.WithOpenAI(key, o => o.Models(Models)).WithOpenAI(key, o => o.Models(m => m.Add("other", "gpt-5.1")))));

        Assert.Throws<ArgumentOutOfRangeException>(() => OpenAIUpstreamKeys.Pool(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => OpenAIUpstreamKeys.Pool(2, rotateEvery: TimeSpan.FromSeconds(10)));
        Assert.Throws<ArgumentOutOfRangeException>(() => OpenAIUpstreamKeys.Pool(2, spendLimitUsd: 0.001m));
        Assert.Throws<ArgumentOutOfRangeException>(() => OpenAIUpstreamKeys.PerRegistration(usdPerMillionTokens: 0));
    }

    [Fact]
    public void The_catalog_names_the_parameters_and_never_carries_a_key()
    {
        var (ai, key, admin, _) = Sample();
        ai.WithOpenAI(key, o => { o.AdminKey = admin; o.UpstreamKeys = OpenAIUpstreamKeys.PerRegistration(); o.Models(Models); });
        var upstream = ai.Resource.Catalog.Upstreams.Single(u => u.Id == "openai");
        Assert.Equal(("openai-key", "openai-admin-key", "openai"), (upstream.ApiKeyParameter, upstream.Native!.AdminKeyParameter, upstream.Native.Kind));
        Assert.DoesNotContain("VALUE", JsonSerializer.Serialize(ai.Resource.Catalog, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
    }
}
