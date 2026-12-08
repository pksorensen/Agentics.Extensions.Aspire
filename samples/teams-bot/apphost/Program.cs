using Microsoft.Extensions.Configuration;
using System.Reflection;

// The Teams emulator sample. Everything is invented: Tangkraft, its people, the bot.
//
//   tangkraft-id   the Microsoft tenant emulator: who you can sign in as              :7465
//   helper-bot     AddTeamsBot(...) from teams/teams-app.json, run as the emulator     :7476
//   helper         the bot itself, plain Node (../bot/bot.mjs)                         :7477
//
//   aspire start --apphost samples/teams-bot/apphost/apphost.csproj   (from the repository root)
//
// Open http://localhost:7476, sign in as Mikkel Lund, chat with Tangkraft Helper.
var builder = DistributedApplication.CreateBuilder(args);
var ports = builder.Configuration.GetSection("Ports");
int P(string key, int fallback) => ports.GetValue(key, fallback);

var kitSource = Environment.GetEnvironmentVariable("AGENTICS_KIT_SOURCE") is { Length: > 0 } envKit
    ? envKit
    : typeof(Program).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
        .FirstOrDefault(m => m.Key == "AgenticsKitSource")?.Value;

const string TenantId = "7a3f0c55-2b1e-4d8a-9c6f-0e1d2c3b4a59";
var tenant = builder.AddMicrosoftTenant("tangkraft.test", TenantId, o =>
        {
            o.HostPort = P("Tenant", 7465);
            o.AllowUnknownUsers = false;
            if (kitSource is not null) o.DockerfileContext = kitSource;   // built from the checkout
        }, name: "tangkraft-id")
    .AddUser("mikkel.lund@tangkraft.test", "Mikkel Lund", "Developer", [])
    .AddUser("anders.berg@tangkraft.test", "Anders Berg", "Platform owner", []);

// The same call that provisions an Azure Bot on `aspire deploy` runs the Teams emulator under
// `aspire start`: RunAsEmulator does nothing in publish mode.
var bot = builder.AddTeamsBot("helper-bot", "teams/teams-app.json")
    .RunAsEmulator(o =>
    {
        o.HostPort = P("Teams", 7476);
        if (kitSource is not null) o.SourceProject = Path.Combine(kitSource, "src/Teams.Emulator/Teams.Emulator.csproj");
    })
    .WithTenant(tenant);

var helper = builder.AddExecutable("helper", "node", Path.Combine(builder.AppHostDirectory, "..", "bot"), "bot.mjs")
    .WithHttpEndpoint(port: P("Bot", 7477), name: "http", env: "PORT", isProxied: false)
    .WithTeamsBot(bot);

bot.WithEmulatorMessagingEndpoint(helper.GetEndpoint("http"), "/api/messages");

builder.Build().Run();
