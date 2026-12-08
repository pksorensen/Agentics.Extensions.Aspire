# Agentics.Extensions.Aspire.Fabric

A Microsoft Fabric / Power BI workspace and its semantic models as Aspire resources. Under
`aspire start`, `.RunAsEmulator()` serves them from a local **Fabric emulator**: the Power BI REST
API (`executeQueries` with DAX, push rows), the Fabric REST API (workspaces, items,
`getDefinition`), an MCP server at `/mcp`, and a web portal laid out like the Power BI service.
Under `aspire publish` the same calls hand your app `api.powerbi.com` and the real ids as
parameters.

```csharp
var tenant = builder.AddMicrosoftTenant("tangkraft.test", tenantId)
    .AddUser("mikkel.lund@tangkraft.test", "Mikkel Lund", "Head of finance", []);
var kpiIdentity = tenant.AddManagedIdentity("kpi", clientId, objectId);

var fabric = builder.AddFabric("fabric")
    .RunAsEmulator(o => { o.HostPort = 7480; o.DataDir = ".local/fabric"; })
    .WithTenant(tenant);

var sales = fabric.AddWorkspace("Sales Analytics")
    .WithMember("mikkel.lund@tangkraft.test", FabricRoles.Admin)
    .WithMember(kpiIdentity, FabricRoles.Viewer)
    .AddSemanticModel("sales", "models/sales.pbip")   // .pbip, *.SemanticModel, model.bim or .pbit
    .WithSeedData("models/sales-data")                // optional: {Table}.csv
    .WithGeneratedRows(5000);                         // deterministic, fictional rows for the rest

builder.AddProject<Projects.Kpi>("kpi")
    .WithReference(sales)                             // POWERBI_API_URL, _WORKSPACE_ID, _DATASET_ID, _SCOPE
    .WithManagedIdentity(tenant, kpiIdentity);
```

- **Models**: `.pbit` and `.pbip` (TMDL or `model.bim`) are read; `.pbix` is refused with the way
  to save it as `.pbit`/`.pbip`. The model's definition is read, not its data.
- **Data**: CSV per table, deterministic generation (same seed, same rows), and the push-rows API.
  Kept in `DataDir` across restarts until the model or its seed changes.
- **Auth**: with `.WithTenant(tenant)`, Power BI-audience bearer tokens from the tenant emulator
  (people, client credentials, managed identities) and workspace roles Admin / Member /
  Contributor / Viewer: 401 without a token, 403 without a role. Without a tenant it is open.
- **DAX**: a subset with real filter context. What it cannot evaluate is refused with an error in
  Power BI's shape, never answered wrongly. The full list is in
  [docs/specs/fabric-emulator.md](../../docs/specs/fabric-emulator.md).
- **Emulator**: built from source with `o.SourceProject`, from a Dockerfile, or pulled as
  `ghcr.io/pksorensen/fabric-emulator:{package version}`.

The [`samples/fabric`](../../samples/fabric/apphost/) AppHost runs all of it with a fictional
group, Tangkraft, and a KPI app that reads the model with its managed identity.
