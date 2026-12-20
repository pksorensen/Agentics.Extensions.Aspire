# Agentics.Extensions.Aspire.Anthropic

An Anthropic organisation as an Aspire resource. Under `aspire publish`, and under `aspire start` without an
emulator, it is the real API: `https://api.anthropic.com`, with its keys as secret parameters. Under
`aspire start`, `.RunAsEmulator()` runs a local **Anthropic emulator** instead. Tests of an Anthropic-backed
AI platform then cost nothing and answer the same way every time. That includes user profiles, key status, and
usage and cost reports.

```csharp
var anthropic = builder.AddAnthropicOrganization("anthropic")
    .WithAdminKey()                          // anthropic-admin-key: the Admin API (key status, usage, cost)
    .WithPoolKey("b")                        // anthropic-key-b: one more inference key, for a pool
    .RunAsEmulator(e => e
        .WithReportingLag(0)                 // seconds the usage and cost reports run behind (real: 30–70 min)
        .WithPort(7775));                    // pin the port when the origin must be a string at build time

builder.AddProject<Projects.Api>("api")
    .WithReference(anthropic);   // ANTHROPIC_BASE_URL, ANTHROPIC_API_KEY, ANTHROPIC_ADMIN_URL, ANTHROPIC_ADMIN_KEY
```

### Against the real API

Set the parameters in user secrets or in the deployment:

- `Parameters:anthropic-key`: an inference key, `sk-ant-api03-…`.
- `Parameters:anthropic-admin-key`: an Admin API key, `sk-ant-admin01-…`. Only needed with `WithAdminKey()`.
- `Parameters:anthropic-key-{pool}`: one per `WithPoolKey`.

`AddAnthropicOrganization(name, apiKey)` and `WithAdminKey(adminKey)` take parameters the AppHost already declares.

### Under the emulator

Every parameter is seeded instead, and the admin key always exists. The keys are generated on the first run and
kept in `.local/anthropic/{name}/credentials.json` beside the AppHost, so they stay the same between runs.

They begin `sk-ant-api03-emu` / `sk-ant-admin01-emu`, which no real key does. They open the local emulator and
nothing else. Parameters the AppHost declared itself are left alone, and the seeded ones are named
`{name}-emulator-key` and so on.

The name is `…Organization` because that is what the admin key, user profiles and cost reports belong to. It
also leaves the plain `AddAnthropic` free for a first-party integration.

## Seat plans

The emulator defaults to Team. Set `SeatPlan` in `ANTHROPIC_EMULATOR_JSON` or seed it from the AppHost.

```csharp
.RunAsEmulator(e => e.WithSeatPlan(new AnthropicSeatPlan(
    PlanType: "enterprise", Seats: [new("pilot@seat.test", "Test Pilot", "premium")],
    Standard5h: 100, Standard7d: 500, Premium5h: 500, Premium7d: 2500)))
```

`POST /_emulator/seats` with `{"email":"crew@seat.test","displayName":"Test Crew","seatTier":"standard"}`
returns `accessToken` and `oauthAccount`. Supply `accountUuid` or let the emulator generate it. List accounts with
`GET /_emulator/seats`. Use `POST /_emulator/seats/{accountUuid}/token` to issue or replace a token for an
existing seat and `DELETE` on the same path to revoke it.

For Claude Code, put the returned `oauthAccount` under that key in `$CLAUDE_CONFIG_DIR/.claude.json`, set
`CLAUDE_CODE_OAUTH_TOKEN` and `ANTHROPIC_BASE_URL` to the token and emulator origin, and unset `ANTHROPIC_API_KEY`.
Messages and `count_tokens` accept the bearer with `anthropic-beta: oauth-2025-04-20`. Inspect
`GET /_emulator/seat-calls` for token usage, request and session IDs, parsed metadata and `accountMismatch`.
The token determines the seat. Seat usage stays separate from API credits and reports.

Each rolling window charges `(output + input / 5) × model weight`. Defaults are Opus 5, Sonnet 1 and Haiku 0.2.
`ModelWeights` overrides by model ID or family (e.g. `{"haiku":0.5}`). Unified headers warn at 80% and report
the attempted utilization on a 429 at 100% of either capacity. Rejections and token counts spend no quota.
Run the offline CLI test with `RUN_CLAUDE_REAL_CLIENT=1 dotnet test tests/Anthropic.Emulator.Tests --filter Category=RealClient`.

## The settings a platform needs

