using Microsoft.Extensions.Configuration;
using System.Reflection;

// The Fabric emulator sample. Everything is invented: Tangkraft, its people, its sales.
//
//   tangkraft-id      the Microsoft tenant emulator: who you can sign in as                 :7481
//   fabric            AddFabric(...), run as the emulator: portal, Power BI + Fabric REST,
//                     DAX, MCP at /mcp                                                       :7480
//   kpi               a small KPI page that asks the sales model with DAX (../kpi)           :7482
//
//   aspire start --apphost samples/fabric/apphost/apphost.csproj   (from the repository root)
//
// Open http://localhost:7480 and sign in as Mikkel Lund (Admin) or Anders Berg (Viewer); Sofie
// Krogh is in the tenant but not in the workspace. Open http://localhost:7482 for the KPI app.
var builder = DistributedApplication.CreateBuilder(args);
var ports = builder.Configuration.GetSection("Ports");
int P(string key, int fallback) => ports.GetValue(key, fallback);

var kitSource = Environment.GetEnvironmentVariable("AGENTICS_KIT_SOURCE") is { Length: > 0 } envKit
    ? envKit
    : typeof(Program).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
        .FirstOrDefault(m => m.Key == "AgenticsKitSource")?.Value;

const string TenantId = "4c7d2e91-6a3b-4f08-8d15-2b9e0c4a7f63";
var tenant = builder.AddMicrosoftTenant("tangkraft.test", TenantId, o =>
        {
            o.HostPort = P("Tenant", 7481);
            o.AllowUnknownUsers = false;
            if (kitSource is not null) o.DockerfileContext = kitSource;   // built from the checkout
        }, name: "tangkraft-id")
    .AddUser("mikkel.lund@tangkraft.test", "Mikkel Lund", "Head of finance", [])
    .AddUser("anders.berg@tangkraft.test", "Anders Berg", "Sales manager", [])
    .AddUser("sofie.krogh@tangkraft.test", "Sofie Krogh", "Service technician", []);

// The KPI app's identity: under `aspire start` the tenant emulator hands it tokens.
var kpiIdentity = tenant.AddManagedIdentity("kpi", "9e41b6d2-3c5a-4e7f-8b20-61d4a3c9f0e8", "2f8c0a75-d4e1-4b39-a6c2-7e5b1d9f3a04");

// The same calls name the real workspace and model under `aspire publish`: RunAsEmulator does
// nothing there, and the app gets api.powerbi.com with the ids as parameters.
var fabric = builder.AddFabric("fabric")
    .RunAsEmulator(o =>
    {
        o.HostPort = P("Fabric", 7480);
        o.DataDir = ".local/fabric";
        if (kitSource is not null) o.SourceProject = Path.Combine(kitSource, "src/Fabric.Emulator/Fabric.Emulator.csproj");
    })
    .WithTenant(tenant);

var sales = fabric.AddWorkspace("Sales Analytics")
    .WithDescription("Group sales across Denmark, Spain and Mexico.")
    .WithMember("mikkel.lund@tangkraft.test", FabricRoles.Admin)
    .WithMember("anders.berg@tangkraft.test", FabricRoles.Viewer)
    .WithMember(kpiIdentity, FabricRoles.Viewer)
    .AddSemanticModel("sales", "models/sales.pbip", displayName: "Sales")
    .WithSeedData("models/sales-data")        // the three companies, exactly as written
    .WithGeneratedRows(5000);                 // everything else: deterministic, fictional

builder.AddExecutable("kpi", "node", Path.Combine(builder.AppHostDirectory, "..", "kpi"), "kpi.mjs")
    .WithHttpEndpoint(port: P("Kpi", 7482), name: "http", env: "PORT", isProxied: false)
    .WithReference(sales)
    .WithManagedIdentity(tenant, kpiIdentity);

builder.Build().Run();
