# Agentics.Extensions.Aspire.AI

An AI platform in your AppHost, and the one verb that connects an app to it.

The platform speaks **ai-platform/1 (Draft 1)**: discovery at `/.well-known/ai-platform`, sign-in
through an OAuth device flow, a control plane at `/api/v1` (projects, apps, stages, keys) and an
OpenAI-compatible data plane at `/openai/v1`. Locally it runs as an emulator in front of the
Foundry emulator from `Agentics.Extensions.Aspire.Foundry`.

> **Slice 1 runs from source.** The container image that `RunAsEmulator()` falls back to
> (`ghcr.io/pksorensen/ai-platform-emulator:<package version>`) is built by the release workflow,
> but no release has published it yet, and the AI and Foundry packages are not on nuget.org yet.
> Until they are, run the emulator from a checkout of this repository with
> `o.SourceProject = "<path>/src/AIPlatform.Emulator/AIPlatform.Emulator.csproj"` (or
> `o.DockerfileContext = "<repo root>"`), as `samples/ai-platform/apphost` does. That sample is the
> tested way in.

```csharp
var foundry = builder.AddFoundryEmulator("foundry")
    .WithAccount("tangkraft-se", a => a.WithKeys("tangkraft-local-account-key").WithDeployment("gpt-5.1"));

var ai = builder.AddAIGateway("ai")
    .RunAsEmulator(o =>
    {
        o.HostPort = 7300; o.Name = "Tangkraft AI"; o.Operator = "Tangkraft IT";
        // From source until the image is published (see above); omit to pull the image.
        o.SourceProject = "../Agentics.Extensions.Aspire/src/AIPlatform.Emulator/AIPlatform.Emulator.csproj";
    })
    .WithFoundry(foundry, "tangkraft-se", m => m
        .Model("chat-eu", "gpt-5.1", "gpt-5.1", ["SE"])
        .Default("chat", "chat-eu"))
    .WithUser("mikkel.lund@tangkraft.test", "Mikkel Lund")
    .WithUser("anders.berg@tangkraft.test", "Anders Berg", admin: true);

builder.AddProject<Projects.Chatbot>("chatbot")
    .WithAIPlatform(ai, "home", r => r.Role("chat"));
```

## Hetzner as the model source: `WithHetzner`

Hetzner's Inference API (`https://inference.hetzner.com`, EU data centres of Hetzner's own) on both surfaces:
`/openai/v1` (Chat Completions, Responses, Embeddings) and `/anthropic/v1/messages`. How the platform holds
keys at Hetzner is a toggle:

```csharp
var hetznerKey = builder.AddParameter("hetzner-key", secret: true);        // an inference token
var hetznerApi = builder.AddParameter("hetzner-api-token", secret: true);  // a Hetzner API token, read/write

ai.WithHetzner(hetznerKey, h =>
{
    h.ApiToken = hetznerApi;
    h.UpstreamKeys = HetznerUpstreamKeys.Pool(2);     // or .Shared, or .PerRegistration(eurPerMillionTokens: 0.40m)
    h.Models(m => m.Add("chat-eu", "zai-org/GLM-5.3-Flash")
                   .Add("chat-de", "Aleph-Alpha/Kolibri-1")
                   .Embeddings("embed-eu", "BAAI/bge-m3"));
});
```

| `UpstreamKeys` | What the platform does |
| --- | --- |
| `Shared` (default) | Every request uses `hetznerKey`. No API token. |
| `Pool(n, rotateEvery?, costCap?)` | Mints `n` tokens, spreads requests over them, skips a capped or rate-limited one, rotates new-token-first. |
| `PerRegistration(eurPerMillionTokens?, costCap?)` | One token per registration (1:1); cap = `tokensPerMonth` × price, clamped to 1.00–20000.00 EUR; deleted on suspend and on the last revoke, minted again on resume. |

Tokens the platform mints carry the labels `aip-platform`, `aip-upstream` and `aip-mode` (plus `h.Labels`, whose
keys are checked against Hetzner's label syntax at build time), and it never changes or deletes a token without
them. Reconcile keeps only what the current mode uses: flip the toggle (or lower the pool size) and the platform
deletes its own tokens of the earlier mode, also in `Shared` when `h.ApiToken` is still set. `aip-platform` is
derived from the platform's data directory (or `h.Instance`) and must be unique per running platform; a platform
whose data directory was lost cannot see its old tokens, so delete those in the Hetzner Console. Hetzner allows 20
tokens per account; at the limit a request answers `502` with a clear message, not a `500`, and the platform waits a
minute before asking Hetzner again. A used-up cost cap is the registration's own limit only in `PerRegistration`
mode, where it answers `429 token_limit_exceeded` (`tokensPerMonth`); in `Shared` and `Pool` mode the cap is the
operator's, so it answers `503` with `Retry-After` and names no protocol limit (spec §9.7 limits are per
registration). The cap's wording is not yet captured live, and a pool parks a token only once Hetzner's numbers
confirm the cap is spent. A catalogue entry Hetzner does not serve is a `502`, never `invalid_credential`, and costs no Hetzner API
call. Answers and error bodies name the caller's model alias. Models default to geography `EU`.

**A Hetzner key never reaches a consumer** (credential, discovery, error body, log, header): apps get `aip_` keys
only. Exposing upstream keys is an open question for spec Draft 3 and is not implemented.
`samples/ai-platform/hetzner` is a runnable demo. The older `WithHetzner(key, m => m.Model(...))` overload stays:
a chat-only upstream with no key management.

## OpenAI as the model source: `WithOpenAI(apiKey, o => …)`

OpenAI (`https://api.openai.com/v1`: Chat Completions, Responses, Embeddings; there is no Messages API) with the
same toggle for how the platform holds OpenAI keys:

```csharp
var openAiKey = builder.AddParameter("openai-key", secret: true);         // a project key (shared mode only)
var openAiAdmin = builder.AddParameter("openai-admin-key", secret: true); // an organisation admin key, sk-admin-…

ai.WithOpenAI(openAiKey, o =>                       // null instead of openAiKey when the platform mints every key
{
    o.AdminKey = openAiAdmin;
    o.UpstreamKeys = OpenAIUpstreamKeys.PerRegistration(usdPerMillionTokens: 2.00m);   // or .Shared, .Pool(2), …
    o.Models(m => m.Add("chat-fast", "gpt-6.1-terra")
                   .Add("chat-big", "gpt-6.2-sol")
                   .Embeddings("embed", "text-embedding-3-small")
                   .Default("chat", "chat-fast"));
});
```

| `UpstreamKeys` | What the platform does |
| --- | --- |
| `Shared` (default) | Every request uses `openAiKey`. No admin key. |
| `Pool(n, rotateEvery?, spendLimitUsd?)` | `n` service accounts with one key each in one platform project; spreads requests, skips a rate-limited key, parks a key whose own spend limit OpenAI reports as `enforcing`, rotates new-key-first. |
| `PerRegistration(usdPerMillionTokens?, spendLimitUsd = 10)` | One service account and key per registration (1:1) with a monthly hard spend limit of `tokensPerMonth` × price, in whole US cents rounded up; deleted on suspend (OpenAI cannot disable a key) and on the last revoke, minted again on resume; a grant change puts a drifted limit back. |
| `ProjectPerRegistration(usdPerMillionTokens?, spendLimitUsd?)` | One OpenAI project per registration, its model allowlist the grant and its rate limits the registration's; one service account per credential. A spend limit only from price × `tokensPerMonth` or an explicit `spendLimitUsd`, else none. Projects can only be archived, never deleted: each registration leaves one behind. This is what `WithOpenAIProjects` declares. |

