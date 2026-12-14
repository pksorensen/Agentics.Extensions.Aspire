# Agentics.Extensions.Aspire.VercelAIGateway

Vercel AI Gateway as an Aspire resource. Under `aspire publish`, and under `aspire start` without an
emulator, it is the real gateway: `https://ai-gateway.vercel.sh`, with its AI Gateway key (`vck_…`) as a
secret parameter. Under `aspire start`, `.RunAsEmulator()` runs a local **Vercel AI Gateway emulator**
instead, so tests of a gateway-backed AI platform cost nothing, need no Vercel account and answer the same
way every time.

## Quick start

```csharp
var vercel = builder.AddVercelAIGateway("vercel")
    .RunAsEmulator(e => e
        .WithBalance(5.00)                   // a hobby team's grant; at 0 every call is 402
        .WithRequestsPerMinutePerModel(5)    // the free tier's limit; 0 turns it off
        .WithPort(7772));                    // pin the port when a URL must be a string at build time

builder.AddProject<Projects.Api>("api")
    .WithReference(vercel);   // AI_GATEWAY_API_KEY, AI_GATEWAY_BASE_URL (…/v1), AI_GATEWAY_ANTHROPIC_BASE_URL, AI_GATEWAY_EMULATOR
```

Real gateway: set `Parameters:vercel-key` (an AI Gateway key from the Vercel dashboard) in user secrets or
the deployment. Under the emulator the parameter is seeded instead: the key is generated on the first run and
kept in `.local/vercel-ai-gateway/{name}/credentials.json` beside the AppHost, so it stays the same between
runs. It opens the local emulator and nothing else.

More keys of the same team, for a platform's key pool:

```csharp
var poolB = vercel.AddKey("pool-b");   // secret parameter vercel-key-pool-b; seeded when emulated
```

### Behind the AI platform

`Agentics.Extensions.Aspire.AI` takes the resource itself, real or emulated, and reads the URL and the keys
from it when the platform starts (endpoint expressions, so a dynamic port and a containerised platform work):

```csharp
var vercel = builder.AddVercelAIGateway("vercel").RunAsEmulator();
ai.WithVercelAIGateway(vercel, v =>
{
    v.UpstreamKeys = VercelUpstreamKeys.Pool(vercel.AddKey("pool-b"));   // or leave Shared, the default
    v.Models(m => m.Add("chat-fast", "openai/gpt-5-mini").Embeddings("embed", "mistral/mistral-embed"));
});
```

The platform adopts the emulator's catalogue at start (prices, context window, eligibility) as it does the
real gateway's, and waits for the emulator.

A key per registration takes a Vercel account access token, which the resource holds with `WithAccountToken()`
(`Parameters:vercel-account-token`; under `RunAsEmulator` the emulator makes one up and accepts only it):

```csharp
var vercel = builder.AddVercelAIGateway("vercel").WithAccountToken().RunAsEmulator();
ai.WithVercelAIGateway(vercel, v =>
{
    v.UpstreamKeys = VercelUpstreamKeys.PerRegistration(budgetUsd: 5);   // WithAccountToken is implied here
    v.Models(m => m.Add("chat-fast", "openai/gpt-5-mini"));
});
```

## The settings a platform needs

| Setting | Real | Emulator | From the resource |
| --- | --- | --- | --- |
| OpenAI-compatible base URL | `https://ai-gateway.vercel.sh/v1` | `http://localhost:{port}/v1` | `vercel.Resource.BaseUrl` (`ReferenceExpression`) |
| Anthropic base URL (the root) | `https://ai-gateway.vercel.sh` | `http://localhost:{port}` | `vercel.Resource.RootUrl`, or `RootUrlLiteral` (string; null on a dynamic port) |
| Key | `Parameters:vercel-key` | seeded | `vercel.Resource.ApiKey`; pool keys in `vercel.Resource.Keys` |
| Account token (`WithAccountToken`) | `Parameters:vercel-account-token` | made up, `emu_acct_…` | `vercel.Resource.AccountToken` |
| Account API | `https://api.vercel.com` | the emulator's root (same port) | `vercel.Resource.AccountApiUrlLiteral` (null on a dynamic port) |

## Emulator knobs

All on `RunAsEmulator(e => …)`. The defaults are a free-tier (hobby) team as measured.

