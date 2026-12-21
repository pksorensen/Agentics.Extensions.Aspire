using System.Text.Json.Nodes;
using Aspire.Hosting.AI;
using Aspire.Hosting.ApplicationModel;
using Microsoft.Extensions.DependencyInjection;

namespace Aspire.Hosting.AI.Tests;

public sealed class HostingTests
{
    private static string FakeEmulatorProject()
    {
        var dir = Path.Combine(AppContext.BaseDirectory, ".local", "fake-emulator");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "AIPlatform.Emulator.csproj");
        if (!File.Exists(path)) File.WriteAllText(path, "<Project Sdk=\"Microsoft.NET.Sdk.Web\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>");
        return path;
    }

    private static (IDistributedApplicationBuilder Builder, IResourceBuilder<AIGatewayResource> Ai,
        IResourceBuilder<ExecutableResource> Foundry, IResourceBuilder<ExecutableResource> Home) Sample(
        DistributedApplicationOperation operation = DistributedApplicationOperation.Run)
    {
        var builder = DistributedApplication.CreateBuilder(new DistributedApplicationOptions
        {
            Args = operation == DistributedApplicationOperation.Publish ? ["--publisher", "manifest", "--output-path", Path.Combine(AppContext.BaseDirectory, ".local", "manifest")] : [],
            DisableDashboard = true,
        });
        var foundry = builder.AddExecutable("foundry", "true", ".")
            .WithHttpEndpoint(port: 7381, name: "http", isProxied: false);
        var ai = builder.AddAIGateway("ai")
            .RunAsEmulator(o =>
            {
                o.HostPort = 7300;
                o.Name = "Tangkraft AI";
                o.Operator = "Tangkraft IT";
                o.SourceProject = FakeEmulatorProject();
                o.DataDir = Path.Combine(AppContext.BaseDirectory, ".local", "ai-data");
            })
            .WithFoundry(foundry.GetEndpoint("http"), "tangkraft-se", "tangkraft-local-account-key", m => m
                .Model("chat-eu", "gpt-5.1", "gpt-5.1", ["SE"])
                .Model("code-eu", "gpt-5.1-codex", "gpt-5.1-codex", ["SE"], "declared", "openai.responses", "openai.chat")
                .Model("chat-global", "gpt-5.1-global", "gpt-5.1", ["global"])
                .Default("chat", "chat-eu").Default("code", "code-eu"))
            .WithUser("mikkel.lund@tangkraft.test", "Mikkel Lund")
            .WithUser("anders.berg@tangkraft.test", "Anders Berg", admin: true)
            .WithSeedProject("service-answers", "Service Answers", p => p
                .Owner("anders.berg@tangkraft.test").Member("mikkel.lund@tangkraft.test")
                .RoleMapping("chat", "chat-eu")
                .App("answers", "Answers", r => r.Role("chat")));
        var home = builder.AddExecutable("home", "bash", ".", "scripts/home-dev.sh", ".")
            .WithHttpEndpoint(port: 7373, name: "http", isProxied: false, env: "PORT")
            .WithAIPlatform(ai, "home", r => r.Role("chat").Role("chat-small"));
        ai.WithPortal(home);
        return (builder, ai, foundry, home);
    }

    private static void Allocate(IResource resource, int port)
    {
        foreach (var e in resource.Annotations.OfType<EndpointAnnotation>())
            e.AllocatedEndpoint = new AllocatedEndpoint(e, "localhost", port);
    }

    private static async Task<Dictionary<string, object>> RunEnvironmentAsync(IResource resource, IServiceProvider? services = null)
    {
        var env = new Dictionary<string, object>();
        var execution = services is null
            ? new DistributedApplicationExecutionContext(DistributedApplicationOperation.Run)
            : new DistributedApplicationExecutionContext(new DistributedApplicationExecutionContextOptions(DistributedApplicationOperation.Run) { Services = services });
        var context = new EnvironmentCallbackContext(execution, resource, env);
        foreach (var callback in resource.Annotations.OfType<EnvironmentCallbackAnnotation>())
            await callback.Callback(context);
        return env;
    }

    private static async Task<string?> ResolveAsync(object value) => value switch
    {
        string s => s,
        IValueProvider p => await p.GetValueAsync(),
        _ => value.ToString(),
    };

    [Fact]
    public void Resource_graph_has_gateway_emulator_and_registration()
    {
        var (builder, ai, foundry, home) = Sample();
        var resources = builder.Resources.ToDictionary(r => r.Name);

        Assert.IsType<AIGatewayResource>(resources["ai"]);
        var emulator = resources["ai-emulator"];
        Assert.Same(emulator, ai.Resource.Emulator);
        Assert.Equal("http://localhost:7300", ai.Resource.FixedPlatformUrl);
        var endpoint = Assert.Single(emulator.Annotations.OfType<EndpointAnnotation>());
        Assert.Equal(7300, endpoint.Port);
        Assert.False(endpoint.IsProxied);
        Assert.Contains(emulator.Annotations.OfType<HealthCheckAnnotation>(), _ => true);
        Assert.Contains(emulator.Annotations.OfType<WaitAnnotation>(), w => w.Resource == foundry.Resource);

        var registration = Assert.IsType<AIRegistrationResource>(resources["home-ai"]);
        Assert.Equal(("home", "home", "dev"), (registration.Project, registration.AppId, registration.Stage));
        Assert.Contains(home.Resource.Annotations.OfType<WaitAnnotation>(), w => w.Resource == registration);
        // Not IResourceWithParent: Aspire forbids waiting on one's own child.
        Assert.IsNotAssignableFrom<IResourceWithParent>(registration);
        Assert.True(registration.HasAnnotationOfType<ManifestPublishingCallbackAnnotation>()); // ExcludeFromManifest
    }

    [Fact]
    public async Task Agent_setup_can_be_turned_off()
    {
        var (_, ai, foundry, home) = Sample();
        ai.Resource.Options!.AgentSetup = false;
        Allocate(foundry.Resource, 7381);
        Allocate(home.Resource, 7373);
        Allocate(ai.Resource.Emulator!, 7300);
        var env = await RunEnvironmentAsync(ai.Resource.Emulator!);
        var config = JsonNode.Parse((await ResolveAsync(env[AIGatewayHostingExtensions.EnvConfig]))!)!;
        Assert.False(config["agentSetup"]!["enabled"]!.GetValue<bool>());
    }

    [Fact]
    public async Task Emulator_configuration_matches_the_contract()
    {
        var (builder, ai, foundry, home) = Sample();
        Allocate(foundry.Resource, 7381);
        Allocate(home.Resource, 7373);
        Allocate(ai.Resource.Emulator!, 7300);

        var env = await RunEnvironmentAsync(ai.Resource.Emulator!);
        Assert.Equal("false", env["DOTNET_hostBuilder__reloadConfigOnChange"]);
        var json = await ResolveAsync(env[AIGatewayHostingExtensions.EnvConfig]);
        var config = JsonNode.Parse(json!)!.AsObject();

        Assert.Equal("http://localhost:7300", config["publicUrl"]!.GetValue<string>());
        Assert.EndsWith("ai-data", config["dataDir"]!.GetValue<string>());
        Assert.Equal("Tangkraft AI", config["platform"]!["name"]!.GetValue<string>());
        Assert.Equal("Tangkraft IT", config["platform"]!["operator"]!.GetValue<string>());
        Assert.Equal("twin", config["platform"]!["instance"]!.GetValue<string>());
        Assert.Equal("http://localhost:7373", config["platform"]!["portal"]!.GetValue<string>());
        Assert.Equal(["http://localhost:7373"], config["allowedOrigins"]!.AsArray().Select(o => o!.GetValue<string>()));
        Assert.True(config["demoApproval"]!.GetValue<bool>());
        Assert.True(config["selfServiceProjects"]!.GetValue<bool>());
        Assert.Equal("experiment", config["defaultTier"]!.GetValue<string>());

        var users = config["users"]!.AsArray();
        Assert.Equal(2, users.Count);
        Assert.True(users[1]!["admin"]!.GetValue<bool>());

        var portal = config["clients"]!.AsArray().Single(c => c!["clientId"]!.GetValue<string>() == "aip-portal")!;
        Assert.Equal("http://localhost:7373/callback", portal["redirectUris"]![0]!.GetValue<string>());
        var cli = config["clients"]!.AsArray().Single(c => c!["clientId"]!.GetValue<string>() == "aip-cli")!;
        Assert.Equal(["device_code", "authorization_code", "refresh_token"], cli["grants"]!.AsArray().Select(g => g!.GetValue<string>()));
        Assert.Equal(["http://127.0.0.1:51789/callback", "http://127.0.0.1:51790/callback", "http://127.0.0.1:51791/callback"],
            cli["redirectUris"]!.AsArray().Select(u => u!.GetValue<string>()));
        Assert.False(config.ContainsKey("agentSetup")); // on is the emulator's own default

        Assert.Equal(200000, config["tiers"]!["experiment"]!["tokensPerMinute"]!.GetValue<long>());
        var upstream = config["upstreams"]![0]!;
        Assert.Equal("foundry", upstream["id"]!.GetValue<string>());
        Assert.Equal("foundry-emulator", upstream["kind"]!.GetValue<string>());
        Assert.Equal("http://localhost:7381", upstream["baseUrl"]!.GetValue<string>());
        Assert.Equal("tangkraft-se", upstream["account"]!.GetValue<string>());
        Assert.Equal("tangkraft-local-account-key", upstream["accountKey"]!.GetValue<string>());

        var models = config["models"]!.AsArray();
        Assert.Equal(3, models.Count);
        Assert.Equal("gpt-5.1-codex", models[1]!["deployment"]!.GetValue<string>());
        Assert.Equal(["openai.responses", "openai.chat"], models[1]!["protocols"]!.AsArray().Select(p => p!.GetValue<string>()));
        Assert.Equal(["chat"], models[0]!["kinds"]!.AsArray().Select(p => p!.GetValue<string>()));
        Assert.Equal("chat-eu", config["tierDefaults"]!["chat"]!.GetValue<string>());
        Assert.Equal("EU", config["projectPolicy"]!["dataBoundary"]![0]!.GetValue<string>());
        Assert.Equal(10, config["mirrorIntervalSeconds"]!.GetValue<int>());

        var seed = config["seedProjects"]![0]!;
        Assert.Equal("service-answers", seed["id"]!.GetValue<string>());
        Assert.Equal("anders.berg@tangkraft.test", seed["owner"]!.GetValue<string>());
        Assert.Equal("chat-eu", seed["roleMapping"]!["chat"]!.GetValue<string>());
        var seedApp = seed["apps"]![0]!;
        Assert.Equal("dev", seedApp["stage"]!.GetValue<string>());
        Assert.Equal("Service Answers", seedApp["request"]!["context"]!["projectName"]!.GetValue<string>());
        Assert.Equal("chat", seedApp["request"]!["roles"]![0]!["name"]!.GetValue<string>());
    }

    [Fact]
    public async Task Environment_carries_the_spec_15_variables_and_blanks_anthropic()
    {
        var (_, ai, _, home) = Sample();
        Allocate(ai.Resource.Emulator!, 7300);
        var registration = (AIRegistrationResource)home.ApplicationBuilder.Resources.Single(r => r.Name == "home-ai");
        var now = DateTimeOffset.UtcNow;
        registration.Result = new RegistrationResult("http://localhost:7300", "aip_test_key", "cred_1", now, now.AddHours(12),
            new Dictionary<string, string> { ["chat"] = "chat-eu", ["chat-small"] = "chat-small-eu" }, [], "http://localhost:7373", false);

        var env = await RunEnvironmentAsync(home.Resource);
        async Task<string?> V(string name) => await ResolveAsync(env[name]);

        Assert.Equal("http://localhost:7300/openai/v1", await V("AI_URI"));
        Assert.Equal("http://localhost:7300/openai/v1", await V("AI_ENDPOINT"));
        Assert.Equal("aip_test_key", await V("AI_KEY"));
        Assert.Equal("chat", await V("AI_MODELNAME"));
        Assert.Equal("chat,chat-small", await V("AI_MODELS"));
        Assert.Equal("chat", await V("AI_MODELNAME_CHAT"));
        Assert.Equal("chat-small", await V("AI_MODELNAME_CHAT_SMALL"));
        Assert.Equal("http://localhost:7300", await V("AI_PLATFORMURL"));
        Assert.Equal("home", await V("AI_PROJECT"));
        Assert.Equal("home", await V("AI_APP"));
        Assert.Equal("dev", await V("AI_STAGE"));
        Assert.Equal("http://localhost:7300/openai/v1", await V("OPENAI_BASE_URL"));
        Assert.Equal("aip_test_key", await V("OPENAI_API_KEY"));
        Assert.Equal("", await V("ANTHROPIC_BASE_URL"));
        Assert.Equal("", await V("ANTHROPIC_AUTH_TOKEN"));
        Assert.Equal("", await V("ANTHROPIC_API_KEY"));
        Assert.False(env.ContainsKey("AZURE_OPENAI_ENDPOINT"));
        Assert.False(env.ContainsKey("AI_ANTHROPICURI"));
    }

    [Fact]
    public async Task Url_overload_rewrites_loopback_for_containers()
    {
        var builder = DistributedApplication.CreateBuilder(new DistributedApplicationOptions { DisableDashboard = true });
        var app = builder.AddContainer("chatbot", "alpine").WithAIPlatform("http://localhost:7300/", "home");
        var registration = (AIRegistrationResource)builder.Resources.Single(r => r.Name == "chatbot-ai");
        var now = DateTimeOffset.UtcNow;
        registration.Result = new RegistrationResult("http://localhost:7300", "aip_k", "cred_1", now, now.AddHours(12),
            new Dictionary<string, string> { ["chat"] = "chat-eu" }, [], null, false);

        var env = await RunEnvironmentAsync(app.Resource);
        Assert.Equal("http://host.docker.internal:7300/openai/v1", env["AI_URI"]);
        Assert.Equal("http://localhost:7300", env["AI_PLATFORMURL"]);
        Assert.Equal("chatbot", registration.AppId);
    }

    [Fact]
    public void Roles_that_encode_alike_fail_at_build_time()
    {
        var builder = DistributedApplication.CreateBuilder(new DistributedApplicationOptions { DisableDashboard = true });
        var app = builder.AddExecutable("bot", "true", ".");
        var error = Assert.Throws<DistributedApplicationException>(() =>
            app.WithAIPlatform("http://localhost:7300", "home", r => r.Role("chat-small").Role("chat.small")));
        Assert.Contains("AI_MODELNAME_CHAT_SMALL", error.Message);
    }

    [Fact]
    public void A_second_binding_may_not_write_the_same_family()
    {
        var builder = DistributedApplication.CreateBuilder(new DistributedApplicationOptions { DisableDashboard = true });
        var app = builder.AddExecutable("bot", "true", ".").WithAIPlatform("http://localhost:7300", "home");
        Assert.Throws<DistributedApplicationException>(() =>
            app.WithAIPlatform("http://localhost:7400", "other", r => r.Binding("other")));
        app.WithAIPlatform("http://localhost:7400", "other", r => r.Binding("second").Families("anthropic"));
        Assert.Contains(builder.Resources, r => r.Name == "bot-second");
    }

    [Fact]
    public void Publish_mode_adds_no_registration()
    {
        var (builder, _, _, home) = Sample(DistributedApplicationOperation.Publish);
        Assert.DoesNotContain(builder.Resources, r => r is AIRegistrationResource);
        Assert.DoesNotContain(home.Resource.Annotations.OfType<WaitAnnotation>(), w => w.Resource is AIRegistrationResource);
    }

    [Fact]
    public void WithAIPlatform_before_RunAsEmulator_is_a_clear_error()
    {
        var builder = DistributedApplication.CreateBuilder(new DistributedApplicationOptions { DisableDashboard = true });
        var ai = builder.AddAIGateway("ai");
        var error = Assert.Throws<InvalidOperationException>(() => builder.AddExecutable("bot", "true", ".").WithAIPlatform(ai, "home"));
        Assert.Contains("RunAsEmulator", error.Message);
    }

    [Fact]
    public void Container_mode_uses_the_package_version_tag_and_mounts_data()
    {
        var builder = DistributedApplication.CreateBuilder(new DistributedApplicationOptions { DisableDashboard = true });
        var ai = builder.AddAIGateway("ai").RunAsEmulator(o => o.DataDir = Path.Combine(AppContext.BaseDirectory, ".local", "c-data"));
        var container = Assert.IsType<ContainerResource>(ai.Resource.Emulator);
        var image = Assert.Single(container.Annotations.OfType<ContainerImageAnnotation>());
        Assert.Equal("ghcr.io/pksorensen/ai-platform-emulator", string.Join("/", new[] { image.Registry, image.Image }.Where(p => !string.IsNullOrEmpty(p))));
        Assert.Equal(AIGatewayResource.PackageVersion, image.Tag);
        Assert.Contains(container.Annotations.OfType<ContainerMountAnnotation>(), m => m.Target == "/data");
        Assert.Equal(8080, container.Annotations.OfType<EndpointAnnotation>().Single().TargetPort);
        Assert.Null(ai.Resource.FixedPlatformUrl);
    }
}
