# Fabric / Power BI emulator

Status: **v1 built** on branch `fabric-emulator` (2026-12-08), not released. Fabric apps are an open point, see below.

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
var tenant = builder.AddMicrosoftTenant("tangkraft.test", tenantId, o => o.HostPort = 7481)
    .AddUser("mikkel.lund@tangkraft.test", "Mikkel Lund", "Head of finance", []);
var apiIdentity = tenant.AddManagedIdentity("api", clientId, objectId);

var fabric = builder.AddFabric("fabric")
    .RunAsEmulator(o => { o.HostPort = 7480; o.DataDir = ".local/fabric"; })
    .WithTenant(tenant);

var workspace = fabric.AddWorkspace("Sales Analytics")
    .WithMember("mikkel.lund@tangkraft.test", FabricRoles.Admin)
    .WithMember(apiIdentity, FabricRoles.Viewer);

var sales = workspace.AddSemanticModel("sales", "models/sales.pbip")   // .pbip, *.SemanticModel folder, model.bim or .pbit
    .WithSeedData("models/sales-data")                                 // optional CSV per table
    .WithGeneratedRows(5000);                                          // rows for fact tables without a CSV

builder.AddProject<Projects.Api>("api")
    .WithManagedIdentity(tenant, apiIdentity)
    .WithReference(sales);
```

`WithReference(sales)` gives the app the variables a Power BI client needs:

| Variable | Emulator | Deployed |
| --- | --- | --- |
| `POWERBI_API_URL` | `{emulator}/v1.0/myorg` | `https://api.powerbi.com/v1.0/myorg` |
| `POWERBI_WORKSPACE_ID` | stable id derived from the workspace name | parameter `{workspace}-id` |
| `POWERBI_DATASET_ID` | stable id derived from workspace + model name | parameter `{model}-dataset-id` |
| `POWERBI_SCOPE` | `https://analysis.windows.net/powerbi/api/.default` | same |
| `POWERBI_EMULATOR` | `true` | absent |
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
- The caller is matched to an app member by client id only when the token is an app token
  (`idtyp=app`, client credentials or managed identity): a person's delegated token carries the
  client's `appid` too, and must not inherit the app's role.
- Two addresses for the tenant. `FABRIC_EMULATOR_TENANT_AUTHORITY` is the browser's (redirects,
  MCP metadata); `FABRIC_EMULATOR_TENANT_BACKCHANNEL` is the emulator's own (keys, code exchange).
  They differ only in a container, where the hosting points the back channel at the tenant's
  endpoint on Aspire's container network.
- The web UI signs people in through the tenant (OIDC code flow, confidential client, cookie
  session) and applies the same roles. Without a tenant everything is open: every caller is Admin.

## REST surface (v1)

Power BI (`/v1.0/myorg/...`), with `groups/{groupId}/` and the "My workspace" form where it makes sense:

