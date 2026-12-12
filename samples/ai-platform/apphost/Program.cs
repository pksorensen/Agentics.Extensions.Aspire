using Aspire.Hosting.Foundry;
using Aspire.Hosting.MicrosoftTenant;
using Microsoft.Extensions.Configuration;
using System.Reflection;
using System.Text.Json;

// The neutral ai-platform/1 demo. Tangkraft and its people are fictional, and so
// are the account key and every other constant here: none of them is a secret.
//
// Inside the Agentics.Extensions.Aspire checkout the emulators run from source, so what you change
// is what runs. A copy of this folder anywhere else (the way a new demo starts) takes the released
// NuGet packages and runs the emulators from their images on ghcr.io. AGENTICS_KIT_SOURCE points a
// copy at a checkout instead.
var builder = DistributedApplication.CreateBuilder(args);
var ports = builder.Configuration.GetSection("Ports");
int P(string key, int fallback) => ports.GetValue(key, fallback);

var kitSource = Environment.GetEnvironmentVariable("AGENTICS_KIT_SOURCE") is { Length: > 0 } envKit
    ? envKit
    : typeof(Program).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
        .FirstOrDefault(m => m.Key == "AgenticsKitSource")?.Value;
string? Kit(string rel) => kitSource is null ? null : Path.Combine(kitSource, rel);
var scenarios = Path.GetFullPath(Path.Combine(builder.AppHostDirectory, "../scenarios"));

const string Account = "tangkraft-se";
const string AccountKey = "tangkraft-local-account-key";
(string Name, string Model, string Version, string Sku)[] deployments =
[
    ("gpt-5.1", "gpt-5.1", "2025-11-13", "DataZoneStandard"),
    ("gpt-5-mini", "gpt-5-mini", "2025-08-07", "DataZoneStandard"),
    ("gpt-5.1-codex", "gpt-5.1-codex", "2025-11-13", "DataZoneStandard"),
    ("gpt-5.1-global", "gpt-5.1", "2025-11-13", "GlobalStandard"),
];

// The models: a Foundry emulator with one account and its deployments, and the recorded scenarios.
IResourceBuilder<IResourceWithEndpoints> foundry;
if (Kit("src/Foundry.Emulator/Foundry.Emulator.csproj") is { } foundryProject)
{
    var foundrySeed = new FoundrySeed(
        Accounts:
        [
            new FoundryAccountSeed(Account, "00000000-0000-0000-0000-00000000a1a1", "rg-tangkraft-ai", "swedencentral", "AIServices",
                Deployments: [.. deployments.Select(d => new FoundryDeploymentSeed(d.Name, d.Model, d.Version, "OpenAI", d.Sku, 100))],
                Keys: [new FoundryApiKeySeed("key1", AccountKey)]),
        ],
        Behaviour: new FoundryBehaviour(RequireAuth: true, AllowSimKeys: true));
    foundry = builder.AddDotnetProject("foundry", foundryProject, o => o.ExcludeLaunchProfile = true)
        .WithHttpEndpoint(port: P("Foundry", 7381), targetPort: P("Foundry", 7381), name: "http", isProxied: false)
        .WithEnvironment("FOUNDRY_EMULATOR_JSON", JsonSerializer.Serialize(foundrySeed))
        .WithEnvironment("FOUNDRY_SCENARIOS_DIR", scenarios)
        .WithEnvironment("DOTNET_hostBuilder__reloadConfigOnChange", "false")
        .WithHttpHealthCheck("/healthz");
}
else
{
    foundry = builder.AddFoundryEmulator("foundry", o => o.HostPort = P("Foundry", 7381))
        .WithAccount(Account, a =>
        {
            a.SubscriptionId = "00000000-0000-0000-0000-00000000a1a1";
            a.ResourceGroup = "rg-tangkraft-ai";
            foreach (var d in deployments) a.WithDeployment(d.Name, d.Model, d.Version, d.Sku);
            a.WithKeys(AccountKey);
        })
        .WithScenarios(scenarios);
}

// Sign-in: the Microsoft tenant (Entra) emulator. People are tenant users; the Platform.Admin app
// role makes an admin.
const string TenantId = "7a4c0000-0000-4000-8000-0000000000a1";   // fictional
var tenant = builder.AddMicrosoftTenant("tangkraft.test", TenantId, o =>
        {
            o.HostPort = P("Tenant", 7365);
            o.AllowUnknownUsers = false;
            if (kitSource is not null) o.DockerfileContext = kitSource;   // built from the checkout
        }, name: "tangkraft-id")
    .AddUser("mikkel.lund@tangkraft.test", "Mikkel Lund", "Developer", [])
    .AddUser("anders.berg@tangkraft.test", "Anders Berg", "Platform owner", ["Platform.Admin"])
    // Tangkraft.Service is the app role the tool catalog's service-team group is mapped to.
    .AddUser("sara.holt@tangkraft.test", "Sara Holt", "Service technician", ["Tangkraft.Service"])
    .AddUser("nina.vest@tangkraft.test", "Nina Vest", "Product manager", [])
    .WithCompanyBranding(b =>
    {
        b.Logo = "branding/tangkraft-wordmark.svg";   // drawn for the demo
        b.AccentColor = "#0f5c4d";
        b.BackgroundColor = "#eef5f2";
        b.BackgroundImage = "branding/background.svg";
        b.SignInText = "Fictional demo company. Pick a person to sign in as.";
    })
    .WithEnvironment("DOTNET_hostBuilder__reloadConfigOnChange", "false");