| Setting | Real | Emulator | From the resource |
| --- | --- | --- | --- |
| Origin (Anthropic SDK base URL) | `https://api.anthropic.com` | `http://localhost:{port}` | `Resource.Url` (`ReferenceExpression`), or `UrlLiteral` (string) |
| OpenAI-compatible base URL | `https://api.anthropic.com/v1` | `{origin}/v1` | `Resource.ApiUrl` |
| Admin API | `https://api.anthropic.com/v1/organizations` | `{origin}/v1/organizations` | `Resource.AdminUrl` |

The credentials are secret `ParameterResource`s in both modes: `ApiKey`, `AdminKey` (null in real mode until
`WithAdminKey()`) and `PoolKeys[name]`. `UrlLiteral` is null for an emulator on a dynamic port.

The AI gateway takes the resource itself, real or emulated. It reads the origin and every key when the platform
starts, and it waits for the emulator:

```csharp
var anthropic = builder.AddAnthropicOrganization("anthropic").WithPoolKey("b").RunAsEmulator();
ai.WithAnthropic(anthropic, a =>
{
    a.UpstreamKeys = anthropic.PoolUpstreamKeys();   // the resource's key plus every WithPoolKey
    a.Models(m => m.Add("chat-fast", "claude-haiku-5-5"));
});
```

It does not matter whether `RunAsEmulator` comes before or after `WithAnthropic`: the catalog is stamped again
before start, pool keys included.

The platform keeps a model where its catalog entry says it runs. A model declared `US` gets `inference_geo: "us"`
on every Messages request (so the workspace's `default_inference_geo` cannot move it), a model declared `global`
takes only `global`, and any other geography, or a `US` model offered over `openai.chat` (the compatibility endpoint
takes no `inference_geo`), stops the platform at start. `speed: "fast"` and a `service_tier` other than `auto` or
`standard_only` are the platform's `400` unless the operator allows them (`WithRequestField`; see the
`Aspire.Hosting.AI` README, *What a caller may not ask for*). The emulator accepts these members on Messages and
refuses them on `count_tokens`, like the API, but its usage always answers `service_tier: "standard"` and
`inference_geo: "global"`: test what the platform sent, not what came back.

## What is emulated, what is measured, what is not

The measured facts are from the live Anthropic API on 2026-12-13, recorded in the AI Platform Protocol workstream's
*Anthropic provider — findings* and *Anthropic live measurements* (`anthropic-findings.md`,
`anthropic-live-measurements.md`). "Docs" means taken from Anthropic's API reference, not observed. "Inferred"
means neither.

