# Fabric / Power BI emulator

Status: **draft, in progress** on branch `fabric-emulator`. Kept current as the work lands.

A local stand-in for Microsoft Fabric and the Power BI service, in the same idiom as the
Foundry and Teams emulators: a real resource in the AppHost, and `.RunAsEmulator()` under
`aspire start`. It exists for customer demos and for building against a semantic model
without a capacity, a tenant or a licence.

It does three things:

1. Shows a web surface laid out like the Power BI service / Fabric portal: workspaces,
   items, a semantic model with its diagram, data and a DAX query view.
2. Answers the Power BI REST API (`executeQueries` with DAX) and the Fabric REST API in
   Microsoft's own JSON and error shapes, so a client written against the real service
   runs unchanged.
3. Gives a coding agent something real to vibecode a Fabric-style app against (see
   [Fabric apps](#fabric-apps)).

Everything in the kit is public: fictional names and data only (Tangkraft A/S).

## Projects

| Path | What |
| --- | --- |
| `src/Aspire.Hosting.Fabric` | Hosting package `Agentics.Extensions.Aspire.Fabric`. Models the resources only; no emulator code, no storage dependency. |
| `src/Fabric.Emulator` | The emulator: a plain ASP.NET Core app with `wwwroot`. Image `ghcr.io/pksorensen/fabric-emulator`, tagged with the package version. Neither project references the other (the Teams split). |
| `tests/Fabric.Emulator.Tests` | Parsing, DAX, push rows, auth, hosting annotations. In-process (`TestServer`), no Docker. |
| `samples/fabric` | Tenant + emulator + a fictional sales model + a small KPI web app. |

## Hosting API

```csharp
var tenant = builder.AddMicrosoftTenant("tangkraft.test", tenantId, o => o.HostPort = 7465)
    .AddUser("mikkel.lund@tangkraft.test", "Mikkel Lund", "Analyst", []);

var fabric = builder.AddFabric("fabric")
    .RunAsEmulator(o => { o.HostPort = 7480; o.DataDir = ".local/fabric"; })
    .WithTenant(tenant);

var workspace = fabric.AddWorkspace("Sales Analytics")
    .WithMember("mikkel.lund@tangkraft.test", FabricWorkspaceRole.Admin);

var sales = workspace.AddSemanticModel("sales", "models/sales.pbip")   // .pbip, *.SemanticModel folder, model.bim or .pbit
    .WithSeedData("models/sales-data")                                 // optional CSV per table
    .WithGeneratedRows(5000);                                          // rows for fact tables without a CSV

builder.AddProject<Projects.Api>("api")
    .WithManagedIdentity(tenant, apiIdentity)
    .WithReference(sales);
workspace.WithMember(apiIdentity, FabricWorkspaceRole.Viewer);
```

`WithReference(sales)` gives the app the variables a Power BI client needs:

| Variable | Emulator | Deployed |
| --- | --- | --- |
| `POWERBI_API_URL` | `{emulator}/v1.0/myorg` | `https://api.powerbi.com/v1.0/myorg` |
| `POWERBI_WORKSPACE_ID` | stable id derived from the workspace name | parameter `{model}-workspace-id` |
| `POWERBI_DATASET_ID` | stable id derived from workspace + model name | parameter `{model}-dataset-id` |
| `POWERBI_SCOPE` | `https://analysis.windows.net/powerbi/api/.default` | same |
| `FABRIC_API_URL` | `{emulator}/v1` | `https://api.fabric.microsoft.com/v1` |

A prefix can be given (`WithReference(sales, "SALES")` → `SALES_API_URL` …). The deployed ids
are parameters created only under publish, so `aspire start` never shows a "value missing"
parameter. The emulator exists only in run mode (`ExcludeFromManifest`).

## Auth

- Bearer tokens from the tenant emulator, validated against the tenant's JWKS (RS256,
  signature, `exp`/`nbf`, audience). `iss` is not compared strictly: the tenant derives it from
  the request host, so a token minted via `localhost` carries a different issuer from the one a
  container would see.
- Accepted audiences: `https://analysis.windows.net/powerbi/api` (and the Power BI Service app
  id `00000009-0000-0000-c000-000000000000`) and `https://api.fabric.microsoft.com`.
- `WithTenant` registers both as APIs in the tenant with `appIdUriAudience: true` and
  `assignmentRequired: false` — a kit change in `Aspire.Hosting.MicrosoftTenant` that lets
  first-party URIs be audiences for client credentials, managed identity and user code flow.
- Workspace roles Admin / Member / Contributor / Viewer, seeded with `WithMember` (a person by
  email, a managed identity, or an app registration by client id). The caller is matched by
  `oid`, `preferred_username` or `appid`.
  - No token → 401. Valid token, not a member of the workspace → 403 on that workspace's
    resources, and the workspace is absent from `GET groups`.
  - Viewer can read and query; pushing rows, uploading and filling data need Contributor or above.
- The web UI signs people in through the tenant (OIDC code flow, confidential client, cookie
  session) and applies the same roles. Without a tenant everything is open and the UI asks for
  a name, like the Teams emulator.

## REST surface (v1)

Power BI (`/v1.0/myorg/...`), with `groups/{groupId}/` and the "My workspace" form where it makes sense:

- `GET groups`, `GET groups/{id}/datasets`, `GET datasets/{id}`, `GET datasets/{id}/tables`
- `POST datasets/{id}/executeQueries` — DAX subset below
- `POST datasets/{id}/tables/{table}/rows`, `DELETE datasets/{id}/tables/{table}/rows`
- `GET/POST datasets/{id}/refreshes` — stub: records a completed refresh

Fabric (`/v1/...`):

- `GET workspaces`, `GET workspaces/{id}`, `GET workspaces/{id}/items`
- `GET workspaces/{id}/semanticModels`, `GET .../semanticModels/{id}`
- `POST .../semanticModels/{id}/getDefinition` — TMDL parts, written by the emulator even for a
  model loaded from `.pbit` or `model.bim`

Emulator control (`/_emulator/...`, same auth rules): upload a model, fill data (generate / CSV),
reset a model to its seed.

Error shapes follow Microsoft's: Power BI `{"error":{"code":"…","message":"…"}}`, Fabric
`{"requestId","errorCode","message"}`. Exact shapes: see [research](#research-notes).

## DAX subset (v1)

Evaluated by an in-process interpreter over in-memory columns with real filter context. It does
not translate to SQL; that is where blank and filter-context semantics go wrong.

Supported:

- Query: `DEFINE MEASURE T[Name] = …`, `DEFINE VAR`, one or more `EVALUATE`, `ORDER BY … ASC|DESC`
- Tables: a table reference, `FILTER`, `CALCULATETABLE`, `SUMMARIZECOLUMNS` (across relationships,
  dropping rows where every expression is blank), `TOPN`, `ALL`, `VALUES`, `DISTINCT`, `ROW`,
  `ADDCOLUMNS`, `SELECTCOLUMNS`, `{ … }` table constructors
- Scalars: `SUM`, `AVERAGE`, `MIN`, `MAX`, `COUNT`, `COUNTROWS`, `DISTINCTCOUNT`, `SUMX`,
  `AVERAGEX`, `MINX`, `MAXX`, `COUNTX`, `DIVIDE`, `CALCULATE`, `IF`, `SWITCH`, `AND`, `OR`, `NOT`,
  `ISBLANK`, `BLANK`, `SELECTEDVALUE`, `HASONEVALUE`, `RELATED`, `ROUND`, `ABS`, `YEAR`, `MONTH`,
  `DAY`, `DATE`, `TRUE`, `FALSE`, `VAR … RETURN`, arithmetic, comparison, `&&`, `||`, `&`, `IN`
- `CALCULATE` filters: a boolean over one column (replaces that column's filter), a table
  (`FILTER(…)`, `VALUES`, `ALL`), and `ALL`/`REMOVEFILTERS` as modifiers
- Measures may reference measures; a measure in a row context gets context transition
- Relationships: many-to-one, single direction — filters flow from the one side to the many side
- `BLANK` semantics: `DIVIDE` by zero or blank → blank; `+`/`-` treat blank as 0 unless both are
  blank; `SUMMARIZECOLUMNS` drops all-blank rows

Not supported (an error naming the function and listing what is supported, in Power BI's
error shape — never a silent wrong answer): time intelligence (`DATESYTD`, `SAMEPERIODLASTYEAR`
…), `SUMMARIZE`, `TREATAS`, `USERELATIONSHIP`, `CROSSFILTER`, bidirectional filters,
calculated columns and calculated tables (their columns are empty), `FORMAT`, many-to-many.

## Models and data

- **`.pbit`** (File → Export → Power BI template): a zip whose `DataModelSchema` entry is TMSL
  JSON in UTF-16 LE, with or without a BOM. Tables, typed columns, measures, relationships.
- **`.pbip`** (Power BI Project): the `.pbip` pointer file, or the `*.SemanticModel` folder beside
  it, holding TMDL (`definition/`) or `model.bim`. Zipped for upload.
- **`.pbix`**: model and data are compressed (VertiPaq / XPress9) and are not read in v1. The UI
  says so and explains how to save as `.pbit` or `.pbip`.

Filling data:

- Deterministic generation from column name and type, with a fixed seed: dates in a fixed range
  (anchored to the seed, not to today), amounts, countries DK/ES/MX, fictional customer and
  product names. Relationships hold: every foreign key exists on the one side.
- CSV per table (`{Table}.csv`, header = column names, invariant culture).
- The push-rows API.
- All of it through `/_emulator` as well, so scripts and the AppHost can seed.

Persistence (`DataDir`, default `.local/fabric/{name}` beside the AppHost): one folder per
dataset with the model and its rows. **What wins on restart:** each seeded model is stored with a
fingerprint of its source files, CSVs, row count and seed. Same fingerprint → the persisted copy
is loaded, pushed rows included. Changed fingerprint → the model is re-imported and regenerated
(logged), so a stale `.local/fabric` with an old schema cannot survive a model change. Models
uploaded in the UI have no seed and are kept as they are. `POST /_emulator/models/{id}/reset`
returns a model to its seed.

## Web UI

Laid out like the Power BI service so it is recognisable, under its own name and with no
Microsoft logos:

- Left navigation: Home, Workspaces; a workspace lists its items (semantic models, apps).
- Semantic model: a diagram (tables, columns, measures, relationships with 1 / * ends); a data
  preview per table; a DAX query view with a result grid; "Upload model" and "Fill data" (rows,
  seed, CSV).
- Sign-in as tenant people, like the Teams emulator.

## MCP

`/mcp`, streamable HTTP without sessions, same bearer auth. Tool names mirror Microsoft's own
Power BI MCP servers — see [research](#research-notes).

## Fabric apps

_Research pending — filled in from the research note before anything is built._

## Research notes

_Pending._

## Open points

- Fabric apps: what Poul means, decided with him before the app-hosting item is built.
