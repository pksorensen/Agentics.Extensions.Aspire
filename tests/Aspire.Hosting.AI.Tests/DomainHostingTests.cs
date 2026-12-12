using System.Text.Json.Nodes;
using Aspire.Hosting.AI;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.MicrosoftTenant;

namespace Aspire.Hosting.AI.Tests;

/// <summary>The directory and catalogue verbs (port contract P§7.2) and their AIP_EMULATOR_JSON shape.</summary>
public sealed class DomainHostingTests
{
    private static string Local(params string[] parts)
    {
        var path = Path.Combine([AppContext.BaseDirectory, ".local", .. parts]);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        return path;
    }

    private static string FakeEmulatorProject()
    {
        var path = Local("fake-emulator", "AIPlatform.Emulator.csproj");
        if (!File.Exists(path)) File.WriteAllText(path, "<Project Sdk=\"Microsoft.NET.Sdk.Web\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>");
        return path;
    }

    private static (IDistributedApplicationBuilder Builder, IResourceBuilder<AIGatewayResource> Ai) Sample(string dataName, bool container = false)
    {
        var builder = DistributedApplication.CreateBuilder(new DistributedApplicationOptions { DisableDashboard = true });
        var foundry = builder.AddExecutable("foundry", "true", ".").WithHttpEndpoint(port: 7381, name: "http", isProxied: false);
        var dataDir = Local(dataName, "x");
        dataDir = Path.GetDirectoryName(dataDir)!;
        if (Directory.Exists(dataDir)) Directory.Delete(dataDir, recursive: true);
        var ai = builder.AddAIGateway("ai")
            .RunAsEmulator(o =>
            {
                o.HostPort = 7300;
                o.Name = "Tangkraft AI";
                if (!container) o.SourceProject = FakeEmulatorProject();
                o.DataDir = dataDir;
            })
            .WithFoundry(foundry.GetEndpoint("http"), "tangkraft-se", "key", m => m.Model("chat-eu", "gpt-5.1", "gpt-5.1", ["SE"]).Default("chat", "chat-eu"));
        return (builder, ai);
    }

    private static async Task<JsonObject> ConfigAsync(IResourceBuilder<AIGatewayResource> ai)
    {
        var resource = ai.Resource.Emulator!;
        foreach (var e in resource.Annotations.OfType<EndpointAnnotation>()) e.AllocatedEndpoint = new AllocatedEndpoint(e, "localhost", 7300);
        foreach (var u in ai.Resource.FoundryBindings.Values)
            foreach (var e in u.Endpoint.Resource.Annotations.OfType<EndpointAnnotation>()) e.AllocatedEndpoint = new AllocatedEndpoint(e, "localhost", 7381);
        var env = new Dictionary<string, object>();
        var context = new EnvironmentCallbackContext(new DistributedApplicationExecutionContext(DistributedApplicationOperation.Run), resource, env);
        foreach (var callback in resource.Annotations.OfType<EnvironmentCallbackAnnotation>()) await callback.Callback(context);
        var raw = env[AIGatewayHostingExtensions.EnvConfig];
        return JsonNode.Parse((raw as string ?? await ((IValueProvider)raw).GetValueAsync())!)!.AsObject();
    }

    [Fact]
    public async Task A_gateway_without_domain_verbs_writes_none_of_the_new_members()
    {
        var (_, ai) = Sample("dom-plain");
        ai.WithUser("mikkel.lund@tangkraft.test", "Mikkel Lund")
          .WithSeedProject("plain", "Plain", p => p.Owner("mikkel.lund@tangkraft.test"));
        var config = await ConfigAsync(ai);
        foreach (var name in new[] { "departments", "catalogue", "seedActivity" }) Assert.False(config.ContainsKey(name), name);
        var user = config["users"]![0]!.AsObject();
        foreach (var name in new[] { "department", "jobTitle", "site" }) Assert.False(user.ContainsKey(name), name);
        var project = config["seedProjects"]![0]!.AsObject();
        foreach (var name in new[] { "attributes", "dataProducts", "display", "seedUsage" }) Assert.False(project.ContainsKey(name), name);
    }

