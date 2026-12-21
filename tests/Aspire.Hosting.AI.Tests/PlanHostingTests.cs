using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Aspire.Hosting.ApplicationModel;
using Microsoft.Extensions.DependencyInjection;

namespace Aspire.Hosting.AI.Tests;

public sealed class PlanHostingTests : IDisposable
{
    private readonly string _dir = Path.Combine(AppContext.BaseDirectory, ".local", "plans-" + Guid.NewGuid().ToString("N"));
    private const string Secret = "fictional-telemetry-secret-for-test-only";
    public void Dispose() { if (Directory.Exists(_dir)) Directory.Delete(_dir, true); }
    private (IDistributedApplicationBuilder Builder, IResourceBuilder<AIGatewayResource> Ai) Platform()
    {
        Directory.CreateDirectory(_dir); var project = Path.Combine(_dir, "Emulator.csproj");
        File.WriteAllText(project, "<Project Sdk=\"Microsoft.NET.Sdk.Web\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>");
        var b = DistributedApplication.CreateBuilder(new DistributedApplicationOptions { DisableDashboard = true, ProjectDirectory = _dir });
        b.Configuration["Parameters:ingest"] = Secret;
        return (b, b.AddAIGateway("ai").RunAsEmulator(o => { o.SourceProject = project; o.DataDir = _dir; o.HostPort = 7300; }));
    }
    private static void Allocate(IResource r, int port)
    {
        foreach (var e in r.Annotations.OfType<EndpointAnnotation>()) e.AllocatedEndpoint = new(e, "localhost", e.Name == "https" ? port + 1 : port);
    }
    private static async Task<JsonNode> Config(IResource r, string key = "AIP_EMULATOR_JSON")
    {
        var env = new Dictionary<string, object>();
        var ctx = new EnvironmentCallbackContext(new DistributedApplicationExecutionContext(DistributedApplicationOperation.Run), r, env);
        foreach (var a in r.Annotations.OfType<EnvironmentCallbackAnnotation>()) await a.Callback(ctx);
        return JsonNode.Parse(env[key] is IValueProvider p ? (await p.GetValueAsync(TestContext.Current.CancellationToken))! : (string)env[key])!;
    }