**Flipping the toggle** on the same data directory strands nothing, but only while the platform runs. Its first
maintenance pass (the key loop starts it at once, beside the first requests; until it has run, a credential's old
key, still valid at OpenAI, may carry a request, which the platform's own grant check still covers) deletes the
service accounts an earlier mode left in the platform project (at once when they are recorded for that mode; an
unrecorded one with the platform's prefix once it is two minutes old, on the first loop turn after that), revokes every credential's project-mode key (and archives that project when the platform
created it), and clears the credentials' old keys so the current mode mints its own. Projects adopted from state
written before the platform recorded what it creates are managed but never archived.

Pool and per-registration keys live in one project the platform creates (`aipp-{instance}-{upstream}`, allowlisted to
the catalogue's models), or in an operator's project (`o.ProjectId = "proj_…"`), whose model permissions and rate
limits the platform then never changes. **OpenAI projects and service accounts carry no labels**, so ownership is the
platform's own record: it changes or deletes only what it created, as recorded in its data directory or named by a
credential's own key reference, re-reads the name first, never adopts a project by name, and never touches users, invites, admin keys or organisation settings.
A platform whose data directory was lost cannot see its old service accounts: delete them in the OpenAI dashboard.
The admin key itself is organisation-wide, so give the platform an organisation of its own where that matters.

Errors are classified by OpenAI's codes: a model the key may not use (`404`/`403 model_not_found`) is a `502`; a
`429 insufficient_quota` or a spend-limit refusal is `429 token_limit_exceeded` (`tokensPerMonth`) when the key or
project is one registration's (`PerRegistration`, `ProjectPerRegistration`), and `503` with `Retry-After` and no
protocol limit in `Shared` and `Pool` mode, where it is the operator's budget or the organisation's credit (an
organisation out of credit in a per-registration mode still reads as the registration's limit); any other `429`
is the platform's own `429` with OpenAI's `Retry-After`. Relayed error bodies lose anything key-shaped (`sk-…`, also
OpenAI's masked `sk-svcac*******abcd`) and organisation and project ids. `GET /api/v1/admin/upstreams/openai/native-usage`
gives admins month-to-date usage and cost per platform key (from `/organization/usage/*` and `/organization/costs`).

**An OpenAI key never reaches a consumer**: apps get `aip_` keys only. Exposing upstream keys is an open question
for spec Draft 3 and is not implemented. `WithOpenAI(key, m => m.Model(...))` stays: a plain upstream with no key
management.

## Vercel AI Gateway as the model source: `WithVercelAIGateway`

Vercel AI Gateway (`https://ai-gateway.vercel.sh`) puts hundreds of models from many creators behind one key, as
`creator/model` ids, on both surfaces: `/openai/v1` (Chat Completions, Responses, Embeddings) and
`/anthropic/v1/messages`. How the platform holds keys there is a toggle:

```csharp
var vercelKey = builder.AddParameter("vercel-key", secret: true);      // an AI Gateway key (vck_…)
var vercelKey2 = builder.AddParameter("vercel-key-2", secret: true);   // only for a pool

ai.WithVercelAIGateway(vercelKey, v =>
{
    v.UpstreamKeys = VercelUpstreamKeys.Pool(vercelKey2);   // or .Shared (default)
    v.Attribution = true;                                   // ai-reporting-user = the registration id
    v.Models(m => m.Add("chat-fast", "openai/gpt-5-mini")
                   .Embeddings("embed", "openai/text-embedding-3-small"));
});
```

| `UpstreamKeys` | What the platform does |
| --- | --- |
| `Shared` (default) | Every request uses `vercelKey`. |
| `Pool(extraKeys…)` | Spreads requests over `vercelKey` and the extra keys (operator-made, e.g. one per budget); a key the gateway refuses (401) or whose budget is spent (402) is skipped for a while and the request goes to the next. Rotating is the operator's: new key at Vercel, change the parameter, restart. |
| `PerRegistration(usdPerMillionTokens?, budgetUsd = 10, readySeconds = 3, keyPrefix = "aipp-")` | One AI Gateway key per registration, minted through Vercel's account API (`v.AccountToken`, a Vercel account access token, not an AI Gateway key) and shared by the registration's credentials. Named `{keyPrefix}{instance}-{upstream}-{project}.{app}.{stage}-{time}`; the platform deletes only keys with its own `{keyPrefix}{instance}-{upstream}-` prefix (`v.Instance`, default derived from the platform's secret). Budget (`aiGatewayQuota.limitAmount`, at least 1 USD): with a price, the registration's `tokensPerMonth` at that price (spent: 429 `token_limit_exceeded`, the registration's own limit, spec §9.7); without, `budgetUsd` a month (spent: 503 `upstream_budget_exhausted` with `Retry-After`, the operator's). A mint answers `readyAt` (`readySeconds` on; before it 503 `credential_not_ready`). Revoking the last credential, or suspending the registration, deletes the key; the platform refuses the credential itself at once, because a deleted key keeps working at Vercel for 66–77 s (measured). Resume mints a new key whose budget continues the month's spend. Every `reconcileSeconds` (300) keys of this instance that no credential refers to are deleted. |

Measured on 2026-12-14 against a real team: a new key works within 1.3 s; a spent budget is 402
`quota_for_entity_exceeded`, checked at admission only, so a key overshoots by up to one request (a $1 key ended at
$1.065); raising the budget reopens the key within about a second.

The data plane is always full, because the gateway takes routing instructions from the request body and its
headers: a caller's `providerOptions.gateway` (fallback models, provider order, request-scoped keys, region,
retention and training options), the top-level `models` fallback list, `provider` and `provider_options` are the
platform's `400` naming the member (see [what a caller may not ask for](#what-a-caller-may-not-ask-for)), `user` and
`safety_identifier` (labels in Vercel's spend report, billed there) are removed, and of the caller's headers only
`anthropic-version`, `anthropic-beta` and `accept` are forwarded (the gateway takes the model from an
`ai-model-id` header over the body's `model`, and lists some thirty more control headers). A grant names the only
model a caller can reach; an answer whose routing block names another model is refused with `502 model_unavailable`,
and a stream on which it shows after relaying began ends with the surface's error event instead of completing.
Answers lose the gateway's routing metadata (`provider_metadata`, `providerMetadata`, `generationId`), the
billing members of `usage` (`cost`, `market_cost`, `gateway_cost`, `surcharge_cost`, `reporting_tag_write_cost`,
`is_byok`, `cost_details`; token counts stay), the gateway's `gen_…` id (replaced by a platform id of the surface's
shape), every response header but `Content-Type`, `Retry-After` and `Cache-Control` (so no `Server: Vercel`,
`X-Matched-Path`, `X-Generation-Id` or the gateway's CORS), the serving provider's name in error messages and
anything shaped like a `vck_` key.

`v.InferenceRegion` (`eu`, `us`, `au`, `jp`), `v.DisallowPromptTraining` and `v.ZeroDataRetention` go on every
request, and the region is the models' published geography (unpinned: `unknown`, which lies within only a `global` boundary). The emulator's default project
boundary is `EU`, so with no region pinned a registration for a Vercel model is denied (`boundary.unmeetable`):
either widen it (`RunAsEmulator(o => o.DataBoundary = ["global"])`) or pin `eu` and pick models whose providers
serve the EU (the catalogue's `regions`; `openai/gpt-5-mini`, for one, lists none, and pinned it stops the
platform at start). At start the platform checks each
model against the gateway's catalogue (`v.AdoptCatalog`, default on): an unknown id (`v.UnknownModels = Warn` to
only warn), a chat id that is not a language model, or a region or retention the model's providers do not offer
stops the platform. Context window, limits, price per token and availability on the account go to
`GET /api/v1/admin/upstreams/{id}/native-usage` with each key's credit balance (`/v1/credits`); prices stay out of
discovery (spec §14.1). Vercel's spend report is asked only with `v.SpendReport` (Pro plan, billed per query).

A model the account's plan does not cover (free tier: `403 no_providers_available`), an unknown id and a region no
provider serves are a `502` that the model is not served, never `invalid_credential`. A refused key is a `502` once
in shared mode. No credit left or a spent key budget (402) is the account's, not a registration's limit: a pool
moves to another key, and otherwise the answer is `503` with `Retry-After` (5 minutes; `v.BudgetRetrySeconds`) and
no `token_limit_exceeded` or `ai-platform-limit` (spec §9.7 limits are per registration). A rate limit keeps the
gateway's `Retry-After`.

**A Vercel key never reaches a consumer**: apps get `aip_` keys only. The older
`WithVercelAIGateway(key, m => m.Model(...))` overload stays: a chat-only OpenAI-compatible upstream with no
provider behind it.

## Scaleway Generative APIs as the model source: `WithScaleway`

Scaleway Generative APIs (`https://api.scaleway.ai/v1`, or `/{project_id}/v1` for a key whose policy covers one
Project) serves open models from Paris over Chat Completions, Responses (stateless, function tools only) and
Embeddings. It has no Anthropic Messages API. Every model is published as `FR` with attestation `declared`:
Scaleway documents its Serverless models as hosted in Paris, and the platform pins nothing on the request. Scaleway
reserves adding other European locations with notice (it guarantees "Europe", which is wider than the EU), so the
geography holds until that notice. At start the platform refuses a Scaleway model whose geography does not contain
France.

```csharp
var scwKey = builder.AddParameter("scw-secret-key", secret: true);     // an IAM API key's secret key (a UUID)
var scwKey2 = builder.AddParameter("scw-secret-key-2", secret: true);  // only for a pool

ai.WithScaleway(scwKey, s =>
{
    s.UpstreamKeys = ScalewayUpstreamKeys.Pool(scwKey2);   // or .Shared (default)
    s.ProjectId = "<project id>";                          // optional: /{project_id}/v1
    s.Models(m => m
        .Add("chat-eu", "mistral-small-3.2-24b-instruct-2506", protocols: ["openai.chat", "openai.responses"])
        .Embeddings("embed-eu", "bge-multilingual-gemma2"));
});
```

Or from an `AddScaleway(...)` resource (`Agentics.Extensions.Aspire.Scaleway`), real or `RunAsEmulator`, whose URL,
Project and keys are read at start: `ai.WithScaleway(scaleway, s => …)`. A chat model speaks Chat Completions
unless `protocols` adds `openai.responses`; `anthropic.messages` is refused in the AppHost.

| Mode | What the platform does |
| --- | --- |
| `Shared` (default) | Every request uses the one secret key. |
| `Pool(extraKeys…)` | Spreads requests over the keys; a key Scaleway refuses (403) is skipped for `s.KeyRejectedSeconds` and the request goes to the next. A 423 or 429 is not retried on another key and skips none: no payment method, a limit of 0, the Organization's quota and the Project's rate limit apply to every key in the Project alike. |
| `PerRegistration(readySeconds = 1, keyPrefix = "aipp-", keyLifetimeHours?)` | One IAM application and API key per registration, minted with `s.AdminKey` (an IAM API key's secret key that may manage IAM; measured with `IAMManager`) and shared by the registration's credentials. Needs the Project (`s.ProjectId`, or the resource's `WithProjectId`). Named `{keyPrefix}{instance}-{upstream}-{project}.{app}.{stage}-{time}`, at most 64 characters (a long registration is shortened and hashed); the platform touches only names with its own `{keyPrefix}{instance}-{upstream}-` prefix (`s.Instance`, default derived from the platform's secret). The applications join one group, `…-group`, whose one policy grants `GenerativeApisModelAccess` on the Project: per registration an application, a membership and a key, never a policy (an Organization holds 50 policies). The order is application, membership, key, because a key presented before its permission exists was measured to be refused for up to 13 s after. A mint answers `readyAt` `readySeconds` on (measured: a new key works on its first call, 0.2–0.6 s after). A key expires after `keyLifetimeHours`, or at the Organization's maximum (one year); one that is gone or about to expire is minted again. Revoking the last credential, or suspending the registration, deletes the application (its key and membership go with it); the platform refuses the credential itself at once, because a deleted key keeps answering at Scaleway for about 60 s (measured). Every `reconcileSeconds` (300) applications of this instance that no credential refers to are deleted once older than 2 minutes; outside this mode they are all deleted, and then the group and its policy. |

**No cap per key at Scaleway.** Scaleway has no spending limit per API key (billing alerts only alert), so in
`PerRegistration` the platform's own limits are the only cap on a registration, and Scaleway never answers
`upstream_budget_exhausted`. The consumption limits of the Project (a rate limit and a daily or monthly token
budget per model, uniform for every key) are a backstop; a budget of 0 is documented as 423, which is the
platform's `503`. An Organization holds 100 applications and 100 API keys by default (the platform's own keys
included): a mint Scaleway refuses for its quota is `503 upstream_capacity_exhausted`, and the application made
before the refusal is deleted again.

Errors as the platform reads them: a 403 (a bad key and a key without the permission answer the same, measured;
a Project the key cannot use is documented to answer it too) is the platform's `502`, never the caller's
`invalid_credential`; a 422 for an unknown or missing model (by its documented wording) or `route_not_supported` is
a `502` "does not serve this model", and any other 422 is relayed as the caller's; a 423 "Model Locked" is the
account's, so `503` with `Retry-After` (5 minutes by default); a 429 keeps its `Retry-After`. Both error shapes
Scaleway documents are read. Scaleway documents that it may send a retired model id to an alternative model; an
answer whose `model` is not the id asked for is refused with `502` (streamed: every event is checked, and a
mismatch on the first one is a whole `502`, spec §9.4). Scaleway documents no routing, region or retention member, so the request rules
are the protocol's baseline below. Answers lose `server`, `x-request-id` and the `x-ratelimit-*` headers (they
describe the operator's Project). A secret key is a bare UUID, so the platform removes the exact key values and the
Project id from relayed errors rather than anything UUID-shaped. The full data plane only: the passthrough plane would relay
Scaleway's model id in place of the caller's, so the provider refuses it at start. The older `WithScaleway(key, m => m.Model(...))`
overload stays: a chat-only OpenAI-compatible upstream with no provider behind it, so none of the above applies
there and its geography is only what the AppHost declares.

## What a caller may not ask for

Some request members change where a request is processed, what the model service keeps, what it costs, how it is
routed or who it is billed to. The platform checks them on every upstream and on both data planes, before the
request leaves. **A caller who asks for something the platform does not allow gets the platform's `400` naming the
member** (code `field_not_allowed`: `error.code` and `error.param` on the OpenAI surfaces, a message beginning
`"field_not_allowed: <member>: …"` on the Anthropic surface;
a ruled member named twice is `invalid_request`). A member below the top level is named by its path as it was
sent, `messages[0].content[1].cache_control.ttl`, `tools[2].type`. The platform never quietly drops or rewrites what the caller
explicitly asked for. It only fills in a member the caller left out, and removes an end-user id: an attribution
member changes nothing about how the request is processed, and the standard SDKs and coding CLIs send one on their
own (Claude Code sends `metadata.user_id` on every request, the OpenAI SDKs send `user` whenever the application
sets it), so refusing it would refuse them.

| Protocol | Member | The platform's rule | Why |
| --- | --- | --- | --- |
| Responses | `store` | `false`, sent when absent | OpenAI and Azure store a response for 30 days by default |
| Responses | `background` | only `false` | the response is kept at the service until it is collected |
| Responses | `previous_response_id`, `conversation`, `prompt` | refused | state stored at the model service, shared by every registration on the upstream's key |
| Chat, Responses | `service_tier` | `auto` or `default` | `flex`, `scale` and `priority` change price and processing |
| Chat | `store` | only `false`, nothing added | stored completions are opt-in |
| Chat | `data_sources` | refused | Azure OpenAI then reads a search index or database the caller names |
| Messages | `speed` | only `standard` | fast mode is premium-priced |
| Messages | `service_tier` | `auto` or `standard_only` | Priority Tier capacity is the operator's commitment |
| Messages | `inference_geo` | Anthropic: `us` when the model is declared `US` (sent when absent), `global` when declared `unknown` (unpinned; Draft 3 never publishes `global` as a geography, and a declared `global` is read as `unknown`); everywhere else refused | US-only inference is 1.1× and must match the published geography |
| Messages | header `anthropic-beta` | every value on the platform's allow-list, or the request is refused; an allowed list travels unchanged. Default list: `claude-code-20250219`, `interleaved-thinking-2025-05-14`, `fine-grained-tool-streaming-2025-05-14`, `token-efficient-tools-2025-02-19`, `context-management-2025-06-27`, `thinking-token-count-2026-05-13`, `advanced-tool-use-2025-11-20` (what Claude Code 2.1.347 sends on its first request); replace it with `WithAnthropicBetas(...)` (no values: none), or per Anthropic upstream with `AllowBeta` | a beta flag can switch on a longer cache lifetime, files stored at the upstream, server-side tools that reach addresses the caller names, or another price class (spec Draft 3 §9.1) |
| Chat, Responses | `user`, `safety_identifier` | removed, always, on both planes | an end-user id reported to the model service: a caller could name a person to a third party (spec Draft 3 §9.10 rule 3) |
| Messages | `metadata.user_id` | removed, always, on both planes (`metadata`'s other members stay) | as above |
| Messages; at Anthropic also its OpenAI compatibility endpoint | `user_profile_id` | removed, always, on both planes | the platform's own attribution: with no `anthropic-user-profile-id` header the API would use a caller's value, so a caller could put usage on another profile |
| Vercel | `providerOptions.gateway`, `models`, `provider`, `provider_options` | refused, always | the gateway's routing, region, retention and training are the platform's |
| LiteLLM | `fallbacks`, `context_window_fallbacks`, `content_policy_fallbacks`, `router_settings_override`, `guardrails`, `metadata.guardrails`, `tags`, `metadata.tags`, `user_config`, `api_base`, `base_url` | refused, always | routing (a tag can pick a deployment in another region), guardrails and deployments are the proxy's operator's |
| LiteLLM | `api_key`, `vertex_*`, `aws_*` (region, project, credentials), `extra_headers`, `extra_body` | refused, always | a caller's own deployment key, region or raw upstream members |
| LiteLLM | `cache`, `mock_response` | refused (the operator may allow `{"no-store": true}`) | the proxy's cache would keep prompts and answers across registrations; every platform key also carries `cache: no-store`, and a caller's `Cache-Control` header is not forwarded |
| LiteLLM | `metadata.trace_user_id`, `metadata.end_user` | removed, always, on both planes | an end-user id |
| Vercel | `providerOptions.*` (every vendor's options) | refused | per-vendor options include caching, retention and region switches the platform has not judged |
| Vercel | `caching`, `cache_ttl` | only `auto` and `5m` | as Messages' one-hour cache below |
| Chat, Responses | `prompt_cache_retention` | `in_memory`; at OpenAI sent when absent; `24h` only for a model that caches for a day only (`gpt-5.5`, `gpt-5.5-pro`), and that model is refused when its declared geography is not all EU or all US | a 24-hour cache keeps the prompt's key/value tensors at the service, possibly outside the region |
| Chat, Responses | `prompt_cache_options.ttl`, `input[*].content[*].prompt_cache_breakpoint.ttl`, `input[*].output[*].prompt_cache_breakpoint.ttl` | only `30m` | as above |
| Responses | `include[*]`, `context_management[*].type`, `access_programs.cyber` | the eight known `include` values; `compaction`; `standard` | an output, context edit or safety program the platform has not judged |
| Responses | `input[*]` of type `item_reference`, an `input[*].id` on an element without a `type` (or with `type: null`: an item reference may leave its type out), `input[*].content[*].file_id`, `.video_id`, a tool call output's `input[*].output[*].file_id` and `input[*].output.file_id` (function, custom and computer call outputs), `prompt_cache_options.comparison_response_id`, `background_options`, `storage_routing` (always) | refused | state stored at the model service, or routed storage |
| Responses | `tools[*]{type}` | client tools only (`function`, `custom`, `namespace`, `tool_search`, `apply_patch`, `local_shell`, `computer`, `computer_use_preview`, `clock`, and `shell` with `environment.type` `local`); `mcp` (always), `code_interpreter`, `file_search`, `web_search*`, `image_generation`, `programmatic_tool_calling` refused | a hosted tool runs and keeps data at the model service, often outside the region |
| Responses | `input[*].tools[*]{type}` (the tools a `tool_search_output` item hands over) | the same list and families as `tools[*]`, judged on their own: an operator who allows a hosted family allows it on each | the model runs those tools like the request's own |
| Chat | `web_search_options`, `audio`, `messages[*].audio.id`, `messages[*].content[*].file.file_id`; `modalities[*]` only `text`, `image`; `tools[*]{type}` only `function`, `custom` | refused | hosted search, stored audio and files |
| Messages | `cache_control.ttl`, and the same below `system[*]`, `tools[*]` and every content block: `messages[*].content[*]`; a block in a tool result, search result or MCP tool result (`….content[*]`); a block of a document whose source is `content`, at the top or in a tool result (`….source.content[*]`); the text of a search result in a tool result (`….content[*].content[*]`); the document of a web fetch result and its content source (`….content.content`, `….content.content.source.content[*]`) | only `5m` | the one-hour cache is priced 2× and keeps the prompt for an hour |
| Messages | `container`, `mcp_servers` (always), `thread`, `fallbacks` (always), `fallback_credit_token`, `billing_policy` (always), `diagnostics.previous_message_id`, `messages[*].content[*]` of type `container_upload` | refused | state at the service, another account's billing, or another model |
| Messages | `tools[*]{type}` | client tools (no type, `custom`, `bash_*`, `text_editor_*`, `memory_*`, `computer_*`, `tool_search_tool_*`…); server tools `web_search_*`, `web_fetch_*`, `code_execution_*`, `advisor_*`, `mcp_toolset` (always) refused; with `web_search_*` or `web_fetch_*` allowed by the operator, a version dated 2026-02-09 or later needs `allowed_callers: ["direct"]` | a server tool runs at Anthropic (web search: billed per search, possibly outside the region); code execution could call it otherwise |
| Messages | `source.type` on every content block listed in the `cache_control` row (an image or document at the top, in a tool result, in a content source, in a web fetch result) | `base64`, `text`, `content`, `url` | a `file` source is stored state |

On the passthrough plane, which does not rewrite bodies, both are byte edits, as the model name is replaced: a
removed member is deleted together with the comma that joined it, and every other byte reaches the upstream as the
caller sent it (a `metadata` object left empty stays as `{}`; the full plane drops it); a member sent when absent is
inserted at the start of the object. A removed member named twice is still `invalid_request`. `count_tokens` is checked but gets no
inserted member (the API refuses `inference_geo` there). Headers that select an organisation, project, workspace or
user profile (`openai-organization`, `openai-project`, `anthropic-workspace-id`, `anthropic-user-profile-id`, the
gateway's `ai-*` and `x-vercel-*`) never leave the platform.

A member path is a subset of JSONPath: `a.b`, `a[*].b` (every element of an array), `a.*` (every member of an
object), and `tools[*]{type}` / `tools[*]{type=web_search_*}` for the elements of an array by their type. A type list
names what a caller may send (`bash_*` there means `bash_` and a date) and admits nothing it does not name; a family
(`web_search_*`: any type that starts so) refuses or, set by the operator, allows that family. There is no recursive
descent: a `type` or `cache_control` inside a tool's `input_schema` or a tool call's `input` is the caller's data.
`null` counts as absent everywhere. Below the top two levels a rule only refuses or allows; it never edits.

**Published with `PublishAsAzureApiManagement`**, the gateway enforces the same rules itself: the fragment
`aip-request-fields` embeds the baseline (`request-fields.baseline.json`), each registration's product policy carries
what its provider and operator change per model, and one interpreter (compiled and run against the platform's own
check by the test suite) judges the body, refuses an unknown protocol path, and makes the edits on the text. It is
stricter in one place: a member named twice is refused in any object, not only on a ruled path. Never loaded into a
live API Management instance.

The operator changes a rule per upstream, unless the platform sets the member itself ("always" above, and
Anthropic's `inference_geo`): such an attempt stops the platform at start. A rule is keyed by member alone, so on
an upstream that serves several protocols it replaces each protocol's rule of that name (`service_tier` means
different values on Chat and Messages): give `protocols` to keep it to one. The Hetzner row (`store: false` sent on
Responses) is assumed to be accepted by the live service, not measured; an `Allow` rule on `store` with the value
`false`, which stops the platform from adding it, is the way out if it is not. `Strip` and `Forward` are refused at
start for every member in the table above: a member that changes where a request runs, what is kept or what it costs
is relayed under a rule or refused, never removed and never relayed unchecked (spec Draft 3 §9.10 rule 2).

```csharp
ai.WithRequestField("anthropic", "speed", AIRequestFieldAction.Allow, ["standard", "fast"])
  .WithRequestField("openai", "prompt_cache_retention", AIRequestFieldAction.Pin, ["in_memory"],
                    reason: "Tangkraft keeps no prompt cache beyond memory")
  .WithRequestField("openai", "service_tier", AIRequestFieldAction.Allow, ["auto", "default", "flex"], protocols: "openai.responses");
```

`Refuse`, `Strip`, `Allow`, `Pin` and `Forward` (no rule) are the actions (`Strip` removes the member on both planes,
so keep it to a member that changes nothing about processing, such as an end-user id the upstream reads); in the emulator config they are
`upstreams[].requestFields.<member>: { "action", "values"?, "value"?, "protocols"?, "reason"? }`. An operator
rule on a path replaces the baseline's rule of that path whole: a rule on `input[*].id`, for one, applies to every
element of `input`, not only to those without a `type`.

**Coding CLIs and hosted web search.** Hosted search is billed per call, so it is refused by default, and two
coding CLIs send it:

- **Codex CLI** (0.170.0) sends `{"type":"web_search","external_web_access":false}` in `tools` on every turn with
  its default configuration, even to a custom `model_provider`. Every request is then refused (`tools[n].type`).
  A client of the Agent Setup Protocol turns it off in the profile it writes (`pks codex connect` does). Anyone who
  configures Codex by hand sets `web_search = "disabled"` in `~/.codex/config.toml`, or passes
  `-c web_search=disabled`; the request then passes unchanged.
- **Claude Code**'s WebSearch tool is Anthropic's server tool `web_search_20250305`. Only the calls that use it are
  refused.

An operator who pays for search allows the family instead, for example `tools[*]{type=web_search*}` (Responses)
or `tools[*]{type=web_search_*}` (Messages), with the action `allow`.

## Sign-in at an Entra tenant: `WithSignIn`

`WithUser` gives the platform a built-in sign-in page (`/idp`) where picking a name is the
approval. It is the fallback for an AppHost without an identity provider. To sign people in the
way a company does, at Microsoft Entra, wire the platform to the Microsoft tenant emulator from
`Agentics.Extensions.Aspire.MicrosoftTenant`:

```csharp
var tenant = builder.AddMicrosoftTenant("tangkraft.test", "7a4c0000-0000-4000-8000-0000000000a1",
        o => { o.HostPort = 7365; o.AllowUnknownUsers = false; }, name: "tangkraft-id")
    .AddUser("mikkel.lund@tangkraft.test", "Mikkel Lund", "Developer", [])
    .AddUser("anders.berg@tangkraft.test", "Anders Berg", "Platform owner", ["Platform.Admin"]);

var ai = builder.AddAIGateway("ai")
    .RunAsEmulator(o => { o.HostPort = 7300; /* ... */ })
    .WithSignIn(tenant);
```

`WithSignIn` does four things:

- registers two public app registrations on the tenant, one for developer tools (`pks ai`) and one
  for the portal. Their client ids are derived from the tenant id and the platform name, so they
  are the same on every run; set `CliClientId` / `PortalClientId` to choose them;
- takes the platform's people from the tenant's `AddUser` calls. `WithUser` and `WithSignIn`
  cannot be combined. The app role `Platform.Admin` (option `AdminRole`) makes an admin;
- makes the platform wait for the tenant, whose issuer must be fixed (`HostPort` or `PublicUrl`);
- gives every `WithPortal` resource `AIP_PORTAL_CLIENT_ID`, the portal's client id.

The two app registrations are named `{Name} · developer tools` and `{Name} · Home`, which is what
the tenant's "Pick an account" page shows after "Sign in to".

The platform's own pages (the code page, "Signed in", errors) take the tenant's company branding
(`WithCompanyBranding`: accent, logo, background), so the person sees one look from the code page
to the sign-in and back. `RunAsEmulator(o => o.PageNote = "…")` adds one line under every such page,
for example a fictional-demo marker. Without a tenant they keep the neutral look.

The platform then **brokers** the sign-in (ai-platform/1 §7.2). Discovery says `brokered: true`,
`auth.issuer` is the tenant, and the device flow runs at the platform (`/oauth/device/code`,
`/oauth/token`). `pks ai login` shows a code; the verification page sends the person on to the
tenant's own sign-in page, and the tokens that come back are the tenant's own: `aud`
`api://localhost:7300/ai`, scopes `api://localhost:7300/ai/ai.develop` (and `ai.admin`). The
platform validates them against the tenant's keys and never mints a token for a person. A browser
portal signs in at the tenant directly with code + PKCE.

The demo-only headless approval (`POST /x/agentics/demo/device/approve`, `{userCode, username}`)
still works: the platform submits the tenant's sign-in form for that person, server side.

Two things to know: the tenant emulator keeps its signing key and refresh tokens in memory, so
restarting it signs everybody out (`pks ai logout --url <platform>` and `pks ai login` again). And
`pks ai` pins a platform's issuer, so switching an existing platform from `WithUser` to
`WithSignIn` also needs a logout first.

## Setting up coding agents: the Agent Setup Protocol

The emulator also serves the Agent Setup Protocol (ai-platform/1 §8.22), so a client that knows only that
protocol can go from the platform's host name to a working model configuration. It is on by default:

| Path | What it is |
| --- | --- |
| `/.well-known/ai-platform` | has `agentSetup.url` when the rest is served |
| `/.well-known/agent-setup` | the service document |
| `/.well-known/oauth-protected-resource` | issuer, client id and scopes to sign in with |
| `/agent-setup/v1/profiles` | one profile per project of the signed-in person, with the models the project can be granted. Reading it creates nothing |
| `/agent-setup/v1/{project}/credential` | `POST`: a developer key for the app `agent-setup`, stage `dev`, as `{ "value", "expires_at" }`. The first call registers the app; the answer comes when the key works |

The key follows the same rules as one minted under `/api/v1`: the project's grant, `credentialLimits`, suspension
and expiry. A new key never revokes an older one.

Such a client signs in with the code grant, PKCE and a loopback redirect. The developer client `aip-cli` therefore
has the `authorization_code` grant with `http://127.0.0.1:51789/callback`, `:51790` and `:51791`. In that grant it
is refused `ai.admin` and `ai.deploy`. The portal keeps the admin scope, and so does the device sign-in of `aip-cli`,
because administrators' scripts and the samples use it.

**That leaves a risk.** `aip-cli` is a public client id, so anyone can start a device sign-in with it and send a person
the link; `iss` and `resource` do not protect that grant. The device page therefore names the client and the scopes and
says to stop if you did not start a device sign-in yourself. An administrator who approves anyway gives away an admin
token. On a platform for real use, keep administration on a separate client.

**Turn it off** with `RunAsEmulator(o => o.AgentSetup = false)`, or `"agentSetup": { "enabled": false }` in the
emulator's own configuration. The member leaves discovery and the four paths answer `404`. The same happens when the
developer client has no code grant or no loopback address.

**With `WithSignIn`** the tenant owns the client, and the platform cannot see which redirect URIs are registered
there. Agent setup is therefore off until you list the ones that are, exactly as registered:

```csharp
.WithSignIn(tenant, o => o.LoopbackRedirectUris.Add("http://localhost:51789"))
```

### Without an AppHost

The emulator runs on its own from a JSON file. This one has a fake model, so it needs no provider key:

```json
{
  "platform": { "name": "Tangkraft AI", "operator": "Tangkraft IT" },
  "users": [ { "username": "mikkel.lund@tangkraft.test", "name": "Mikkel Lund" } ],
  "upstreams": [ { "id": "fake", "kind": "fake" } ],
  "models": [ { "id": "code-eu", "family": "gpt-5.1", "protocols": ["openai.responses", "openai.chat"],
                "geography": ["SE"], "attestation": "declared", "upstream": "fake", "deployment": "fake-code" } ],
  "tierDefaults": { "code": "code-eu" },
  "seedProjects": [ { "id": "service-desk", "displayName": "Service desk", "owner": "mikkel.lund@tangkraft.test" } ]
}
```

```bash
AIP_EMULATOR_CONFIG="$PWD/platform.json" AIP_DATA_DIR="$PWD/.aip-data" AIP_HOST_PORT=7300 \
  dotnet run --project src/AIPlatform.Emulator --no-launch-profile --urls http://localhost:7300
```

`AIP_HOST_PORT` must be the port in `--urls`: it is what the platform calls itself in its documents. Without a
configuration file the emulator starts with two users and no model or project, so the list of profiles is empty.

## When the upstream refuses

Whatever the model source, an upstream's refusal is answered by what it means (spec Draft 3 §9.7, §9.11), in
the surface's own error shape and always with the protocol code (on `/anthropic` the code begins
`error.message`):

| The upstream answers | The caller gets |
| --- | --- |
| a limit held for this registration alone is reached (a per-registration key's spend cap or token limit) | `429 token_limit_exceeded` with `ai-platform-limit` |
| the operator's account has no credit or budget left (`402`; a `429`, `403` or `422` naming a quota, spend limit, budget or credit) | `503 upstream_budget_exhausted` with `Retry-After`, no `ai-platform-limit` |
| any other `429` | `429 upstream_rate_limited` with the upstream's `Retry-After` |
| `401` or `403` about the platform's own key, or a refused attribution | `502 upstream_unavailable`, the body not relayed |
| a model it does not serve, or an answer from another model | `502 model_unavailable`; on a stream that already started, the surface's error event |
| nothing (unreachable) | `502 upstream_unavailable` |
| a `5xx`, or a `4xx` about the request body | relayed, scrubbed of keys and upstream ids |

A key whose `readyAt` is still ahead is `503 credential_not_ready` with `Retry-After`.

## Upgrading from 0.5.1

What changed for an app or a consumer that worked against 0.5.1:

- **Geography `unknown`, never `global`.** A model nothing pins (Anthropic, OpenAI, unpinned Vercel) is published,
  and answered in `ai-platform-geography`, as `unknown`; a `global` in an older configuration is read as `unknown`.
- **`inference.anthropic` is conditional.** Discovery lists it only when a model speaks `anthropic.messages`, and a
  grant echoes `inference.openai` / `inference.anthropic` only for the protocols its roles speak, neither when the
  grant is not active. Read the base URL from the surface you use; do not assume both are present.
- **A mint can fail, and live keys are capped.** A credential whose upstream key cannot be made is refused
  (`503 upstream_capacity_exhausted` with `Retry-After`, else `502 upstream_unavailable`) instead of a `201` that
  never works. Live keys are capped at 20 per registration and 10 per developer (`429 too_many_credentials`) where an
  upstream keeps a key per platform credential; set `credentialLimits` to change it.
- **A requested limit of 0 or less is ignored**, not applied; `requestsPerMinute` is enforced.
- **`anthropic-beta` is judged** against an allow-list on `/anthropic` and `/openai`; see the table above.
- **Upstream credentials in `state.json` are sealed**; see below before rolling back.
- **Agent setup is served by default**, and the developer client gained the code grant for it; see above to turn it off.
- **A mint whose caller hangs up leaves no key.** It is revoked at once and what the upstream made for it is released.

## Upstream credentials in the state file: `WithStateKey`

The values an upstream chose itself (a Hetzner or Vercel per-registration key, an OpenAI service-account key) are
kept sealed in `state.json` (AES-256-GCM, `enc:v1:…`), under `WithStateKey(secret parameter)` when given (stretched
with PBKDF2; still pass a generated random secret) and otherwise under a key derived from the data directory. A state
written in plain by an earlier release is sealed at the first start.

**Rolling back to 0.5.1 or earlier:** those releases read a sealed value as the key itself and would send
`enc:v1:…` upstream. Start the current release once with `AIP_STATE_SEAL=off` (it opens the sealed values and writes
them back in plain), stop it, and then roll back.

## What `WithAIPlatform` does

It adds a child resource `{app}-ai` (`AIRegistration`) and makes the app wait for it. The
registration:

1. waits for the platform to be healthy;
2. reads the developer's sign-in from the token cache that `pks ai login` writes
   (`$PKS_AI_HOME`, default `~/.pks-cli/ai/platforms/<key>.json`), refreshing the access token if
   it has under a minute left;
3. puts the app and its stage (`dev`) in the project, with the roles you asked for;
4. reuses the cached developer key while more than a third of its lifetime is left, or mints a
   new one and caches it;
5. lets the app start, with these variables:

| Variable | Value |
| --- | --- |
| `AI_URI`, `AI_ENDPOINT`, `OPENAI_BASE_URL` | `{platform}/openai/v1` (rewritten for containers) |
| `AI_KEY`, `OPENAI_API_KEY` | the developer key, `aip_…` |
| `AI_MODELNAME` | the default role; send it as `model` |
| `AI_MODELS`, `AI_MODELNAME_{ROLE}` | every role |
| `AI_PLATFORMURL`, `AI_PROJECT`, `AI_APP`, `AI_STAGE` | where the key belongs |
| `ANTHROPIC_BASE_URL`, `ANTHROPIC_AUTH_TOKEN`, `ANTHROPIC_API_KEY` | empty, unless you ask for `Families("anthropic")` |

Variables a binding does not claim are written empty, so nothing leaks in from your shell.

### The states you will see

| State | Meaning | What to do |
| --- | --- | --- |
| `Waiting` "Waiting for the AI platform" | the platform is starting | nothing |
| `Login required` "Sign in: pks ai login http://localhost:7300" | nobody has signed in on this machine | run the command |
| `Waiting` "Create the project: pks ai project create \"Home\" --id home" | the project does not exist | run the command |
| `Waiting` "Waiting for approval: …" | the grant needs an approver | approve it |
| `FailedToStart` with reasons | the grant was denied (e.g. a role outside the data boundary) | change the roles |
| `Running` "home/home (dev): chat → chat-eu" | done; the app starts | — |

It retries every 3 seconds and whenever the token-cache file changes, so a login in another
terminal brings the app up on its own. The `retry-login` command repeats it at once and restarts
the app.

A second overload, `WithAIPlatform("https://ai.tangkraft.test", "home")`, binds to a platform
outside this AppHost.

## A git repo per project: `WithGit`

```csharp
var ai = builder.AddAIGateway("ai").RunAsEmulator(o => { o.HostPort = 7300; /* … */ })
    .WithGit(o =>
    {
        o.DockerfileContext = "../../pks-agent-git";   // a pks-agent-git checkout; no public image yet
        o.HostPort = 7391;                              // optional; clients never use it
        o.Owner = "tangkraft";                          // default: the gateway name
        o.Volume = "tangkraft-git";                     // default: {gateway}-git
    })
    .WithSeedProject("service-answers", "Service Answers", p => p.Repo()); // seeded projects opt in
```

Every project created on the platform gets a repo (retried every 10 s while the git host is down).
Clients only see the platform:

- `GET /x/agentics/projects/{p}/git` (member sign-in or the project key) → remote, branch, state;
  project reads carry `extensions["agentics.project"].repo`.
- Git smart HTTP at `{platform}/x/agentics/git/{p}.git`. Push needs the project's `aip_` key, fetch
  also takes a member's sign-in or the reader secret `aipgr_…`:
  `git -c "http.extraHeader=Authorization: Bearer $AI_KEY" push origin HEAD:main`.
  Every refusal is `403 text/plain` without `WWW-Authenticate`, so no credential manager opens a
  dialog. That also means git never sends credentials from the URL or a helper (it only does after a
  401 challenge): send the header, Bearer or Basic with the key as password.

`resource.WithGitReader(ai)` gives a resource `AIPLATFORM_GIT_URL_BASE` and `AIPLATFORM_GIT_READER`
(R) for read-only clones of any project. The git admin token, R and the repo tokens are generated
and stay inside the AppHost and the platform's state.

### Local now, GitHub when deployed: `WithGit(git)`

`WithGit(o => …)` above is a shorthand for a local git host only. To have the same AppHost use a
real git host, model the host with [`Agentics.Extensions.Aspire.Git`](../Aspire.Hosting.Git/) and bind
the platform to it:

```csharp
var git = builder.AddGitHost("git")
    .GitHub("tangkraft")                                   // token: parameter git-github-token, or o.AppId/InstallationId/PrivateKey
    .RunAsEmulator(o => o.DockerfileContext = "../../pks-agent-git");   // aspire start only
var ai = builder.AddAIGateway("ai").RunAsEmulator(o => o.HostPort = 7300).WithGit(git);
```

| | Emulated host (`RunAsEmulator`) | GitHub |
| --- | --- | --- |
| Repo per project | on the local pks-agent-git | `POST /orgs/{owner}/repos` (private), through the provider's API |
| `GET /x/agentics/projects/{p}/git` → `remote` | `{platform}/x/agentics/git/{p}.git` | `https://github.com/{owner}/{p}.git`, plus `provider: "github"` |
| Git smart HTTP at `/x/agentics/git` | served, with the project key | **not served** (404 naming the real remote): clients push to GitHub with their own access |
| Pipeline commits | the server's `/_mgmt` log, push webhook | GitHub's commits API, polled every 60 s |
| `WithGitReader` | proxy base + R | `AIPLATFORM_GIT_URL_BASE=https://github.com/{owner}`, no R |
| Foundry `show_pipeline` git read | `GIT_CONFIG_*` with R | none: the upstream needs its own read access |

Without `RunAsEmulator` the platform emulator provisions on the real GitHub even under `aspire start`.
Azure DevOps (`.AzureDevOps(organization, project)`) is modelled on the hosting side, but the platform
emulator does not create Azure DevOps repos yet: projects stay `pending` and the log says so.

With a real provider, DEMO → PROD deploys are the job of the git host's own CI. The spec's deployer
bindings (ai-platform/1 §8.11: a CI OIDC issuer and subject allowed to report deployments) are the
path for that; this kit does not wire CI yet.

### DEMO → PROD: `WithPipeline`

```csharp
ai.WithPipeline("service-answers", p => p.Demo(app.GetEndpoint("http")).Prod(app.GetEndpoint("http")));
```

With `WithGit`, every project with a repo has a pipeline. `WithPipeline` only adds the addresses
shown for DEMO and PROD (host-side URLs, never container ones).

- `GET /x/agentics/projects/{p}/pipeline` (member sign-in) → the last 10 commits on `main`, and
  `environments.demo` (the newest commit: `deploying`, then `live`) and `environments.prod` (the
  approved commit), plus `pendingChanges`.
- `POST …/pipeline/approve {"commit": "<full sha>", "reason"?}` needs `ai.admin` and approves exactly
  the commit DEMO runs: `409 commit_not_on_demo` otherwise, `409 nothing_to_approve` before the first
  push. A portal gets the admin token by a second sign-in with the admin scope and keeps it in memory.
- `POST …/pipeline/environments/{demo|prod}/deployed {"commit"}` (R or the project's key): a deployer
  reports the commit it runs. Once one reports, DEMO stays `deploying` until it reports the newest
  commit; without one, DEMO is `live` 20 s after the commit time. `prod` accepts only the approved sha.
- `GET …/pipeline.json` is anonymous and carries only `{prod: {commit, message, approvedBy, approvedOn} | null}`,
  for the Foundry emulator's `show_pipeline`.
- New commits are announced as `pipeline.commit` and approvals as `pipeline.approved` in
  `activity.jsonl` in the data directory. The platform polls every 10 s; a platform container also
  registers a signed push webhook at `/x/agentics/hooks/git` on each repo.

A deployer that serves the pushed app clones with R and reports back:

```sh
git -c "http.extraHeader=Authorization: Bearer $AIPLATFORM_GIT_READER" clone "$AIPLATFORM_GIT_URL_BASE/service-answers.git" app
curl -fsS -X POST -H "Authorization: Bearer $AIPLATFORM_GIT_READER" -H 'content-type: application/json' \
  -d "{\"commit\":\"$(git -C app rev-parse HEAD)\"}" "${AIPLATFORM_GIT_URL_BASE%/git}/projects/service-answers/pipeline/environments/demo/deployed"
```

## The portal MCP server: `/x/agentics/mcp`

With a Foundry emulator as the upstream, the platform serves the Foundry emulator's MCP server
`home` (tools `choose_project` and `show_pipeline`, both MCP apps) at `{platform}/x/agentics/mcp`,
behind the project key. It is listed in discovery under `extensions.agentics.mcp`. A client
configures it under the name `home`, with the bare `aip_` key in an `api-key` header (Bearer and
`x-api-key` work too). The platform swaps the key for the mirrored upstream key, so the picker lists
the projects that person holds a key for, with the key's own project first. Nothing is metered.

```toml
[mcp_servers.home]
url = "http://localhost:7300/x/agentics/mcp"
env_http_headers = { "api-key" = "AI_KEY_SERVICE_ANSWERS" }
```

`show_pipeline` reads the project's commits with git and PROD from `pipeline.json`. With `WithGit`,
the Foundry resource gets `GIT_CONFIG_*` variables that send R on fetches from the platform's git
proxy (and, for a Foundry container, rewrite `localhost` to `host.docker.internal`). Nothing to call.

`WithMcp` colours and rewords the `ui://home/*` cards:

```csharp
ai.WithMcp(o => o.CardTheme = AIMcpCardTheme.Load(Path.Combine(builder.AppHostDirectory, "seed/mcp-card-theme.json")));
// { "cssVars": {"--accent": "#0f5c4d"}, "dark": {"--accent": "#7fd1b9"}, "mark": {"bg": "#0f5c4d", "fg": "#fff"},
//   "words": {"Repository klar": "Git-repo klar"} }
```

A scenario sets the chat words around its project question with
`picker: { lead: "…", otherwise: "…" }`; the defaults are Danish.

## A tool catalog behind the platform: `WithToolCatalog`

ai-platform/1 Draft 2 adds a tool catalog: connectors (MCP servers), groups of people, claim
holders and workloads, and grants of a connector's tools to a group. The emulator does not keep a
catalog itself. It delegates to an implementation behind it and stays the one public origin:

- discovery gains `inference.mcp` (the platform's `{platform}/mcp`, its `serverName` read from the
  implementation) and `toolCatalog`, once the implementation's capabilities have been read;
- `/api/v1/groups`, `/catalog`, `/access-requests`, `/tool-approvals` and `/tool-activity` are
  forwarded with the caller's identity; `{platform}/mcp` takes a project key or a person token;
- the frozen `/x/agentics/mcp` (`home`) is not touched.

An implementation brings its own hosting package that implements `IToolCatalogResource` (the
reference implementation is `pks-agent-toolgate`, whose `WithToolgate` calls this method):

```csharp
var tools = builder.AddToolgate("tools").RunAsEmulator(o => o.SourceProject = "…/Toolgate.csproj")
    .WithMcpConnector("field-service", connectors, "/field-service/mcp", c => c.AllTools())
    .WithGroup("service-team", g => g.Claim("roles", "Tangkraft.Service"))
    .Grant("service-team", "field-service");
ai.WithToolgate(tools, o => o.ReconcileAs = "anders.berg@tangkraft.test");   // → WithToolCatalog
```

`WithToolCatalog` writes `toolCatalog {url, claims, mcpOAuth}` into the emulator's config and hands
it the shared key only as `AIPLATFORM_TOOLGATE_KEY`, bound to the implementation's secret
parameter. Under `aspire start` a child resource `<gateway>-tool-catalog` applies the declarations
through the platform's public API, marked `managedBy: aspire:<AppHost name>`, and removes its own
entries that are no longer declared. On the emulator it signs in as `ReconcileAs` by itself; against
a real platform its **Sign in as admin** command runs the device flow. Its state reads
`Applied N connectors, M groups, K grants`, or the last error.

People get the claims groups match on from the sign-in: app roles at the tenant emulator
(`AddUser(…, roles)`), or `ai.WithUserClaims(username, roles, groups)` with the platform's own
picker. Without a catalog the emulator answers exactly as Draft 1.

The emulator can also be pointed at a running implementation by configuration alone:
`toolCatalog: { "url": "…" }` in `AIP_EMULATOR_JSON` plus `AIPLATFORM_TOOLGATE_KEY` (or both as
`AIPLATFORM_TOOLGATE_URL` / `AIPLATFORM_TOOLGATE_KEY`). The key never goes in the JSON.

## Emulator modes

- `o.SourceProject = ".../AIPlatform.Emulator.csproj"` runs it from source as a .NET project, on a
  fixed unproxied port (`HostPort`). This is what the sample does.
- Otherwise it runs as a container, `ghcr.io/pksorensen/ai-platform-emulator:<package version>`
  (or `o.DockerfileContext` to build it), with `DataDir` mounted at `/data`.

State (logins, projects, keys) lives in `DataDir`, default `{AppHost}/.local/ai-platform/{name}`,
and survives restarts. Delete it for a clean demo.

The resource graph is: `ai` (logical, `AIGateway`), with a child `ai-emulator` that actually runs;
the gateway shows `Running` once the emulator is running and healthy.

Run mode only: in publish mode `WithAIPlatform` adds nothing.

See `samples/ai-platform/apphost` for a complete AppHost.