| Method | Default | Effect |
| --- | --- | --- |
| `WithBalance(usd)` | 5.00 | The team's credit. Every call is billed at the catalogue's list price. |
| `WithPaidPlan()` | off | Every model, ZDR and the spend report open; no per-model rate limit. |
| `WithRequestsPerMinutePerModel(n)` | 5 | Team-wide, per model, sliding minute; 429 with a computed `Retry-After`. 0: off. |
| `WithPaidOnlyModels(ids…)` | `anthropic/claude-haiku-5.5`, `openai/text-embedding-3-small` | 403 "Free tier users…" on the free tier. Empty: none. |
| `WithSpendReport()` | off | `GET /v1/report` answers spend per `ai-reporting-user` instead of 403. |
| `WithKeyBudget(keyName, usd)` | none | A key past its budget answers 402 `quota_for_entity_exceeded`. |
| `WithKeyActivationDelay(ms)` | 0 | A key minted through `/v1/api-keys` answers 401 for this long. Live: usable at the first try, 0.9–1.3 s after the mint. |
| `WithKeyRevocationDelay(ms)` | 0 | A key deleted through `/v1/api-keys/{id}` keeps answering for this long. Live: 66–77 s. |
| `WithModel(id, …)`, `WithOnlyAddedModels()` | 7 models | Add to, replace in, or replace the built-in catalogue. |
| `WithAttributionWriteCost(usd)` | 0.000075 | Added to a call carrying `ai-reporting-user`/`ai-reporting-tags`. |
| `WithGenerationLookupDelay(ms)` | 0 | `GET /v1/generation` answers 404 "Usage event not found" for this long. |
| `WithStreaming(chunk, delayMs)` | 16, 0 | Characters per delta and the pause between them. |
| `WithPort`, `WithDataDir`, `WithInMemoryState` | dynamic, `.local/…`, persisted | |
| `FromSource(csproj)`, `FromDockerfile(repoRoot)`, `WithImage(image, tag)` | `ghcr.io/pksorensen/vercel-ai-gateway-emulator:{package version}` | How the emulator runs. |

**Test knobs** (`/_emulator`, unauthenticated, no real counterpart):

- `GET/POST /account`: balance, `freeTier`, `spendReport`, `requestsPerMinutePerModel`.
- `GET /keys` (name and 12-character prefix only), `POST /keys/{name}`: `budget`, `clearBudget`, `revoked`, `resetSpend`.
- `GET/DELETE /requests`: every inference request as the gateway received it: key name, body model, `ai-model-id`,
  fallback lists, `providerOptions.gateway`, served model, status, `ai-reporting-user`/`-tags`, and the headers
  (without `authorization` and `x-api-key`). This is how a test proves a platform kept a caller's steering away from the gateway.
- `GET /generations`, `GET/POST/DELETE /faults` (`{status, model?, type?, message?, count, retryAfterSeconds?}`).
- Body triggers for platform tests: `[[vercel:402]]`, `[[vercel:402-budget]]`, `[[vercel:429]]`, `[[vercel:500]]`,
  `[[vercel:other-model]]` (the gateway answers with another model than the one asked for).

Spend (team and per key) and per-user spend persist in `state.json` in the data directory unless
`WithInMemoryState()` is used. Budgets come from the AppHost at every start, and a key revoked through
`/_emulator/keys` is valid again after a restart. `credentials.json` remembers each key name's value so a copied
key stays the same between runs; only the keys the AppHost declares now (`default` plus `AddKey`) are accepted.

## What is emulated, what is measured, what is not

Sources: the live measurements against the real gateway on a hobby team, 2026-12-13/14, written up in the
workspace notes (not part of this repository) `vercel-findings.md` (§3 "Measurements this round", §5 "Remaining fails and limits") and
`vercel-live-measurements.md` ("Measurements", "Findings"), with the raw captures beside them. "Measured" means
seen live; "documented" means taken from Vercel's documentation or the platform's own fake gateway because a
hobby team could not show it.

