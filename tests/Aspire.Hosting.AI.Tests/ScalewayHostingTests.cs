using System.Text.Json;
using System.Text.Json.Nodes;
using Aspire.Hosting.AI;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Eventing;
using Microsoft.Extensions.DependencyInjection;

namespace Aspire.Hosting.AI.Tests;

/// <summary><c>WithScaleway(key, s => …)</c> and <c>WithScaleway(scaleway, s => …)</c>: shared and pooled keys, the
/// Project in the URL, FR geography, the models, in the neutral catalog and in the emulator's configuration with no key
/// value in either; the emulator's endpoint and seeded keys under <c>RunAsEmulator</c>; the older overload unchanged.</summary>
public sealed class ScalewayHostingTests
{
    // Made up; Scaleway secret keys are UUIDs.
    private const string Key = "00000000-0000-4000-8000-00000000a001";
    private const string Key2 = "00000000-0000-4000-8000-00000000a002";
    private const string Project = "11111111-2222-4333-8444-555555555555";
    private const string Admin = "00000000-0000-4000-8000-00000000ad01";
    private const string Organization = "99999999-8888-4777-8666-555555555555";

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
        var dir = Path.Combine(AppContext.BaseDirectory, ".local", "scaleway-resource", name, Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static (IDistributedApplicationBuilder Builder, IResourceBuilder<AIGatewayResource> Gateway) Platform(string dataName)
    {
        var builder = DistributedApplication.CreateBuilder(new DistributedApplicationOptions { DisableDashboard = true });
        builder.Configuration["Parameters:scw-key"] = Key;
        builder.Configuration["Parameters:scw-key-2"] = Key2;
        builder.Configuration["Parameters:not-secret"] = "plain";
        builder.Configuration["Parameters:scw-admin"] = Admin;
        var ai = builder.AddAIGateway("ai").RunAsEmulator(o =>
        {
            o.HostPort = 7774;
            o.SourceProject = FakeEmulatorProject();
            o.DataDir = DataDir(dataName);
        });
        return (builder, ai);
    }

    private static void Models(ScalewayOptions s) => s.Models(m => m
        .Add("chat-eu", "mistral-small-3.2-24b-instruct-2506", protocols: ["openai.chat", "openai.responses"])
        .Add("chat-code", "qwen3-coder-30b-a3b-instruct")
        .Embeddings("embed-eu", "bge-multilingual-gemma2")
        .Default("chat", "chat-eu"));

    private static async Task<(string Json, Dictionary<string, object> Env)> EnvironmentAsync(IResourceBuilder<AIGatewayResource> ai)
    {
        var env = new Dictionary<string, object>();
        var resource = ai.Resource.Emulator!;
        var context = new EnvironmentCallbackContext(new DistributedApplicationExecutionContext(DistributedApplicationOperation.Run), resource, env);
        foreach (var callback in resource.Annotations.OfType<EnvironmentCallbackAnnotation>()) await callback.Callback(context);
        var json = env["AIP_EMULATOR_JSON"] switch { string s => s, ReferenceExpression r => r.Format, var o => o.ToString()! };
        Assert.DoesNotContain(Key, json);
        Assert.DoesNotContain(Key2, json);
        return (json, env);
    }

    private static async Task BeforeStartAsync(IDistributedApplicationBuilder builder)
    {
        builder.Configuration["DcpPublisher:CliPath"] = "/bin/true";
        builder.Configuration["DcpPublisher:DashboardPath"] = "/bin/true";
        using var app = builder.Build();
        await builder.Eventing.PublishAsync(new BeforeStartEvent(app.Services, app.Services.GetRequiredService<DistributedApplicationModel>()));
    }

    // ---- with a key ----

    [Fact]
    public async Task Shared_mode_publishes_FR_chat_responses_and_embeddings_with_no_anthropic_surface()
    {
        var (builder, ai) = Platform("shared");
        var key = builder.AddParameter("scw-key", secret: true);
        ai.WithScaleway(key, Models);

        var upstream = ai.Resource.Catalog.Upstreams.Single(u => u.Id == "scaleway");
        Assert.Equal(("https://api.scaleway.ai/v1", null), (upstream.BaseUrl, upstream.AnthropicBaseUrl));
        Assert.Equal(("scaleway", AINativeKeyModes.Mirrored, null), (upstream.Native!.Kind, upstream.Native.Keys, upstream.Native.AdminKeyParameter));
        Assert.Equal(AIDataPlaneModes.Full, upstream.DataPlane);
        Assert.Null(upstream.Native.PoolKeyParameters);
        Assert.Equal("shared", upstream.Native.Settings["upstreamKeys"]);
        var models = ai.Resource.Catalog.Models.Where(m => m.Upstream == "scaleway").ToDictionary(m => m.PlatformModel);
        Assert.Equal(["chat-code", "chat-eu", "embed-eu"], models.Keys.Order());
        Assert.Equal(["openai.chat", "openai.responses"], models["chat-eu"].Protocols);
        Assert.Equal(["openai.chat"], models["chat-code"].Protocols);
        Assert.Equal(["openai.embeddings"], models["embed-eu"].Protocols);
        Assert.Equal(("bge-multilingual-gemma2", "bge-multilingual-gemma2"), (models["embed-eu"].UpstreamModel, models["embed-eu"].Family));
        Assert.All(models.Values, m => Assert.Equal(["FR"], m.Geography));
        Assert.Equal("chat-eu", ai.Resource.Catalog.TierDefaults["chat"]);

        var (json, env) = await EnvironmentAsync(ai);
        var config = JsonNode.Parse(json)!["upstreams"]!.AsArray().Single(u => u!["id"]!.GetValue<string>() == "scaleway")!;
        Assert.Equal("https://api.scaleway.ai/v1", config["baseUrl"]!.GetValue<string>());
        Assert.Null(config["anthropicBaseUrl"]);
        Assert.Equal("scaleway", config["native"]!["kind"]!.GetValue<string>());
        Assert.Contains(env.Values, v => ReferenceEquals(v, key.Resource));
    }

    [Fact]
    public async Task A_pool_and_a_Project_go_to_the_catalog_as_parameters_and_a_project_segment()
    {
        var (builder, ai) = Platform("pool");
        var key = builder.AddParameter("scw-key", secret: true);
        var key2 = builder.AddParameter("scw-key-2", secret: true);
        ai.WithScaleway(key, s =>
        {
            s.UpstreamKeys = ScalewayUpstreamKeys.Pool(key2);
            s.ProjectId = Project;
            s.LockedRetrySeconds = 120;
            s.KeyRejectedSeconds = 30;
            Models(s);
        });
        var upstream = ai.Resource.Catalog.Upstreams.Single(u => u.Id == "scaleway");
        Assert.Equal($"https://api.scaleway.ai/{Project}/v1", upstream.BaseUrl);
        Assert.Equal(["scw-key-2"], upstream.Native!.PoolKeyParameters!);
        Assert.Equal(("pool", "120", "30"), (upstream.Native.Settings["upstreamKeys"], upstream.Native.Settings["lockedRetrySeconds"], upstream.Native.Settings["keyRejectedSeconds"]));
        var (_, env) = await EnvironmentAsync(ai);
        Assert.Contains(env.Values, v => ReferenceEquals(v, key2.Resource));
    }

    [Fact]
    public void What_Scaleway_cannot_do_is_refused_in_the_AppHost()
    {
        var (builder, ai) = Platform("refusals");
        var key = builder.AddParameter("scw-key", secret: true);
        var plain = builder.AddParameter("not-secret");
        Assert.Contains("anthropic.messages", Assert.ThrowsAny<Exception>(() => ai.WithScaleway(key, s =>
            s.Models(m => m.Add("chat", "mistral-small-3.2-24b-instruct-2506", protocols: ["openai.chat", "anthropic.messages"])))).Message);
        Assert.Contains("offers no models", Assert.ThrowsAny<Exception>(() => ai.WithScaleway(key, (ScalewayOptions _) => { })).Message);
        Assert.Contains("not a Scaleway model id", Assert.ThrowsAny<Exception>(() => ai.WithScaleway(key, s =>
            s.Models(m => m.Add("chat", "mistral/Mistral-Small")))).Message);
        Assert.Contains("secret parameter", Assert.ThrowsAny<Exception>(() => ai.WithScaleway(plain, Models)).Message);
        Assert.Contains("UUIDs", Assert.ThrowsAny<Exception>(() => ai.WithScaleway(key, s => { s.ProjectId = "tangkraft"; Models(s); })).Message);
        Assert.Contains("twice", Assert.ThrowsAny<Exception>(() => ai.WithScaleway(key, s => { s.UpstreamKeys = ScalewayUpstreamKeys.Pool(key); Models(s); })).Message);
        Assert.Throws<ArgumentException>(() => ScalewayUpstreamKeys.Pool());
    }

    [Fact]
    public async Task Per_registration_carries_the_admin_key_as_a_parameter_and_its_settings()
    {
        var (builder, ai) = Platform("perreg");
        var key = builder.AddParameter("scw-key", secret: true);
        var admin = builder.AddParameter("scw-admin", secret: true);
        ai.WithScaleway(key, s =>
        {
            s.UpstreamKeys = ScalewayUpstreamKeys.PerRegistration(readySeconds: 2, keyLifetimeHours: 720);
            s.AdminKey = admin;
            s.ProjectId = Project;
            s.OrganizationId = Organization;
            s.Instance = "tangkraft-test";
            Models(s);
        });
        var upstream = ai.Resource.Catalog.Upstreams.Single(u => u.Id == "scaleway");
        Assert.Equal(("scw-admin", "https://api.scaleway.com"), (upstream.Native!.AdminKeyParameter, upstream.Native.AdminUrl));
        var settings = upstream.Native.Settings;
        Assert.Equal(("registration", "aipp-", "2", "720", "tangkraft-test", Organization),
            (settings["upstreamKeys"], settings["keyPrefix"], settings["readySeconds"], settings["keyLifetimeHours"], settings["instance"], settings["organizationId"]));
        var (json, env) = await EnvironmentAsync(ai);
        Assert.DoesNotContain(Admin, json);
        Assert.Contains(env.Values, v => ReferenceEquals(v, admin.Resource));

        // Defaults: one second, the Organization's key lifetime, the instance derived by the platform.
        var (b2, ai2) = Platform("perreg-defaults");
        ai2.WithScaleway(b2.AddParameter("scw-key", secret: true), s =>
        {
            s.KeyPerRegistration();
            s.WithAdminKey(b2.AddParameter("scw-admin", secret: true)).InProject(Project);
            Models(s);
        });
        var d = ai2.Resource.Catalog.Upstreams.Single(u => u.Id == "scaleway").Native!.Settings;
        Assert.Equal("1", d["readySeconds"]);
        Assert.False(d.ContainsKey("keyLifetimeHours") || d.ContainsKey("instance") || d.ContainsKey("organizationId"));
    }

    [Fact]
    public void Per_registration_without_an_admin_key_or_a_Project_or_with_bad_values_stops_the_apphost()
    {
        var (builder, ai) = Platform("perreg-refusals");
        var key = builder.AddParameter("scw-key", secret: true);
        var admin = builder.AddParameter("scw-admin", secret: true);
        var plain = builder.AddParameter("not-secret");
        Assert.Contains("needs an IAM admin key", Assert.ThrowsAny<Exception>(() => ai.WithScaleway(key, s =>
            { s.UpstreamKeys = ScalewayUpstreamKeys.PerRegistration(); s.ProjectId = Project; Models(s); })).Message);
        Assert.Contains("needs the Project", Assert.ThrowsAny<Exception>(() => ai.WithScaleway(key, s =>
            { s.UpstreamKeys = ScalewayUpstreamKeys.PerRegistration(); s.AdminKey = admin; Models(s); }, "b")).Message);
        Assert.Contains("secret parameter", Assert.ThrowsAny<Exception>(() => ai.WithScaleway(key, s =>
            { s.UpstreamKeys = ScalewayUpstreamKeys.PerRegistration(); s.AdminKey = plain; s.ProjectId = Project; Models(s); }, "c")).Message);
        Assert.Contains("different secrets", Assert.ThrowsAny<Exception>(() => ai.WithScaleway(key, s =>
            { s.UpstreamKeys = ScalewayUpstreamKeys.PerRegistration(); s.AdminKey = key; s.ProjectId = Project; Models(s); }, "d")).Message);
        Assert.Contains("UUIDs", Assert.ThrowsAny<Exception>(() => ai.WithScaleway(key, s =>
            { s.UpstreamKeys = ScalewayUpstreamKeys.PerRegistration(); s.AdminKey = admin; s.ProjectId = Project; s.OrganizationId = "tangkraft"; Models(s); }, "e")).Message);
        Assert.Throws<ArgumentOutOfRangeException>(() => ScalewayUpstreamKeys.PerRegistration(readySeconds: 31));
        Assert.Throws<ArgumentOutOfRangeException>(() => ScalewayUpstreamKeys.PerRegistration(keyLifetimeHours: 0));
        Assert.Throws<ArgumentException>(() => ScalewayUpstreamKeys.PerRegistration(keyPrefix: "AIPP_"));
    }

    [Fact]
    public void The_older_overload_still_declares_a_plain_chat_only_upstream()
    {
        var (builder, ai) = Platform("older");
        var key = builder.AddParameter("scw-key", secret: true);
        // Plain: no provider, so nothing checks the declared geography against Scaleway's documentation.
        ai.WithScaleway(key, (AIModelCatalogBuilder m) => m.Model("chat", "mistral-small-3.2-24b-instruct-2506", "mistral-small", ["DE"], "declared"));
        var upstream = ai.Resource.Catalog.Upstreams.Single(u => u.Id == "scaleway");
        Assert.Equal("https://api.scaleway.ai/v1", upstream.BaseUrl);
        Assert.True(upstream.Native is null || upstream.Native.Kind != "scaleway");
    }

    // ---- with a resource ----

    [Fact]
    public async Task An_emulator_on_a_dynamic_port_is_reached_by_its_endpoint_with_its_seeded_key_and_the_platform_waits()
    {
        var (builder, ai) = Platform("dynamic");
        var scaleway = builder.AddScaleway("scaleway").RunAsEmulator(e => e.WithDataDir(DataDir("s-dynamic")));
        ai.WithScaleway(scaleway, Models);

        var upstream = ai.Resource.Catalog.Upstreams.Single(u => u.Id == "scaleway");
        Assert.Equal((null, null, false), (upstream.BaseUrl, upstream.AnthropicBaseUrl, upstream.AnthropicAtStart));
        Assert.Equal("scaleway-secret-key", upstream.ApiKeyParameter);

        await BeforeStartAsync(builder);
        Assert.Contains(ai.Resource.Emulator!.Annotations.OfType<WaitAnnotation>(), w => w.Resource.Name == "scaleway-emulator");
        var (json, env) = await EnvironmentAsync(ai);
        var expression = Assert.IsType<ReferenceExpression>(env["AIP_EMULATOR_JSON"]);
        static IEnumerable<object> Flatten(object v) => v is ReferenceExpression r ? r.ValueProviders.SelectMany(Flatten) : [v];
        var endpoints = Flatten(expression).OfType<EndpointReference>().ToList();
        Assert.Contains(endpoints, e => e.Resource.Name == "scaleway-emulator" && e.EndpointName == ScalewayResource.HttpEndpointName);
        Assert.DoesNotContain("api.scaleway.ai", json);
        Assert.Contains(env.Values, v => ReferenceEquals(v, scaleway.Resource.SecretKey));
        Assert.DoesNotContain((await scaleway.Resource.SecretKey.GetValueAsync(default))!, json);
    }

    [Fact]
    public async Task Pool_keys_and_a_Project_follow_the_resource_whichever_was_called_first()
    {
        var (builder, ai) = Platform("resource-pool");
        var scaleway = builder.AddScaleway("scaleway");
        var realKey = scaleway.Resource.SecretKey;
        var early = scaleway.AddKey("2");
        ai.WithScaleway(scaleway, s => { s.UpstreamKeys = ScalewayUpstreamKeys.Pool(early); Models(s); });
        scaleway.RunAsEmulator(e => e.WithPort(7772).WithDataDir(DataDir("s-pool"))).WithProjectId();

        await BeforeStartAsync(builder);
        var upstream = ai.Resource.Catalog.Upstreams.Single(u => u.Id == "scaleway");
        Assert.Same(scaleway.Resource.SecretKey, upstream.ApiKey);
        Assert.NotSame(realKey, upstream.ApiKey);
        Assert.Same(scaleway.Resource.Keys["2"], Assert.Single(upstream.Native!.PoolKeys!));
        Assert.Equal(["scaleway-secret-key-2"], upstream.Native.PoolKeyParameters!);
        var project = await scaleway.Resource.ProjectId!.GetValueAsync(default);
        Assert.True(Guid.TryParse(project, out _));
        Assert.Equal($"http://localhost:7772/{project}/v1", upstream.BaseUrl);

        var (json, env) = await EnvironmentAsync(ai);
        Assert.Contains(env.Values, v => ReferenceEquals(v, scaleway.Resource.Keys["2"]));
        Assert.DoesNotContain(env.Values, v => ReferenceEquals(v, realKey) || ReferenceEquals(v, early.Resource));
        Assert.Contains("\"upstreamKeys\":\"pool\"", json);
    }

    [Fact]
    public async Task The_real_service_gets_its_literal_url_and_its_parameter()
    {
        var (builder, ai) = Platform("real");
        builder.Configuration["Parameters:scaleway-secret-key"] = Key;
        var scaleway = builder.AddScaleway("scaleway");
        ai.WithScaleway(scaleway, Models);
        var upstream = ai.Resource.Catalog.Upstreams.Single(u => u.Id == "scaleway");
        Assert.Equal("https://api.scaleway.ai/v1", upstream.BaseUrl);
        var (json, env) = await EnvironmentAsync(ai);
        var config = JsonNode.Parse(json)!["upstreams"]!.AsArray().Single(u => u!["id"]!.GetValue<string>() == "scaleway")!;
        Assert.Equal("https://api.scaleway.ai/v1", config["baseUrl"]!.GetValue<string>());
        Assert.Contains(env.Values, v => ReferenceEquals(v, scaleway.Resource.SecretKey));
        Assert.DoesNotContain("\"anthropicAtStart\"", JsonSerializer.Serialize(ai.Resource.Catalog, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
    }

    [Fact]
    public async Task Per_registration_against_the_emulator_adds_and_seeds_an_admin_key_and_binds_its_endpoint_as_the_IAM_api()
    {
        var (builder, ai) = Platform("perreg-emulator");
        var scaleway = builder.AddScaleway("scaleway").RunAsEmulator(e => e.WithDataDir(DataDir("s-perreg"))).WithProjectId();
        ai.WithScaleway(scaleway, s => { s.KeyPerRegistration(readySeconds: 0); Models(s); });

        var admin = Assert.IsType<ParameterResource>(scaleway.Resource.AdminKey);
        Assert.Equal("scaleway-admin-secret-key", admin.Name);
        var upstream = ai.Resource.Catalog.Upstreams.Single(u => u.Id == "scaleway");
        Assert.Equal("scaleway-admin-secret-key", upstream.Native!.AdminKeyParameter);
        Assert.Null(upstream.Native.AdminUrl);   // a dynamic port: bound at start

        await BeforeStartAsync(builder);
        var (json, env) = await EnvironmentAsync(ai);
        Assert.Contains(env.Values, v => ReferenceEquals(v, admin));
        Assert.DoesNotContain((await admin.GetValueAsync(default))!, json);
        Assert.Contains("\"upstreamKeys\":\"registration\"", json);
        Assert.DoesNotContain("api.scaleway.com", json);

        // Without a Project the AppHost stops before start, whichever was called first.
        var (b2, ai2) = Platform("perreg-noproject");
        var s2 = b2.AddScaleway("scaleway").RunAsEmulator(e => e.WithDataDir(DataDir("s-perreg-np")));
        ai2.WithScaleway(s2, s => { s.KeyPerRegistration(); Models(s); });
        Assert.Contains("needs the Project", (await Assert.ThrowsAnyAsync<Exception>(() => BeforeStartAsync(b2))).ToString());
    }

    [Fact]
    public void Per_registration_against_the_real_service_asks_for_an_admin_key_parameter()
    {
        var (builder, ai) = Platform("perreg-real");
        var scaleway = builder.AddScaleway("scaleway").WithProjectId();
        ai.WithScaleway(scaleway, s => { s.KeyPerRegistration(); Models(s); });
        var upstream = ai.Resource.Catalog.Upstreams.Single(u => u.Id == "scaleway");
        Assert.Equal(("scaleway-admin-secret-key", "https://api.scaleway.com"), (upstream.Native!.AdminKeyParameter, upstream.Native.AdminUrl));
        Assert.Contains(builder.Resources, r => r is ParameterResource { Name: "scaleway-admin-secret-key", Secret: true });
    }

    [Fact]
    public void The_url_and_Project_come_from_the_resource()
    {
        var (builder, ai) = Platform("urls");
        var scaleway = builder.AddScaleway("scaleway").RunAsEmulator(e => e.WithDataDir(DataDir("s-urls")));
        Assert.Contains("leave BaseUrl, AdminApiUrl and ProjectId unset", Assert.ThrowsAny<Exception>(() =>
            ai.WithScaleway(scaleway, s => { s.ProjectId = Project; Models(s); })).Message);
    }
    [Fact]
    public async Task A_pinned_emulator_reaches_the_platform_by_its_endpoint_not_by_localhost()
    {
        // A platform in a container cannot reach http://localhost:{port}: the emulator must go in as its endpoint,
        // which Aspire resolves to the emulator's address on the container network (measured: a 502 from 0.7.1).
        var (builder, ai) = Platform("endpoint");
        var scaleway = builder.AddScaleway("scaleway").RunAsEmulator(e => e.WithPort(7772).WithDataDir(DataDir("s-endpoint")));
        ai.WithScaleway(scaleway, Models);
        var (json, env) = await EnvironmentAsync(ai);
        Assert.DoesNotContain("localhost:7772", json);
        var expression = Assert.IsType<ReferenceExpression>(env["AIP_EMULATOR_JSON"]);
        Assert.Contains(Flatten(expression), v => v is EndpointReference endpoint && endpoint.Resource.Name == scaleway.Resource.Emulator!.Runner.Resource.Name);
    }

    private static IEnumerable<object?> Flatten(ReferenceExpression expression) =>
        expression.ValueProviders.SelectMany(v => v is ReferenceExpression inner ? Flatten(inner) : [v]);
}