- `GET groups`, `GET groups/{id}/datasets`, `GET datasets/{id}`, `GET datasets/{id}/tables`
- `POST datasets/{id}/executeQueries` — DAX subset below
- `POST datasets/{id}/tables/{table}/rows`, `DELETE datasets/{id}/tables/{table}/rows`
- `GET/POST datasets/{id}/refreshes` — stub: records a completed refresh
- Not served: `executeDaxQueries` (Apache Arrow), see [Fabric apps](#fabric-apps).

Fabric (`/v1/...`):

- `GET workspaces`, `GET workspaces/{id}`, `GET workspaces/{id}/items`
- `GET workspaces/{id}/semanticModels`, `GET .../semanticModels/{id}`
- `POST .../semanticModels/{id}/getDefinition` — TMDL parts, written by the emulator even for a
  model loaded from `.pbit` or `model.bim`

What the API writes besides models (kept in `state.json` in the data directory, so it survives a restart):

- `POST /v1/workspaces` (`displayName`, `description`; the caller becomes Admin, a name is unique → 409
  `WorkspaceNameAlreadyExists`), `DELETE /v1/workspaces/{id}` (Admin)
- `POST/PATCH/DELETE /v1/workspaces/{id}/roleAssignments[/{id}]` (Member or Admin). `principal.id` may be an
  object id or a sign-in name. A `Group` is listed but has no members here, so it grants nobody access.
- `POST/PATCH/DELETE /v1/workspaces/{id}/items[/{id}]` for any type but `SemanticModel`, answered at once (201,
  not a long-running operation). A Fabric app is type `AppBackend`. `properties` is the emulator's own: an app
  may carry `url`, `stage`, `connectors` and the deployment fields there, and the portal links the app to its
  `url`, or to `/apps/{id}/` when it has none. See [Hosted Fabric apps](#hosted-fabric-apps).
- `PUT /v1/workspaces/{id}/items/{id}/content` (the emulator's own): deploys an `AppBackend`'s built files.
  See [Hosted Fabric apps](#hosted-fabric-apps).
- Power BI dataset users: `GET/POST/PUT .../datasets/{id}/users` (`identifier`, `principalType`,
  `datasetUserAccessRight`; `None` removes). A permission on the model (`Read`, `ReadExplore` = Build, …) lets
  someone read and query that model without a role in its workspace — the way a governed model is shared with
  a project instead of copied into it. It shows under **Manage permissions** on the model and under **Shared
  with you** on Home.

Emulator control (`/_emulator/...`, same auth rules): upload a model, fill data (generate / CSV),
reset a model to its seed.

Error shapes follow Microsoft's: Power BI `{"error":{"code":"…","pbi.error":{…}}}` (a DAX error is
400 `DatasetExecuteQueriesError` with the message in `pbi.error.details[DetailsMessage]`), Fabric's
flat `{"errorCode","message","requestId","isRetriable"}`. Sources: [research](#research-notes).

## DAX subset (v1)

Evaluated by an in-process interpreter over in-memory columns with real filter context. It does
not translate to SQL; that is where blank and filter-context semantics go wrong.

Supported:

- Query: `DEFINE MEASURE T[Name] = …`, `DEFINE VAR`, one or more `EVALUATE`, `ORDER BY … ASC|DESC`
- Tables: a table reference, `FILTER`, `CALCULATETABLE`, `SUMMARIZECOLUMNS` (across relationships,
  dropping rows where every expression is blank), `TOPN`, `ALL`, `VALUES`, `DISTINCT`, `ROW`,
  `ADDCOLUMNS`, `SELECTCOLUMNS`, `CROSSJOIN`, `ALLEXCEPT`, `ALLNOBLANKROW`, `{ … }` table constructors
- Scalars: `SUM`, `AVERAGE`, `MIN`, `MAX`, `COUNT`, `COUNTA`, `COUNTROWS`, `DISTINCTCOUNT`, `SUMX`,
  `AVERAGEX`, `MINX`, `MAXX`, `COUNTX`, `DIVIDE`, `CALCULATE`, `IF`, `SWITCH`, `AND`, `OR`, `NOT`,
  `ISBLANK`, `BLANK`, `SELECTEDVALUE`, `HASONEVALUE`, `RELATED`, `ROUND`, `ABS`, `YEAR`, `MONTH`,
  `DAY`, `DATE`, `TRUE`, `FALSE`, `INT`, `COALESCE`, `CONCATENATE`, `LEN`, `UPPER`, `LOWER`, `VAR … RETURN`, arithmetic, comparison, `&&`, `||`, `&`, `IN`
- `CALCULATE` filters: a boolean over one column (replaces that column's filter), a table
  (`FILTER(…)`, `VALUES`, `ALL`), and `ALL`/`REMOVEFILTERS`/`KEEPFILTERS` as modifiers
- Measures may reference measures; a measure in a row context gets context transition
- Relationships: many-to-one — filters flow from the one side to the many side. A two-way
  relationship works as long as only its one side is filtered.
- Calculated columns: computed per row after every load (seed, CSV, push, generate). One that
  fails to compute is blank, and the schema and the UI say why; a query that uses it errors.
- `BLANK` semantics: `DIVIDE` by zero or blank → blank; `+`/`-` treat blank as 0 unless both are
  blank; `SUMMARIZECOLUMNS` drops all-blank rows

Not supported. Each gives an error in Power BI's shape that names what is missing (an unknown
function also lists the supported ones), never a silent wrong answer. The one exception is a
model's own row-level security roles, which are named on the model page instead:

- functions: time intelligence (`DATESYTD`, `SAMEPERIODLASTYEAR` …), `SUMMARIZE`, `TREATAS`,
  `USERELATIONSHIP`, `CROSSFILTER`, `FORMAT`, `PATH*`, text functions beyond `CONCATENATE`/`LEN`/`UPPER`/`LOWER`
- calculated tables: refused when queried; they have no rows
- a two-way relationship whose many side is filtered by anything but its own one-side table
- `RELATED` over a many-to-many relationship
- row-level security: a request with `impersonatedUserName` is refused. A model's roles are read
  and named in its limitations, but **not applied**: every caller sees every row
- `USERPRINCIPALNAME`

The model page lists, per model, what the emulator will refuse (`limitations` in the schema).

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

"Fabric emulator", laid out like the Power BI service so it is recognisable, with no Microsoft
logos. Plain HTML/CSS/JS in `wwwroot`, no build step; it calls the same REST API apps use.

- Sign-in through the tenant's account picker; the avatar menu signs out.
- Left rail: Home and the workspaces the person has a role in, with that role.
- Workspace: its items (owner, tables, rows, last refresh) and its members. **Upload model**
  takes `.pbit`, a zipped `.pbip` or `model.bim`; a `.pbix` is refused in the dialog with the
  way to save it as `.pbit`/`.pbip`. Viewers see the button disabled.
- Semantic model, as tabs:
  - **Model**: the diagram — fact and dimension cards, Σ measures, ƒ calculated columns, lines
    from key column to key column with 1 / * ends, dashed when inactive. Cards can be dragged;
    the layout is kept per browser.
  - **Data**: one chip per table, 100 rows a page, CSV download and replace.
  - **DAX query**: fields list (click to insert), editor (Ctrl+Enter), examples built from the
    model, result grid, and Power BI's error message when a query fails.
  - **Measures**: every measure over the whole model.
  - **Connect**: API URLs, workspace and dataset ids, scope, a curl line, the MCP URL.
  - **Fill data**: fact rows and seed, optionally replacing CSV-loaded tables; **Reset** goes back
    to the AppHost's seed.

## MCP

`POST /mcp`, streamable HTTP, stateless, JSON answers, same bearer auth and workspace roles as
the REST API. The tools carry Microsoft's names:

| Tool | Microsoft server | The brief's name |
| --- | --- | --- |
| `GetSemanticModelSchema` | Fabric IQ MCP | `get_model_schema` |
| `ExecuteQuery` (1–4 DAX queries, `maxRows`) | Fabric IQ MCP | `execute_dax` |
| `DiscoverArtifacts`, `ResolveFabricItem` | Fabric IQ MCP | — |
| `list_workspaces`, `list_items` | Fabric Core MCP | — |

With a tenant attached, a request without a token gets 401 with
`resource_metadata="…/.well-known/oauth-protected-resource"` (RFC 9728), which names the tenant
as authorization server and the Power BI scope. Entra has no dynamic client registration and
neither does the tenant emulator, so an MCP client needs either a pre-registered client id or
a bearer header (`claude mcp add --transport http fabric http://localhost:7480/mcp --header
"Authorization: Bearer $TOKEN"`). Without a tenant `/mcp` is open.

## Fabric apps

What Microsoft ships under that name (research, 2026-12-08): **Fabric Apps built with Rayfin** —
a TypeScript web app plus a backend Fabric hosts (entities → SQL + GraphQL, functions, storage,
static hosting, connectors). REST item type `AppBackend`. Preview June 2026; the Ignite 2026 Book
of News says GA, Learn still says preview. Built by coding agents
(`npm create @microsoft/rayfin@latest -- … --template dataapp`, `npx rayfin up`).

An app reads a semantic model through a `fabric-semanticmodel` connector (delegated auth only).
Microsoft's own local emulator for the backend, **microsoft/rayfin-local** (MIT, Rust), calls
Power BI at a configurable `powerbi_base_url`:

- it posts to `POST /v1.0/myorg/datasets/{id}/executeDaxQueries` and **expects Apache Arrow**;
  a JSON answer there is rejected;
- only if the token's `scp` lacks `Dataset.Read.All`/`Dataset.ReadWrite.All` **and** that call
  answers 401 does it fall back to `executeQueries` (JSON), which this emulator serves.

So pointing rayfin-local at this emulator does **not** work today: `executeDaxQueries` answers
404 here, not 401, so the fallback never triggers. And the tenant emulator grants the Dataset
scopes, so it would not trigger with these tokens anyway. Three ways forward, **not decided**:

1. Serve `executeDaxQueries` as Arrow IPC (one stream per `EVALUATE`, error rowsets for DAX
   errors). The most faithful; the most work.
2. Answer `executeDaxQueries` with 401 and let the Fabric registration's scopes omit `Dataset.*`
   for the app's client, so rayfin-local falls back to JSON. Cheap, but it depends on
   rayfin-local's fallback rule.
3. List an `AppBackend` item in the workspace and frame a locally running app from the portal,
   leaving the data path to 1 or 2.

**Open question:** does "vibecode one of the new Fabric apps" mean a Rayfin app (`dataapp`
template) that reads this emulator's model under `rayfin-local serve`, or an ordinary app (like
the KPI sample) that calls the Power BI REST API? The first needs 1 or 2; the second works now.

## Hosted Fabric apps

The emulator hosts a Fabric app's built files and answers its semantic-model connector, so a data app made
from the Rayfin template's shape can run against the emulator's models with real numbers. It is the emulator's
own hosting, not Rayfin's backend: no entities, GraphQL, functions or storage, and the real Rayfin CLI does not
deploy here (see [Fabric apps](#fabric-apps)). A host deploys the build itself, the step `npx rayfin up` does
against Fabric.

**Deploy.** `PUT /v1/workspaces/{ws}/items/{id}/content` (or `POST /_emulator/apps/{id}/content`), Contributor
or more in the app's workspace, item type `AppBackend`. The body is one of:

- a zip (`application/zip` or any non-JSON type; multipart field `file` also works). A single top folder that
  holds `index.html` (a zipped `dist/`) is taken off;
- JSON `{"files": {"index.html": "<text>", …}}` and/or `{"parts": [{"path", "payload", "payloadType": "InlineBase64"}]}`.

`index.html` must be at the root. Paths with `..`, `\`, `:` or a leading `/` are refused (400). A deployment
replaces the whole app at once (written beside it, then swapped). `stage` and `commit` (query string, form
field or JSON field) are recorded; the item's `properties` get `deployedAt`, `deployedBy`, `stage`, `commit` and
`deployments` (the last 10). Files live in `apps/{itemId}/` in the data directory and survive a restart, in memory
without one. Deleting the item or its workspace deletes them.

**Serve.** `GET /apps/{id}/{path}`: static files with a content type by extension, `Cache-Control: no-cache`.
A path without an extension that is not a file gets `index.html` (single-page app routes); a missing asset is
404. `/apps/{id}` redirects to `/apps/{id}/`. The caller is the portal session (same cookie) or a bearer token,
and needs a role (Viewer or more) in the **app's** workspace: without a session the browser is sent to
`/signin?returnTo=…` when sign-in is configured, 401 otherwise; without a role 403. Without a tenant it is open.

**Apps origin.** Set `FABRIC_EMULATOR_APPS_URL` (e.g. `https://contoso-fabricapps.example`) to serve the apps on
an origin of their own, as Fabric does. Without it an app's script runs on the portal's origin and can call the
whole API with the portal session of whoever opens it — an app deployed by a Contributor could grant itself Build
on a model the moment an Admin opens it. With it:

- the apps host answers `/apps/**` and `/healthz` only; the portal, `/v1`, `/v1.0`, `/_emulator` and `/mcp` are 404 there;
- the portal host's `/apps/{id}/…` signs the visitor in if needed and hands over with a one-time code (one minute)
  to `{apps}/apps/_session?code=…&returnTo=…`, which sets an app session cookie (`Path=/apps`, host-only) and
  opens the app. An app session is honoured on the apps host only, so it serves files and connectors and nothing
  else; the portal's cookie is never sent there;
- on any host, a portal cookie stands for its owner only on a same-origin request, a typed or bookmarked one
  (`Sec-Fetch-Site: none`), a client that sends no `Sec-Fetch-Site`, or a GET navigation. A script or form on a
  sibling origin (`same-site`, which the apps host is) gets 401.

All apps share the one apps origin, so an app can call another app's connector as the same person; the connector
still runs as that person and needs their Build, so it reaches no data they could not query themselves.

`FABRIC_EMULATOR_JSON` may name app principals, `"apps": [{"clientId", "displayName"}]`, so an app's own token
shows as a name (as creator, deployer and member) rather than its client id. A token's `app_displayname` claim
does the same.

**Connector.** `POST /apps/{id}/connectors/{name}/executeQuery` with `{"query": "EVALUATE …"}` (optional
`resultSetRowCountLimit`). The connector is read from the item's `properties.connectors`, which takes the
entries of `rayfin.yml`'s `connectors:` as JSON:

```json
{ "name": "salesModel", "type": "fabric-semanticmodel",
  "config": { "workspaceId": "<model's workspace>", "itemId": "<model id>" },
  "auth": { "type": "delegated" }, "version": "1", "operations": [ { "name": "executeQuery" } ] }
```

It runs **as the caller** (delegated, the only mode Microsoft supports for semantic models): the caller needs a
role in the app's workspace to use the app, and **Read and Build** on the model to query it. Build is a model
permission that includes `Explore` (`ReadExplore`, …), or Contributor or more in the model's workspace; a Viewer
has Read only and is refused. The model may be in another workspace than the app; no copy is made.

The answer is the shape `@microsoft/rayfin-connector-fabric-semanticmodel` 2.1.0 normalises to
(`SemanticModelQueryResult` in its `queryResult.d.ts`):

- `{"status":"success","table":{"columns":[{"name":"Sales[Store]","dataType":"String"},{"name":"[Total]","dataType":"Double"}],"rows":[["Aarhus",120]]},"requestId"}`
  — column names as executeQueries keys them, rows as arrays aligned with `columns`. `dataType` comes from
  the model column, or from the first value for a computed column.
- `{"status":"error","error":{"category","code","message","recoveryHint?"},"requestId"}` with Microsoft's
  categories: `api` (not signed in 401, no role in the app's workspace 403, unknown connector 404, no Build
  403 with code `PowerBINotAuthorizedException`, a message naming Build and a hint to ask the model's owner), `query` (a DAX error, 400),
  `overflow` (more rows than the limit). The codes are the emulator's choice.

**SDK.** `GET /apps/_sdk/rayfin-emulated.js` is a small ES module labelled emulated:
`createClient().connectors.<name>.executeQuery({query})` posts to the route above on the same origin and returns
the result object; it never throws (a network failure is category `network`). The app id is taken from
`/apps/{id}/` in the page's path, or `createClient({appId, baseUrl, getToken})`.

**Portal.** An `AppBackend` row has **Open app**, its stage, its connectors, and "deployed … by … `<commit>`".
`FABRIC_EMULATOR_BANNER` replaces the "Local emulator" badge in the top bar (for a host that must label the
emulator, e.g. a fictional demo).

## Research notes

Primary sources, fetched 2026-12-08.

- executeQueries: [Learn](https://learn.microsoft.com/rest/api/power-bi/datasets/execute-queries-in-group).
  Columns come back as `Table[Column]`, computed ones as `[Name]`; one query, one table;
  `includeNulls` defaults to false. The DAX error shape is from Microsoft's fixture in
  rayfin-local (`crates/rl-connectors/src/semantic_model/json_fallback.rs`).
- executeDaxQueries: [reference](https://learn.microsoft.com/rest/api/power-bi/datasets/execute-dax-queries) —
  Arrow IPC, LZ4 frames, DAX errors as 200 with an error rowset.
- Groups, datasets, push rows: [groups](https://learn.microsoft.com/rest/api/power-bi/groups/get-groups),
  [datasets](https://learn.microsoft.com/rest/api/power-bi/datasets/get-datasets-in-group),
  [post rows](https://learn.microsoft.com/rest/api/power-bi/push-datasets/datasets-post-rows-in-group).
- Fabric: [workspaces](https://learn.microsoft.com/rest/api/fabric/core/workspaces/list-workspaces),
  [items](https://learn.microsoft.com/rest/api/fabric/core/items/list-items),
  [getDefinition](https://learn.microsoft.com/rest/api/fabric/semanticmodel/items/get-semantic-model-definition),
  [definition parts](https://learn.microsoft.com/rest/api/fabric/articles/item-management/definitions/semantic-model-definition).
  Errors are flat (`errorCode`, `message`, `requestId`), not wrapped in `error`.
- Audiences: Power BI `https://analysis.windows.net/powerbi/api` (app id
  `00000009-0000-0000-c000-000000000000`); Fabric REST also accepts Power BI-audience tokens.
- MCP: [Fabric IQ MCP](https://learn.microsoft.com/fabric/iq/connectors/fabric-iq-mcp) (GA, delegated only),
  [Power BI MCP overview](https://learn.microsoft.com/power-bi/developer/mcp/mcp-servers-overview),
  [Fabric Core MCP tools](https://learn.microsoft.com/rest/api/fabric/articles/mcp-servers/core-remote/tools-core-mcp-server).
  Tool parameters for Fabric IQ come from microsoft/skills-for-fabric (`skills/fabriciq/SKILL.md`).
- Fabric Apps: [overview](https://learn.microsoft.com/fabric/apps/overview),
  the connector result shape from `@microsoft/rayfin-connector-fabric-semanticmodel` 2.1.0 on npm
  (`dist/queryResult.d.ts`, `dist/types.d.ts`),
  [connectors](https://learn.microsoft.com/fabric/apps/connectors),
  [source control](https://learn.microsoft.com/fabric/apps/source-control),
  [microsoft/rayfin-local](https://github.com/microsoft/rayfin-local).
- `.pbit`: `DataModelSchema` is TMSL in UTF-16 LE. `.pbix`: the model is VertiPaq/XPress9, not read.

## Open points

- Fabric apps: the question above. The emulator now hosts apps itself ([Hosted Fabric apps](#hosted-fabric-apps)),
  which answers it for an app that uses the emulated SDK; the real Rayfin CLI and rayfin-local still do not run here.
- `executeDaxQueries` (Arrow) is not served.
- Row-level security, `impersonatedUserName`, time intelligence.
- Reports (`.Report` folders of a `.pbip`) are ignored; only the semantic model is read.