| Behaviour | Emulated | Source |
| --- | --- | --- |
| `GET /v1/models`: public, `creator/model` ids, `pricing`, `type`, `context_window`, `max_tokens`, `zdr`, `no_training`; `tags`/`regions` left out when absent | yes, 7 real ids with their measured values | measured (534 models listed) |
| `GET /v1/models?include_availability` with a key: `model_eligibility` per model | yes; plan-restricted models `ineligible`/`plan_restricted` | measured (271 eligible / 263 ineligible); reason string from the fake |
| `POST /v1/chat/completions`, plain and streamed: `gen_` id (also top-level `generationId`), `provider_metadata.gateway` (routing, cost) on the message, `logprobs: null`, `system_fingerprint`, usage with `cost`, `market_cost`, `gateway_cost`, `is_byok`, `cost_details`, token details | yes | measured |
| Chat stream: role chunk, content chunks, finish chunk with usage, `[DONE]`; `X-Generation-Id` header | yes | measured |
| `POST /v1/responses`: usage without cost fields; stream event sequence | yes | measured |
| `previous_response_id` accepted and not recalled | yes | measured |
| `POST /v1/messages` (Bearer or `x-api-key`), plain and streamed; usage input/output only | yes, text block only | measured |
| `POST /v1/messages/count_tokens` | yes (≈ 4 characters a token) | measured (served) |
| `POST /v1/embeddings`: usage `prompt_tokens`/`total_tokens` only; 1024 dimensions on mistral-embed | yes, deterministic unit vectors | measured |
| `ai-model-id` header wins over the body's model; the answer names the steered model | yes | measured |
| Top-level `models` fallback when the primary does not exist | yes | measured |
| `providerOptions.gateway.models` fallback | yes, same rule | documented |
| 403 `no_providers_available` / `RestrictedModelsError` "Free tier users do not have access to this model…", with the failed routing attempt in `providerMetadata` | yes, configurable list | measured (chat, Messages, embeddings) |
| Free tier: 5 requests a minute per model, then 429 `rate_limit_exceeded` / `RateLimitExceededError` with `Retry-After` and the failed routing attempt in `providerMetadata` | yes, team-wide sliding window, `Retry-After` computed from it; configurable, 0 = off | measured (body and header); whether the window is per key or per team was not measured |
| 402 `insufficient_funds` (no credit) | yes | documented; never seen live |
| 402 `quota_for_entity_exceeded` (key budget spent): OpenAI-shaped `{error:{message,type}}` on every path including `/v1/messages`, no `code`, no `param`, no `Retry-After`; checked at admission only (a request admitted under the budget runs to the end, streamed or not, so a key overshoots by up to one request); a raised budget reopens the key at the next request | yes, the measured message | measured 2026-12-14 (a $1 key spent to $1.065; spend shows 4–10 s late at Vercel, at once here) |
| Account API (`api.vercel.com`, account access token): `GET /v2/teams`; `GET /v1/api-keys` (`id`, `name`, 6-character `partialKey`, `purpose`, `teamId`, `projectId`, `expiresAt`, `activeAt` = `createdAt` in ms, `metadata.spendAttribution`, `quota` when budgeted; `quotaEnrichment: "ok"`); `POST /v1/api-keys` `{purpose, name, aiGatewayQuota:{limitAmount ≥ 1, refreshPeriod}}` → `{apiKeyString, apiKey}`; `PATCH /v1/api-keys/{id}/quota` (`limitAmount`, `refreshPeriod`, `active`); `PATCH /v1/api-keys/{id}` (name, metadata); `DELETE` → 204, gone from the list at once | yes; seeded keys are listed too, with stable ids | measured 2026-12-14; error bodies (400/403/404) are the emulator's own, Vercel's wording was not captured |
| `quota.active: false` switches the budget off, not the key | yes | measured |
| A minted key works within about a second; a deleted key keeps working 66–77 s | yes, with `WithKeyActivationDelay`/`WithKeyRevocationDelay` (default 0) | measured 2026-12-14 |
| Gateway headers on every answer: `Server: Vercel`, `x-vercel-id`, `x-vercel-cache`, `x-matched-path`, `cache-control`, CORS lists, HSTS | yes | measured |
| `ai-reporting-user`/`ai-reporting-tags`: recorded per request, `surcharge_cost` and `reporting_tag_write_cost` 0.000075 added | yes | measured |
| `GET /v1/credits`: `balance`, `total_used` as strings, `token_pass: null` | yes, falling with every call | measured |
| `GET /v1/report`: 403 "Spend report access requires a paid plan…" | yes, default | measured |
| `GET /v1/report` success, grouped by user | yes when `WithSpendReport()` | documented; never seen live |
| `GET /v1/generation?id=`: 404 "Usage event not found" right after the call, then the record | yes, delay configurable | measured |
| ZDR on the free tier: 403 `permission_denied` / `ZdrUnauthorizedError`; a region the model lacks: 400 `NoInferenceEndpointProvidersError` | yes | measured (refusals only; ZDR or region success never seen) |
| Pool failover between keys | the emulator's keys are independent (budget, revocation), so a platform's failover can be exercised | never seen live |

**Not emulated:**

- The rest of the account API (projects, members, user-scoped tokens, `expiresAt`, leak detection) and
  `refreshPeriod` resets: a `daily`/`weekly`/`monthly` budget is stored and listed but its spend never resets here.
- Real model output, tool calls, reasoning and `thinking` blocks: every answer is a deterministic text,
  "Emulated reply from {model}." On the real gateway, gpt-5-mini on `/v1/messages` answers with a `thinking`
  block whose signature names the serving cloud; the emulator does not reproduce it.
- Scenario playback (the Foundry/Hetzner emulators' YAML scenarios).
- The routing block is a simplified copy of the measured one: one model attempt, no `clientSessionId`, timings
  or status codes per provider attempt, and the serving provider's own metadata (for example the reasoning
  context of the cloud that served it) is left out. A fallback shows only the model that answered.
- Billing fields on chat usage only, as measured; Responses, Messages and embeddings usage carry token counts.
- Image models and other surfaces (`/v1/images`, video, the AI SDK's `/v3/ai` protocol).
- The other 527 catalogue entries, `input_tiers`/`output_tiers` pricing, `released` dates per model.
- Provider routing options other than fallbacks (`order`, `only`, BYOK credentials): accepted and ignored.
- OIDC authentication with a Vercel deployment token; only AI Gateway keys are accepted.