    [Fact]
    public async Task Directory_catalogue_and_seed_verbs_reach_the_emulator_and_snapshots_are_copied()
    {
        var snapshot = Local("dom-src", "fleet.json");
        File.WriteAllText(snapshot, """{"turbines":[]}""");
        var (_, ai) = Sample("dom-full");
        ai.WithDepartment("service", "Service")
          .WithUser("mikkel.lund@tangkraft.test", "Mikkel Lund", admin: false, department: "service", jobTitle: "Service engineer", site: "Esbjerg")
          .WithBlueprint("fleet-dashboard", "Fleet dashboard", "A dashboard.", ["A web app", "A snapshot"], "Build it.")
          .WithInitiative("fleet-radar", "Fleet Radar", i => i.Department("service").Origin("wish").Blueprint("fleet-dashboard").Project("fleet-radar"))
          .WithDataProduct("fleet", "Fleet", d => d.Kind("dataset").Owner("service", "mikkel.lund@tangkraft.test").Tag("gold-report").Snapshot(snapshot, "FLEET"))
          .WithCatalogueRule("gold-report", "Gold report", "Checked by finance.")
          .WithInitiativeStage("Live", "production")
          .WithSeedActivity("Tangkraft opened its AI platform.", null, 48)
          .WithSeedProject("turbine-log", "Turbine log", p => p
              .Owner("mikkel.lund@tangkraft.test").Department("service").Purpose("Read logs.").Risk("Limited").Status("Live")
              .Blueprint("fleet-dashboard").DataProduct("fleet").DisplayLoad(2200, 27)
              .App("codex", "Codex", r => r.Role("chat"))
              .SeededUsage("codex", "chat-eu", "mikkel.lund@tangkraft.test", days: 30, dailyInputTokens: 1_000_000, dailyOutputTokens: 200_000, dailyRequests: 40));
        var config = await ConfigAsync(ai);

        Assert.Equal("""[{"key":"service","name":"Service"}]""", config["departments"]!.ToJsonString());
        var user = config["users"]![0]!;
        Assert.Equal("service", user["department"]!.GetValue<string>());
        Assert.Equal("Esbjerg", user["site"]!.GetValue<string>());
        var catalogue = config["catalogue"]!;
        Assert.Equal("""["A web app","A snapshot"]""", catalogue["blueprints"]![0]!["youGet"]!.ToJsonString());
        Assert.Equal("fleet-radar", catalogue["initiatives"]![0]!["projectId"]!.GetValue<string>());
        var product = catalogue["dataProducts"]![0]!;
        Assert.Equal("snapshots/fleet.json", product["snapshot"]!.GetValue<string>());
        Assert.Equal("FLEET", product["jsGlobal"]!.GetValue<string>());
        Assert.Equal("""["mikkel.lund@tangkraft.test"]""", product["ownerUsernames"]!.ToJsonString());
        Assert.Equal("production", catalogue["stageByStatus"]!["Live"]!.GetValue<string>());
        Assert.Equal(48, config["seedActivity"]![0]!["hoursAgo"]!.GetValue<double>());
        Assert.Equal("""{"turbines":[]}""", File.ReadAllText(Path.Combine(config["dataDir"]!.GetValue<string>(), "snapshots", "fleet.json")));

        var seed = config["seedProjects"]![0]!;
        Assert.Equal("Live", seed["attributes"]!["status"]!.GetValue<string>());
        Assert.Equal("Limited", seed["attributes"]!["riskLevel"]!.GetValue<string>());
        Assert.Equal("fleet-dashboard", seed["attributes"]!["blueprintId"]!.GetValue<string>());
        Assert.Equal("""["fleet"]""", seed["dataProducts"]!.ToJsonString());
        Assert.Equal(2200, seed["display"]!["liveTokensPerMinute"]!.GetValue<long>());
        Assert.Equal(1_000_000, seed["seedUsage"]![0]!["dailyInputTokens"]!.GetValue<long>());
    }

    [Fact]
    public async Task Container_mode_names_the_snapshot_inside_the_mounted_data_dir()
    {
        var snapshot = Local("dom-src", "weather.json");
        File.WriteAllText(snapshot, """{"wind":12}""");
        var (_, ai) = Sample("dom-container", container: true);
        ai.WithDataProduct("weather", "Weather", d => d.Access("granted").Snapshot(snapshot));
        Assert.IsType<ContainerResource>(ai.Resource.Emulator);
        var config = await ConfigAsync(ai);
        Assert.Equal("/data", config["dataDir"]!.GetValue<string>());
        Assert.Equal("snapshots/weather.json", config["catalogue"]!["dataProducts"]![0]!["snapshot"]!.GetValue<string>());
        Assert.True(File.Exists(Path.Combine(AppContext.BaseDirectory, ".local", "dom-container", "snapshots", "weather.json")));
    }