| Behaviour | Emulated | Source |
| --- | --- | --- |
| `x-api-key` or `Authorization: Bearer` authenticates | yes | measured |
| Two key-shaped credentials → 401 "more than one credential", whichever is valid | yes (message text approximated) | measured |
| A Bearer that is not key-shaped beside `x-api-key` is ignored | yes | measured |
| Missing `anthropic-version` → 400 `anthropic-version: header is required` | yes, on every route but `/v1/chat/completions` | measured on `/v1/models`; elsewhere inferred |
| Deactivated key → 401 at once, reactivated → 200 at once | yes (no propagation delay; live was 0.23–0.28 s) | measured |
| Admin key cannot serve inference; inference key cannot reach the Admin API | yes, 401 | measured |
| `POST /v1/messages`, non-stream and SSE (`message_start`, `content_block_start`, `ping`, `content_block_delta`…, `content_block_stop`, `message_delta` with usage, `message_stop`) | yes, deterministic echo `You said: …` | event order from docs and the SDKs |
| Unknown top-level field → 400 `{field}: Extra inputs are not permitted`; `count_tokens` refuses `stream` | yes | the message measured on the analytics API (`bucket_width`); on Messages inferred |
| `max_tokens` required; the answer is cut there with `stop_reason: max_tokens` | yes | docs |
| `POST /v1/messages/count_tokens` | yes, the same count `messages` reports | docs |
| `GET /v1/models`, `/v1/models/{id}` (`capabilities`, `max_input_tokens`, `max_tokens`, `lifecycle`…) | yes, seeded catalogue (Opus/Sonnet/Haiku 5.5, Opus/Sonnet 5, Haiku 4.5) | measured shape |
| Unknown model → 404 `not_found_error` `model: {id}` | yes | measured |
| `POST /v1/chat/completions` (OpenAI shape, `x-request-id` and six `x-ratelimit-*` headers with fixed values, `finish_reason` `stop`/`length`, streaming with `include_usage` and `[DONE]`) | yes | measured (non-stream) |
| `GET /v1/chat/completions` → 405; `/v1/responses` → 404 | yes | measured |
| `n` > 1 on the compatibility endpoint → 400 | yes | docs |
| Error envelope `{type:"error", error:{type, message}, request_id}` and a `request-id` header on every answer | yes | measured |
| `anthropic-organization-id` and `anthropic-ratelimit-*` headers | yes (fixed values) | measured names |
| `POST /v1/user_profiles` is not idempotent (same `reference_id` → a new id) | yes | measured |
| User profiles with the admin key → 401 `Authentication failed`; a `user`-role key → 403 | yes | 401 measured; 403 docs |
| `GET/DELETE /v1/user_profiles[/{id}]`, `page`/`next_page` paging | yes | docs |
| `anthropic-user-profile-id` attributes the request; malformed → 400 `must be a well-formed uprof_... tagged ID`; a deleted profile's id still accepted | yes | measured |
| Admin API `GET api_keys` (`limit`, `after_id`, `before_id`, `status`, `workspace_id`), `GET api_keys/{id}`, `partial_key_hint` = first 14 + `...` + last 4 | yes | measured shape |
| `POST api_keys/{id}` `{status, name}`; archived keys immutable | yes | status measured; archived docs |
| No key-creation endpoint (`POST api_keys` → 404) | yes; keys are seeded by the AppHost or `POST /_emulator/keys` | measured (no such API); the 404 inferred |
| `GET rate_limits`: a model group per family with `requests_per_minute` 45000, `input_tokens_per_minute_cache_aware` 10M, `output_tokens_per_minute` 2M, and the batch group | yes | measured (5.5 models) |
| `GET workspaces` | the default workspace | measured shape |
| Usage and Cost Analytics API (`analytics/usage`, `analytics/cost`, beta `analytics-usage-cost-2026-08-24`): one row per group over the window, `bucket_width` refused, `group_by[]` and `*_ids[]` filters, `has_more`/`next_page`, `data_refreshed_at` | yes; groups by `api_key_id`, `workspace_id`, `user_profile_id` and `model`. Other dimensions are accepted and stay null | measured |
| `time_bucket_width` (`1m`/`1h`/`1d`) on the analytics API | yes | docs |
| Cost in **cents**, as strings (`"600.000000"`), `amount` = `list_amount`, at list price | yes | measured unit |
| Reporting lag: usage younger than the lag is not reported yet | yes, configurable, default 0 | measured 30–70 min |
| Legacy `usage_report/messages` (daily buckets, empty days included) and `cost_report` (cents as strings) | yes | docs (live returned only empty buckets) |
| Prepaid credit spent → 402 `billing_error`, for every key of the organisation | yes (`WithCreditBalance`) | docs; not measured live |

Two choices are the emulator's own:

- **Answers.** The reply echoes the last user message. Tokens are counted as about four characters each,
  plus three per message.
- **Cost.** Each request goes on a ledger at the model's list price per million tokens:

  | Model | Input | Output | Cache read |
  | --- | --- | --- | --- |
  | Opus 5.5 | 4 | 20 | 0.20 |
  | Sonnet 5.5 | 2 | 10 | 0.20 |
  | Haiku 5.5 | 0.10 | 0.50 | 0.01 |

**Not emulated:**

- Workload identity federation.
- Service accounts and users (invites, members, roles beyond `developer`/`user` on a key).
- Spend limits, which are Console-only.
- Message Batches, Files, Skills and Agents.
- Tool use, thinking and image content blocks: the emulator answers text only.
- Prompt caching beyond the usage fields, which are always 0.
- Real tokenisation.
- Profile enforcement (restricted or suspended profiles).
- API-key rate limiting. Its headers are fixed and only an injected fault returns 429.
- Scripted playback.

**Test knobs** (`/_emulator`, unauthenticated):

| Endpoint | Body | What it does |
| --- | --- | --- |
| `GET /state` | | Keys (hints only), profiles, money spent and models. |
| `GET /ledger` | | Every recorded API-key request. |
| `POST /keys` | `{name, secret?, status?, role?}` | Adds a key the API cannot add. |
| `POST /usage` | `{key\|keyId, model, input, output, cacheRead?, userProfileId?, at?}` | Puts usage on the ledger. With `at` it is backdated into a report window. |
| `PUT /credits` | `{balanceCents}` | Sets the prepaid credit. |
| `POST/DELETE /faults` | `{status, type?, message?, path?, model?, count, retryAfterSeconds?}` | Fails the next matching requests with Anthropic's envelope. |

State in `.local/anthropic/{name}/state.json` includes keys, profiles, the ledger, seats, their tokens and calls.
`WithInMemoryState()` turns that off.

Run the emulator from source with `.FromSource("../src/Anthropic.Emulator/Anthropic.Emulator.csproj")`, or build it
with `.FromDockerfile(repoRoot)`. Otherwise it pulls `ghcr.io/pksorensen/anthropic-emulator` at the package's
version.
