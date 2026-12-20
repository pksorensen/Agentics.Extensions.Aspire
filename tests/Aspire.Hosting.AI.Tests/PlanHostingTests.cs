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
        Directory.CreateDirectory(_dir);
        var project = Path.Combine(_dir, "Emulator.csproj");
        File.WriteAllText(project, "<Project Sdk=\"Microsoft.NET.Sdk.Web\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>");
        var b = DistributedApplication.CreateBuilder(new DistributedApplicationOptions { DisableDashboard = true, ProjectDirectory = _dir });
        b.Configuration["Parameters:ingest"] = Secret;
        var ai = b.AddAIGateway("ai").RunAsEmulator(o => { o.SourceProject = project; o.DataDir = _dir; o.HostPort = 7300; });
        return (b, ai);
    }

    private static void Allocate(IResource r, int port)
    {
        foreach (var e in r.Annotations.OfType<EndpointAnnotation>())
            e.AllocatedEndpoint = new AllocatedEndpoint(e, "localhost", e.Name == "https" ? port + 1 : port);
    }

    private static async Task<JsonNode> Config(IResource r, string key = "AIP_EMULATOR_JSON")
    {
        var env = new Dictionary<string, object>();
        var ctx = new EnvironmentCallbackContext(new DistributedApplicationExecutionContext(DistributedApplicationOperation.Run), r, env);
        foreach (var a in r.Annotations.OfType<EnvironmentCallbackAnnotation>()) await a.Callback(ctx);
        var value = env[key];
        return JsonNode.Parse(value is IValueProvider p ? (await p.GetValueAsync(TestContext.Current.CancellationToken))! : (string)value)!;
    }

    [Theory]
    [InlineData(false, "file")]
    [InlineData(true, "sqlite")]
    public async Task Configuration_contains_plans_storage_hashed_telemetry_and_policy(bool sqlite, string storage)
    {
        var (b, ai) = Platform();
        var token = b.AddParameter("ingest", secret: true);
        ai.WithPlanTelemetry(t => t.Required().Content(TelemetryContent.Reject));
        if (sqlite) ai.WithPlanStorage(PlanStorage.Sqlite);
        ai.WithAnthropic(a => a.Plans(p => p.ClaudeTeam("claude", 150).Seat("pilot@seat.test", "Pilot").TelemetryToken(token)));
        ai.WithOpenAIOrganization(o => o.Plans(p => p.ChatGptBusiness("codex", 30).TelemetryToken(token)
            .Project("demo-a", "https://git.example.test/demo-a").Policy(x => x.SandboxModes("read-only", "workspace-write").ReasoningEffort("medium"))));
        Allocate(ai.Resource.Emulator!, 7300);
        var config = await Config(ai.Resource.Emulator!);
        Assert.Equal(storage, (string?)config["planStorage"]);
        var plans = config["plans"]!.AsArray();
        Assert.Equal(2, plans.Count);
        Assert.Equal("anthropic-seat", (string?)plans[0]!["profile"]);
        Assert.Equal("https://api.anthropic.com", (string?)plans[0]!["upstream"]);
        Assert.Equal("https://chatgpt.com", (string?)plans[1]!["upstream"]);
        Assert.False((bool)plans[0]!["emulated"]!);
        Assert.Equal(150m, (decimal)plans[0]!["pricePerSeat"]!);
        Assert.Equal("pilot@seat.test", (string?)plans[0]!["seats"]![0]!["email"]);
        var telemetry = plans[0]!["telemetry"]!;
        Assert.True((bool)telemetry["required"]!);
        Assert.Equal("reject", (string?)telemetry["content"]);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Secret))), (string?)telemetry["sources"]![0]!["tokenHash"]);
        Assert.Equal("claude-code", (string?)telemetry["sources"]![0]!["profiles"]![0]);
        Assert.Equal("codex", (string?)plans[1]!["telemetry"]!["sources"]![0]!["profiles"]![0]);
        Assert.Equal("medium", (string?)plans[1]!["policy"]!["reasoningEffort"]);
        Assert.Equal("https://localhost:7301", (string?)plans[1]!["policy"]!["telemetryOrigin"]);
        Assert.DoesNotContain(Secret, config.ToJsonString());
        Assert.False(Directory.Exists(Path.Combine(_dir, ".local", "plans")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Presets_seed_emulators_at_start_and_resolve_the_lane_to_the_vendor(bool enterprise)
    {
        var (b, ai) = Platform();
        var a = b.AddAnthropicOrganization("anthropic").RunAsEmulator(e => e.WithDataDir(Path.Combine(_dir, "anthropic")));
        var o = b.AddOpenAIOrganization("openai").RunAsEmulator(e => e.WithDataDir(Path.Combine(_dir, "openai")));
        ai.WithAnthropic(a, x => x.Plans(p => (enterprise ? p.ClaudeEnterprise("claude", 150) : p.ClaudeTeam("claude", 150))
            .Seat("pilot@seat.test", "Pilot", premium: true)));
        ai.WithOpenAIOrganization(o, x => x.Plans(p => (enterprise ? p.ChatGptEnterprise("codex", 30) : p.ChatGptBusiness("codex", 30))
            .Seat("copilot@seat.test", "Copilot")));
        b.Configuration["DcpPublisher:CliPath"] = "/bin/true";
        b.Configuration["DcpPublisher:DashboardPath"] = "/bin/true";
        using var app = b.Build();
        await b.Eventing.PublishAsync(new BeforeStartEvent(app.Services, app.Services.GetRequiredService<DistributedApplicationModel>()), TestContext.Current.CancellationToken);
        var aSeed = (await Config(a.Resource.Emulator!.Runner.Resource, "ANTHROPIC_EMULATOR_JSON"))["SeatPlan"]!;
        var oSeed = (await Config(o.Resource.Emulator!.Runner.Resource, "OPENAI_EMULATOR_JSON"))["SeatPlan"]!;
        Assert.Equal(enterprise ? "enterprise" : "team", (string?)aSeed["PlanType"]);
        Assert.Equal("premium", (string?)aSeed["Seats"]![0]!["SeatTier"]);
        Assert.Equal(enterprise ? "enterprise" : "business", (string?)oSeed["PlanType"]);
        Assert.Equal("copilot@seat.test", (string?)oSeed["Seats"]![0]!["Email"]);
        Allocate(ai.Resource.Emulator!, 7300);
        Allocate(a.Resource.Emulator!.Runner.Resource, 7310);
        Allocate(o.Resource.Emulator!.Runner.Resource, 7320);
        var plans = (await Config(ai.Resource.Emulator!))["plans"]!.AsArray();
        Assert.Equal("http://localhost:7310", (string?)plans[0]!["upstream"]);
        Assert.Equal("http://localhost:7320", (string?)plans[1]!["upstream"]);
        Assert.All(plans, p => Assert.True((bool)p!["emulated"]!));
        Assert.Contains(ai.Resource.Emulator!.Annotations.OfType<WaitAnnotation>(), w => w.Resource == a.Resource.Emulator!.Runner.Resource);
        Assert.Contains(ai.Resource.Emulator.Annotations.OfType<WaitAnnotation>(), w => w.Resource == o.Resource.Emulator!.Runner.Resource);
    }

    [Fact]
    public void Generated_templates_use_lane_urls_and_placeholders_and_copy_only_the_public_ca()
    {
        var (b, ai) = Platform();
        ai.WithAnthropic(a => a.Plans(p => p.ClaudeTeam("claude", 150)));
        ai.WithOpenAIOrganization(o => o.Plans(p => p.ChatGptBusiness("codex", 30)));
        var ca = Path.Combine(_dir, "ca-source.pem");
        File.WriteAllText(ca, "PUBLIC TEST CA");
        foreach (var p in ai.Resource.Plans)
            PlanClientFiles.WriteTemplates(p, Path.Combine(_dir, p.Id), "https://localhost:7301", p.IsClaude ? null : ca);
        var server = JsonNode.Parse(File.ReadAllText(Path.Combine(_dir, "claude", "server-managed-settings.json")))!;
        var managed = JsonNode.Parse(File.ReadAllText(Path.Combine(_dir, "claude", "managed-settings.json")))!;
        Assert.Equal("https://localhost:7301/plans/claude", (string?)server["env"]!["ANTHROPIC_BASE_URL"]);
        Assert.Equal("https://localhost:7301/plans/telemetry", (string?)server["env"]!["OTEL_EXPORTER_OTLP_ENDPOINT"]);
        Assert.Equal("Authorization=Bearer ${AIP_TELEMETRY_TOKEN}", (string?)server["env"]!["OTEL_EXPORTER_OTLP_HEADERS"]);
        Assert.True(JsonNode.DeepEquals(server["env"], managed["env"]));
        Assert.Equal("customEndpoint", (string?)managed["allowedProviders"]![0]);
        Assert.True((bool)managed["forceRemoteSettingsRefresh"]!);
        var req = File.ReadAllText(Path.Combine(_dir, "codex", "requirements.toml"));
        Assert.Contains("name = \"OpenAI\"", req);
        Assert.Contains("requires_openai_auth = true", req);
        Assert.Contains("https://localhost:7301/plans/codex/backend-api/codex", req);
        Assert.Contains("[config_server]\nbase_url = \"https://localhost:7301/plans/codex\"", req.Replace("\r", ""));
        var config = File.ReadAllText(Path.Combine(_dir, "codex", "config.toml"));
        Assert.Contains("chatgpt_base_url = \"https://localhost:7301/plans/codex/backend-api/\"", config);
        Assert.DoesNotContain("[config_server]", config);
        Assert.Contains("Bearer ${AIP_TELEMETRY_TOKEN}", config);
        Assert.Equal("PUBLIC TEST CA", File.ReadAllText(Path.Combine(_dir, "codex", "ca.pem")));
        foreach (var file in Directory.EnumerateFiles(_dir, "*", SearchOption.AllDirectories))
            Assert.DoesNotContain(Secret, File.ReadAllText(file));
        Assert.Contains("/etc/codex", File.ReadAllText(Path.Combine(_dir, "codex", "README.md")));
    }

    [Fact]
    public void Invalid_plan_policy_and_public_ingest_tokens_fail_early()
    {
        var (b, ai) = Platform();
        Assert.Throws<ArgumentException>(() => ai.WithAnthropic(a => a.Plans(p => p.ClaudeTeam("../escape", 150))));
        Assert.Throws<ArgumentException>(() => new PlanPolicyBuilder().SandboxModes("unknown"));
        Assert.Throws<ArgumentException>(() => new PlanPolicyBuilder().ReasoningEffort("unknown"));
        Assert.Throws<ArgumentException>(() => ai.WithOpenAIOrganization(o => o.Plans(p => p.ChatGptBusiness("codex", 30)
            .TelemetryToken(b.AddParameter("public")))));
    }
}
