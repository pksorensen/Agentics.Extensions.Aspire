using Aspire.Hosting.Foundry;
using Aspire.Hosting.MicrosoftTenant;
using Microsoft.Extensions.Configuration;
using System.Text.Json;

// The neutral ai-platform/1 demo. Tangkraft, Mikkel Lund and Anders Berg are fictional, and so
// are the account key and every other constant here: none of them is a secret.
var builder = DistributedApplication.CreateBuilder(args);
var ports = builder.Configuration.GetSection("Ports");
int P(string key, int fallback) => ports.GetValue(key, fallback);

const string Account = "tangkraft-se";
const string AccountKey = "tangkraft-local-account-key";

// Foundry emulator from source (fast; no image build). Its seed is the package's own record.
var foundrySeed = new FoundrySeed(
    Accounts:
    [
        new FoundryAccountSeed(Account, "00000000-0000-0000-0000-00000000a1a1", "rg-tangkraft-ai", "swedencentral", "AIServices",
            Deployments:
            [
                new FoundryDeploymentSeed("gpt-5.1", "gpt-5.1", "2025-11-13", "OpenAI", "DataZoneStandard", 100),
                new FoundryDeploymentSeed("gpt-5-mini", "gpt-5-mini", "2025-08-07", "OpenAI", "DataZoneStandard", 100),
                new FoundryDeploymentSeed("gpt-5.1-codex", "gpt-5.1-codex", "2025-11-13", "OpenAI", "DataZoneStandard", 100),
                new FoundryDeploymentSeed("gpt-5.1-global", "gpt-5.1", "2025-11-13", "OpenAI", "GlobalStandard", 100),
            ],
            Keys: [new FoundryApiKeySeed("key1", AccountKey)]),
    ],
    Behaviour: new FoundryBehaviour(RequireAuth: true, AllowSimKeys: true));

var foundry = builder.AddDotnetProject("foundry", "../../../src/Foundry.Emulator/Foundry.Emulator.csproj", o => o.ExcludeLaunchProfile = true)
    .WithHttpEndpoint(port: P("Foundry", 7381), targetPort: P("Foundry", 7381), name: "http", isProxied: false)
    .WithEnvironment("FOUNDRY_EMULATOR_JSON", JsonSerializer.Serialize(foundrySeed))
    .WithEnvironment("FOUNDRY_SCENARIOS_DIR", Path.GetFullPath(Path.Combine(builder.AppHostDirectory, "../scenarios")))
    .WithEnvironment("DOTNET_hostBuilder__reloadConfigOnChange", "false")
    .WithHttpHealthCheck("/healthz");

// Sign-in: the Microsoft tenant (Entra) emulator, built from this checkout so it matches the
// platform. People are tenant users; the Platform.Admin app role makes an admin.
const string TenantId = "7a4c0000-0000-4000-8000-0000000000a1";   // fictional
var tenant = builder.AddMicrosoftTenant("tangkraft.test", TenantId, o =>
        {
            o.HostPort = P("Tenant", 7365);
            o.AllowUnknownUsers = false;
            o.DockerfileContext = Path.GetFullPath(Path.Combine(builder.AppHostDirectory, "../../.."));
        }, name: "tangkraft-id")
    .AddUser("mikkel.lund@tangkraft.test", "Mikkel Lund", "Developer", [])
    .AddUser("anders.berg@tangkraft.test", "Anders Berg", "Platform owner", ["Platform.Admin"])
    .WithCompanyBranding(b =>
    {
        b.Logo = "branding/tangkraft-wordmark.svg";   // drawn for the demo
        b.AccentColor = "#0f5c4d";
        b.BackgroundColor = "#eef5f2";
        b.BackgroundImage = "branding/background.svg";
        b.SignInText = "Fictional demo company. Pick a person to sign in as.";
    })
    .WithEnvironment("DOTNET_hostBuilder__reloadConfigOnChange", "false");

// The platform: the ai-platform/1 emulator, from source, in front of Foundry.
var ai = builder.AddAIGateway("ai")
    .RunAsEmulator(o =>
    {
        o.HostPort = P("Platform", 7300);
        o.Name = "Tangkraft AI";
        o.Operator = "Tangkraft IT";
        o.PageNote = "Fictional demo: every person, project, key and figure here is invented.";
        o.SourceProject = "../../../src/AIPlatform.Emulator/AIPlatform.Emulator.csproj";
    })
    .WithFoundry(foundry.GetEndpoint("http"), Account, AccountKey, m => m
        .Model("chat-eu", "gpt-5.1", "gpt-5.1", ["SE"])
        .Model("chat-small-eu", "gpt-5-mini", "gpt-5-mini", ["SE"])
        .Model("code-eu", "gpt-5.1-codex", "gpt-5.1-codex", ["SE"])
        .Model("chat-global", "gpt-5.1-global", "gpt-5.1", ["global"])
        .Default("chat", "chat-eu").Default("chat-small", "chat-small-eu").Default("code", "code-eu"))
    .WithSignIn(tenant, o => o.DisplayName = "Tangkraft sign-in");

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
