# Seat plans v2

Kit 0.8.0. Vendor subscriptions share the platform's existing inference surfaces with platform keys.
Prices and allocation are platform configuration; credentials and subscription enforcement belong to the vendor.

## One inference base per vendor

| Client | Platform inference base | Auxiliary URLs |
| --- | --- | --- |
| Claude, API key or vendor login | `<platform>/anthropic` | OTLP `<platform>/otlp/v1/{logs,traces,metrics}` |
| Codex, API key or ChatGPT login | `<platform>/openai/v1` | Managed policy `<platform>/codex/config/bundle`; ChatGPT discovery uses `chatgpt_base_url` |

Classification runs before §9. An `aip_` key in x-api-key or Bearer follows the existing pipeline, with its
model grants, body processing, upstream keys, limits and usage log unchanged. An Anthropic OAuth Bearer
(`sk-ant-oat01-…` or a nonempty Bearer accompanied by the OAuth beta) relays on the Anthropic surface.
A three-part JWT carrying the ChatGPT auth claim layout, with `chatgpt-account-id`, relays on the OpenAI
surface. Other credentials get the surface's existing 401. Classification is separate from verification:
a qualifying credential that fails verification still reaches the vendor and is labelled `invalid`.

The Anthropic profile maps `/anthropic/` to `/`. The ChatGPT profile maps auxiliary `/openai/backend-api/` to `/backend-api/`, and `/openai/v1/` to
`/backend-api/codex/`, including `/responses` and `/models`. Profiles define these prefix mappings.
The observer decodes gzip/zstd without replacing the original request bytes. Vendor headers, bearer,
query string, responses and streaming events pass through. Hop-by-hop and platform attribution headers
are removed. Inspection is bounded to 32 MiB; failures do not prevent relay. WebSocket upgrades return
404; generated Codex files disable WebSockets.

Codex 0.170 uses the configured `model_providers.seat.base_url` for inference with
`requires_openai_auth = true`, including ChatGPT login and its zstd uploads. The same base accepts a
platform key. Its auxiliary account discovery (`wham/accounts/check`) and automatic policy fetch
(`wham/config/bundle`) use `chatgpt_base_url`. In live mode this remains
`https://chatgpt.com/backend-api/`; in emulated mode it points to `<platform-https>/openai/backend-api/`, a secure relay to the
vendor emulator's `/backend-api/`. Codex 0.170 requires HTTPS for automatic managed policy; the vendor
emulator's HTTP origin alone works for inference/discovery but cannot deliver that policy.
The emulator receives a copy of the platform bundle during client generation. Codex 0.170 reserves
built-in provider ids (including `openai`), so generated files use the custom `seat` provider. Managed
`requirements.toml` uses `[config_server] base_url = "<platform>"`, yielding
`<platform>/codex/config/bundle`. Codex ignores config_server in user config. Auxiliary vendor URLs do
not replace the single inference provider URL. All policy and credential destinations must be trusted.

## Discovery and observed identities

`extensions.agentics.plans` advertises enabled vendor profiles with their normal inference base URLs.
`GET /api/v1/plans` reports every organisation observed, its derived id, plan type, prices, currency,
seats and first/last seen timestamps. No organisation is restricted by default.

Plan ids are `anthropic:<escaped-organisation>:<escaped-plan-type>` or
`chatgpt:<escaped-workspace>:<escaped-plan-type>`. Delimiters in vendor identifiers are URI escaped;
unknown claims use `unknown`. Keep the returned id intact and URL encode it when constructing API URLs.
The tuple is stable across restarts and separates different subscription types within one organisation.

A first verified call creates an observed seat with principal id, email, organisation/workspace,
plan type, tier when available, `source: observed`, `firstSeen` and `lastSeen`. Further verified calls
update timestamps. Emulator introspection verifies Anthropic tokens; emulator JWKS verifies ChatGPT
RS256 JWT signature, lifetime, issuer and audience. Live profiles need a trusted verification endpoint
before identities count as verified. Without one, identities remain client-asserted. Invalid and
client-asserted calls remain in the ledger but create no seats by default. A custom identity profile
can explicitly set `createAssertedSeats: true`; built-in profiles do not. Telemetry never creates seats.

An optional organisation allowlist flags other organisations as `unlisted-organization` in compliance
and violations. Those calls are still relayed; the vendor decides acceptance. Operators can observe
traffic first and set the lock later.

## Aspire API

```csharp
ai.WithStorage(PlanStorage.Sqlite) // Jsonl is the default
  .WithTelemetry(t => t.Required().Content(TelemetryContent.Reject))
  .WithProject("demo-a", repository: "https://git.example.test/team/demo-a");
ai.WithAnthropic(anthropic, a => a.SeatPlan(seatPrice: 150));
ai.WithOpenAIOrganization(openai, o => o.SeatPlan(seatPrice: 30));
// Optional overrides; the tier or plan type name selects a price.
ai.WithAnthropic(a => a.SeatPlan(150,
    s => s.Organization("org-one").Organization("org-two").Tier("premium", 180).Currency("EUR")));
```