    [Fact]
    public async Task WithCatalogue_loads_json_with_snapshots_relative_to_the_file()
    {
        var dir = Path.GetDirectoryName(Local("dom-cat", "data", "fleet.json"))!;
        File.WriteAllText(Path.Combine(dir, "fleet.json"), """{"n":1}""");
        var file = Path.Combine(Path.GetDirectoryName(dir)!, "catalogue.json");
        File.WriteAllText(file, """
            { // comments are fine
              "departments": [ { "key": "it", "name": "IT" } ],
              "blueprints": [ { "id": "bp", "name": "BP", "youGet": "One app" } ],
              "initiatives": [ { "id": "i1", "name": "I1", "companyWide": true, "builtin": true, "href": "https://x.test" } ],
              "dataProducts": [ { "id": "fleet", "name": "Fleet", "snapshot": "data/fleet.json", "access": "granted" } ],
              "rules": [ { "id": "r", "title": "R", "text": "T" } ],
              "stageByStatus": { "Trial": "pilot" },
              "activity": [ { "text": "Hello", "hoursAgo": 3 } ],
            }
            """);
        var (_, ai) = Sample("dom-cat-data");
        ai.WithCatalogue(file);
        var config = await ConfigAsync(ai);
        Assert.Equal("IT", config["departments"]![0]!["name"]!.GetValue<string>());
        Assert.Equal("One app", config["catalogue"]!["blueprints"]![0]!["youGet"]!.GetValue<string>());
        Assert.True(config["catalogue"]!["initiatives"]![0]!["builtin"]!.GetValue<bool>());
        Assert.Equal("granted", config["catalogue"]!["dataProducts"]![0]!["access"]!.GetValue<string>());
        Assert.Equal("pilot", config["catalogue"]!["stageByStatus"]!["Trial"]!.GetValue<string>());
        Assert.Equal("Hello", config["seedActivity"]![0]!["text"]!.GetValue<string>());
        Assert.Equal("""{"n":1}""", File.ReadAllText(Path.Combine(config["dataDir"]!.GetValue<string>(), "snapshots", "fleet.json")));
    }

    [Fact]
    public async Task Profiles_overlay_the_tenant_people_under_sign_in()
    {
        var (builder, ai) = Sample("dom-signin");
        var tenant = builder.AddMicrosoftTenant("tangkraft.test", "7c1e0000-0000-4000-8000-000000000001", o => o.HostPort = 7365, name: "tangkraft-id")
            .AddUser("mikkel.lund@tangkraft.test", "Mikkel Lund", "Developer", [])
            .AddUser("anders.berg@tangkraft.test", "Anders Berg", "Platform owner", ["Platform.Admin"]);
        ai.WithUserProfile("mikkel.lund@tangkraft.test", "service", site: "Esbjerg"); // before WithSignIn on purpose
        ai.WithSignIn(tenant);
        foreach (var e in tenant.Resource.Annotations.OfType<EndpointAnnotation>()) e.AllocatedEndpoint = new AllocatedEndpoint(e, "localhost", 7365);
        var users = (await ConfigAsync(ai))["users"]!.AsArray();
        var mikkel = users.Single(u => u!["username"]!.GetValue<string>() == "mikkel.lund@tangkraft.test")!;
        Assert.Equal("service", mikkel["department"]!.GetValue<string>());
        Assert.Equal("Developer", mikkel["jobTitle"]!.GetValue<string>()); // the tenant's job title
        Assert.Equal("Esbjerg", mikkel["site"]!.GetValue<string>());
        Assert.False(users.Single(u => u!["username"]!.GetValue<string>() == "anders.berg@tangkraft.test")!.AsObject().ContainsKey("department"));
    }

    [Fact]
    public void Seed_attributes_refuse_platform_owned_names_and_catalogue_verbs_validate()
    {
        var (_, ai) = Sample("dom-validate");
        Assert.Throws<ArgumentException>(() => ai.WithSeedProject("x", "X", p => p.Attribute("owner", "a@b.test")));
        Assert.Throws<ArgumentException>(() => ai.WithInitiativeStage("Live", "done"));
        Assert.Throws<ArgumentException>(() => ai.WithDataProduct("Bad Id", "Bad"));
        Assert.Throws<ArgumentException>(() => ai.WithDataProduct("ok", "Ok", d => d.Access("open")));
    }
}