// The platform: the ai-platform/1 emulator in front of Foundry.
var ai = builder.AddAIGateway("ai")
    .RunAsEmulator(o =>
    {
        o.HostPort = P("Platform", 7300);
        o.Name = "Tangkraft AI";
        o.Operator = "Tangkraft IT";
        o.PageNote = "Fictional demo: every person, project, key and figure here is invented.";
        o.SourceProject = Kit("src/AIPlatform.Emulator/AIPlatform.Emulator.csproj");
    })
    .WithFoundry(foundry.GetEndpoint("http"), Account, AccountKey, m => m
        .Model("chat-eu", "gpt-5.1", "gpt-5.1", ["SE"])
        .Model("chat-small-eu", "gpt-5-mini", "gpt-5-mini", ["SE"])
        .Model("code-eu", "gpt-5.1-codex", "gpt-5.1-codex", ["SE"])
        .Model("chat-global", "gpt-5.1-global", "gpt-5.1", ["global"])
        .Default("chat", "chat-eu").Default("chat-small", "chat-small-eu").Default("code", "code-eu"))
    .WithSignIn(tenant, o => o.DisplayName = "Tangkraft sign-in")
    // The portal's MCP cards (choose_project, show_pipeline) in Tangkraft green, served at /x/agentics/mcp.
    .WithMcp(o => o.CardTheme = new AIMcpCardTheme
    {
        CssVars = new Dictionary<string, string> { ["--accent"] = "#0f5c4d", ["--accent-soft"] = "#d9ece6" },
        Dark = new Dictionary<string, string> { ["--accent"] = "#7fd1b9", ["--accent-soft"] = "#14302a" },
        Mark = new AIMcpCardMark("#0f5c4d", "#ffffff"),
    });

#if AGENTICS_TOOLGATE
// The tool catalog (ai-platform/1 Draft 2): the toolgate reference implementation behind the platform,
// two fictional MCP servers as connectors, a group mapped to the Tangkraft.Service app role, and a
// grant. Tools reach agents at {platform}/mcp with a key or a person token. Only when the toolgate
// source is next to this checkout (see apphost.csproj); without it the platform has no tool catalog.
var toolgateSource = typeof(Program).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
    .First(m => m.Key == "AgenticsToolgateSource").Value!;
var toolConnectors = builder.AddToolgateSampleConnectors("tool-connectors", o =>
{
    o.SourceProject = Path.Combine(toolgateSource, "src/Toolgate.SampleConnectors/Toolgate.SampleConnectors.csproj");
    o.HostPort = P("ToolConnectors", 7395);
});
var tools = builder.AddToolgate("tools")
    .RunAsEmulator(o =>
    {
        o.SourceProject = Path.Combine(toolgateSource, "src/Toolgate/Toolgate.csproj");
        o.HostPort = P("Toolgate", 7394);
        o.ServerName = "tangkraft-tools";
    })
    .WithMcpConnector("field-service", toolConnectors, "/field-service/mcp", c => c
        .DisplayName("Field service").Description("Installed base, machines and service orders.")
        .Owner("anders.berg@tangkraft.test")
        .AllTools()
        .Tool("create_service_order", ToolPolicy.Ask))     // held until someone approves the exact call
    .WithMcpConnector("manuals", toolConnectors, "/manuals/mcp", c => c
        .DisplayName("Manuals").Description("Service manuals and spare parts.")
        .AllTools())
    .WithGroup("service-team", g => g
        .DisplayName("Service team")
        .Owner("anders.berg@tangkraft.test")
        .Claim("roles", "Tangkraft.Service"))
    .Grant("service-team", "field-service")
    .Grant("service-team", "manuals");
ai.WithToolgate(tools, o => o.ReconcileAs = "anders.berg@tangkraft.test");

// A project to call the tools from: Sara (via her role) and Mikkel (no role) are members, so a
// developer key of each shows what the group decides. Also what the conformance run uses.
ai.WithSeedProject("service-desk", "Service desk", p => p
    .Owner("anders.berg@tangkraft.test").Member("sara.holt@tangkraft.test").Member("mikkel.lund@tangkraft.test")
    .App("assistant", "Assistant", r => r.Role("chat")));
#endif

// The Home portal is the first consumer: it waits for its own registration in project "home".
var mode = builder.Configuration["HomePortal:Mode"] ?? "ready";   // ready | codex
// In codex mode the portal is served from the folder Codex writes into. Create it up front, so
// home-dev.sh can wait for package.json instead of failing on a folder that does not exist yet.
var homeDir = ".";
if (mode == "codex")
{
    homeDir = Path.Combine(builder.AppHostDirectory, ".local/home-built");
    Directory.CreateDirectory(homeDir);
}
var home = builder.AddExecutable("home", "bash", "../home-portal", "scripts/home-dev.sh", homeDir)
    .WithHttpEndpoint(port: P("Portal", 7373), name: "http", isProxied: false, env: "PORT")
    .WithAIPlatform(ai, "home", r => r.Role("chat"));
ai.WithPortal(home);

builder.Build().Run();