    [Theory] [InlineData(false, "file")] [InlineData(true, "sqlite")]
    public async Task Vendor_configuration_has_no_roster_and_platform_settings_are_shared(bool sqlite, string storage)
    {
        var (b, ai) = Platform(); var token = b.AddParameter("ingest", secret: true);
        ai.WithTelemetry(t => t.Required()).WithProject("demo-a", repository: "https://git.example.test/demo-a");
        if (sqlite) ai.WithStorage(PlanStorage.Sqlite);
        ai.WithAnthropic(a => a.SeatPlan(150, s => s.Organization("org-one").Organization("org-two").Tier("premium", 180).Currency("EUR").TelemetryToken(token)));
        ai.WithOpenAIOrganization(o => o.SeatPlan(30, s => s.TelemetryToken(token).Policy(p => p.ReasoningEffort("medium"))));
        Allocate(ai.Resource.Emulator!, 7300); var config = await Config(ai.Resource.Emulator!);
        Assert.Equal(storage, (string?)config["planStorage"]); var plans = config["plans"]!.AsArray(); Assert.Equal(2, plans.Count);
        Assert.Null(plans[0]!["seats"]); Assert.Equal("anthropic-seat", (string?)plans[0]!["profile"]);
        Assert.Equal("EUR", (string?)plans[0]!["currency"]); Assert.Equal(2, plans[0]!["organizations"]!.AsArray().Count);
        Assert.Equal(180m, (decimal)plans[0]!["prices"]!["premium"]!);
        Assert.All(plans, plan => Assert.Equal("demo-a", (string?)plan!["telemetry"]!["repositories"]!["https://git.example.test/demo-a"]));
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Secret))), (string?)plans[0]!["telemetry"]!["sources"]![0]!["tokenHash"]);
        Assert.DoesNotContain(Secret, config.ToJsonString());
    }

    [Fact]
    public async Task Emulator_rosters_belong_to_vendor_resources_and_do_not_populate_platform_configuration()
    {
        var (b, ai) = Platform();
        var a = b.AddAnthropicOrganization("anthropic").RunAsEmulator(e => e.WithSeat("pilot@seat.test", "Pilot"));
        var o = b.AddOpenAIOrganization("openai").RunAsEmulator(e => e.WithSeat("copilot@seat.test", "Copilot"));
        ai.WithAnthropic(a, x => x.SeatPlan(150)); ai.WithOpenAIOrganization(o, x => x.SeatPlan(30));
        b.Configuration["DcpPublisher:CliPath"] = b.Configuration["DcpPublisher:DashboardPath"] = "/bin/true";
        using var app = b.Build();
        await b.Eventing.PublishAsync(new BeforeStartEvent(app.Services, app.Services.GetRequiredService<DistributedApplicationModel>()), TestContext.Current.CancellationToken);
        Allocate(ai.Resource.Emulator!, 7300); Allocate(a.Resource.Emulator!.Runner.Resource, 7310); Allocate(o.Resource.Emulator!.Runner.Resource, 7320);
        Assert.Equal("pilot@seat.test", (string?)(await Config(a.Resource.Emulator.Runner.Resource, "ANTHROPIC_EMULATOR_JSON"))["SeatPlan"]!["Seats"]![0]!["Email"]);
        Assert.Equal("copilot@seat.test", (string?)(await Config(o.Resource.Emulator.Runner.Resource, "OPENAI_EMULATOR_JSON"))["SeatPlan"]!["Seats"]![0]!["Email"]);
        var plans = (await Config(ai.Resource.Emulator!))["plans"]!.AsArray();
        Assert.All(plans, p => { Assert.Null(p!["seats"]); Assert.True((bool)p["emulated"]!); });
        Assert.Equal("http://localhost:7310", (string?)plans[0]!["upstream"]);
    }

    [Fact]
    public void Client_templates_use_standard_surfaces_and_literal_telemetry_placeholder()
    {
        var (_, ai) = Platform(); ai.WithAnthropic(a => a.SeatPlan(150)); ai.WithOpenAIOrganization(o => o.SeatPlan(30));
        foreach (var plan in ai.Resource.Plans) PlanClientFiles.WriteTemplates(plan, Path.Combine(_dir, plan.Id), "https://localhost:7301", null);
        var managed = JsonNode.Parse(File.ReadAllText(Path.Combine(_dir, "claude", "managed-settings.json")))!;
        Assert.Equal("https://localhost:7301/anthropic", (string?)managed["env"]!["ANTHROPIC_BASE_URL"]);
        Assert.Equal("https://localhost:7301/otlp", (string?)managed["env"]!["OTEL_EXPORTER_OTLP_ENDPOINT"]);
        Assert.Equal("Authorization=Bearer ${AIP_TELEMETRY_TOKEN}", (string?)managed["env"]!["OTEL_EXPORTER_OTLP_HEADERS"]);
        var config = File.ReadAllText(Path.Combine(_dir, "codex", "config.toml")); var requirements = File.ReadAllText(Path.Combine(_dir, "codex", "requirements.toml"));
        Assert.Contains("chatgpt_base_url = \"https://chatgpt.com/backend-api/\"", config);
        foreach (var text in new[] { config, requirements })
        { Assert.Contains("base_url = \"https://localhost:7301/openai/v1\"", text); Assert.Contains("requires_openai_auth = true", text); Assert.DoesNotContain("/plans/", text); }
        Assert.Contains("[config_server]\nbase_url = \"https://localhost:7301\"", requirements.Replace("\r", ""));
    }

    [Fact]
    public void Invalid_settings_fail_early_and_old_roster_api_is_removed()
    {
        var (b, ai) = Platform();
        Assert.Throws<ArgumentOutOfRangeException>(() => ai.WithAnthropic(a => a.SeatPlan(-1)));
        Assert.Throws<ArgumentException>(() => ai.WithOpenAIOrganization(o => o.SeatPlan(30, s => s.TelemetryToken(b.AddParameter("public")))));
        Assert.DoesNotContain(typeof(SeatPlanBuilder).GetMethods(), m => m.Name is "Seat" or "Project");
        Assert.DoesNotContain(typeof(AnthropicOptions).GetMethods(), m => m.Name == "Plans");
    }
}