Configure one SeatPlan per vendor. Default currency is USD, period is calendar month; default price is
zero when omitted. Tier prices override plan type prices, which override the base price. Repository
mapping is a platform concept separate from vendor API projects and platform registrations; it does
not create a registration or credential. Storage and telemetry configuration apply to the gateway.

Seed local identities on the vendor emulator, never on the gateway:

```csharp
var anthropic = builder.AddAnthropicOrganization("anthropic").RunAsEmulator(e =>
    e.WithSeat("pilot@seat.test", "Test Pilot"));
var openai = builder.AddOpenAIOrganization("openai").RunAsEmulator(e =>
    e.WithSeat("copilot@seat.test", "Test Copilot"));
```

`WithSeatPlan(new AnthropicSeatPlan(...))` and `WithSeatPlan(new OpenAISeatPlan(...))` remain vendor
emulator APIs for enterprise plan type, tiers and quota capacities. Platform seat discovery happens
only when these identities make traffic. Fictional `.test` people only.

## Client files and telemetry

One client set per vendor is generated under `.local/clients/claude/` or `.local/clients/codex/`.
Claude managed settings set `ANTHROPIC_BASE_URL` to the same `/anthropic` URL used with platform keys.
Codex config and requirements use one `/openai/v1` provider base with `requires_openai_auth = true`.
Emulated login homes are generated under `emulated/<email>/`, using seats listed by the vendor emulator.
Generation rotates their tokens. Local HTTPS trust uses the generated public CA, never its private key.

OTLP variables contain literal `${AIP_TELEMETRY_TOKEN}`. Provision tokens in private deployment copies.
Ingest tokens identify a source/profile, not a principal. Sources are configured per vendor internally;
receiver URLs and repository mappings are platform-wide. OTLP/HTTP accepts JSON/protobuf, plain or gzip,
with a 4 MiB wire and decompressed limit. Logs normalize allowlisted events; traces/metrics are validated
and acknowledged without billing aggregates. Content is rejected by default. Discovery advertises
`<platform>/otlp`, profiles, protocols and required status.

Telemetry joins a unique observed seat by principal/email and workspace within its vendor. Unknown
identities/workspaces remain visible in derived `unknown` plans with no new seats. A later matching
verified call supplies the plan type and rebinds pending telemetry without leaving a phantom plan. Matching correlation ids within
the join window deduplicate in either arrival order; relay identity and tokens win. A unique same-session,
model and token match can join when request ids are absent. Tool events contribute counts, never tokens.
Attribution order is explicit `x-aip-project`, repository telemetry mapping, session mapping, unattributed.
Repository normalization removes credentials, query, fragment, trailing slash and final `.git`.

## Reports and persistence

All reports require a platform admin Bearer:

- `GET /api/v1/plans` lists observed organisations and derived plans.
- `GET /api/v1/plans/{id}/seats` lists observed seats.
- `GET /api/v1/plans/{id}/calls` includes usage calls, non-usage diagnostics, telemetry and tool counts.
- `GET /api/v1/plans/{id}/allocation` allocates fixed monthly seat prices by weighted token shares.
- `GET /api/v1/plans/{id}/compliance` reports unlisted organisations, missing telemetry and bypassed relay.
- `PUT /api/v1/plans/sessions/{sessionId}` with `{"project":"demo-a"}` sets session attribution.

Report ranges are half-open UTC `from`/`to`, defaulting to the current calendar month. Each month
contributes its covered fraction. Only observed seats seen in the covered period count; idle seats go
fully to `unattributed`. Unknown usage is visible but does not invent billable seats. Weights are profile
configuration, independent of vendor quota snapshots. Rounding residue goes to the largest share.
JSONL (`plans.jsonl`) and SQLite (`plans.db`) replay calls, telemetry and mappings; neither stores bearer
or request bodies. The §9 usage log remains independent. Required telemetry missing after the grace
period gives a violation; telemetry-only usage gives `bypassed-lane`.

## Changed in 0.8.0

Removed `/plans/{id}/...` inference, per-plan OTLP/policy URLs, `Plans`, vendor preset builders,
plan ids, platform `.Seat(...)` rosters and per-plan `.Project(...)`. No compatibility aliases.
Replace presets with one `.SeatPlan(...)` per vendor, move fictional seeds to vendor emulators,
move storage/telemetry/repositories to gateway methods, regenerate `.local/clients`, and use returned
derived ids for reports. The 0.7.3 configured-roster ledger is not a v2 observed directory: use a fresh
local data directory when migrating demos; archive old ledgers before switching a deployment.
