# Azure AI Foundry behind Azure API Management as an ai-platform/1 platform

Provider v1, kind `azure-apim`. Status: **design and artifacts. NOT RUN against Azure.** The code compiles and is
tested against a stand-in for Azure Resource Manager; the policy files are well-formed XML that no API Management
instance has ever loaded. Everything said about API Management's behaviour comes from Microsoft Learn (links at
the end) and is marked UNVERIFIED where Learn does not settle it.

Spec references are to `ai-platform-1.md`, Draft 2, written §n.n.

## 1. The question

An organisation that runs its models in Azure AI Foundry usually already has Azure API Management in front of
them. Can that pair be an ai-platform/1 platform with our code out of the inference path, so that a request goes
caller → API Management → Foundry and nothing else?

Mostly yes. The control plane (§5 to §8) has to be our code, because API Management has no notion of projects,
grants or device sign-in. The data plane (§9) can be API Management alone, with one MUST it cannot meet (§9.2, which header
wins), one it meets only by advertising fewer key headers (§9.2), and one SHOULD it cannot meet at all (§9.4,
response `model`).

Foundry on its own cannot do it: a Foundry resource has two resource-wide keys and Entra ID, nothing per caller
[L1]. The per-credential key therefore lives in API Management, as a subscription.

## 2. Shape

```
                       https://ai.tangkraft.test   (one origin, §5.2 / §6.4)
                                  │
                      ┌───────────┴────────────┐
                      │  Azure API Management  │
                      └───┬───────────────┬────┘
   API aip-platform       │               │      APIs aip-openai (path openai)
   (empty path, /*)       │               │           aip-anthropic (path anthropic)
   no subscription key    │               │      subscription key required
                          ▼               ▼
              thin control plane      Azure AI Foundry
              (discovery, /api/v1,    (managed identity of the gateway,
               sign-in, /mcp)          no key anywhere)
                          │
                          └── Azure Resource Manager: products, product policies, subscriptions
```

| Path on the origin | API | Backend | Key |
| --- | --- | --- | --- |
| `/.well-known/ai-platform`, `/.well-known/openid-configuration` | `aip-platform` | control plane | none |
| `/.well-known/agent-setup`, `/.well-known/oauth-protected-resource` | `aip-platform` | control plane | none |
| `/api/v1/*`, `/agent-setup/v1/*` | `aip-platform` | control plane | bearer token, validated by the control plane (§5.6) |
| `/authorize`, `/device`, `/device/code`, `/token`, `/jwks`, `/idp/*`, `/mcp`, `/healthz` | `aip-platform` | control plane | as the control plane decides |
| `/openai/*` | `aip-openai` | `https://{resource}.openai.azure.com/openai` | subscription key in `api-key` or `Authorization: Bearer` |
| `/anthropic/*` | `aip-anthropic` | `https://{resource}.services.ai.azure.com/anthropic` | subscription key in `x-api-key` or `Authorization: Bearer` |

The design assumes API Management routes to the API with the longest matching path, so that the catch-all
never sees `/openai` or `/anthropic` (UNVERIFIED, see section 6). The list of control-plane paths is the emulator's route table; a wildcard is used instead of
naming them so that a new control-plane endpoint needs no API Management change.

### Mapping

| ai-platform/1 | API Management |
| --- | --- |
| registration (project, app, stage) | **product** `aip-{project}.{app}.{stage}` |
| grant: models, limits, context, suspended or pending | the **product policy** (generated; data only) |
| credential (§8.8) | **subscription** to that product; subscription id = credential id |
| platform key | the subscription's `primaryKey`, set by the platform (1 to 256 characters [L4]) |
| developer of a key | the subscription's display name, `dev={username}` |
| limits (§8.7) | `llm-token-limit` in the product policy, one counter per registration |
| usage (§14) | `llm-emit-token-metric` and the LLM log table, read per subscription |

One product per registration, not one per credential: limits and attribution are per registration (§9.7, §14.1)
and a counter key in the product policy is shared by every subscription to it. Product policies only run for
subscriptions scoped to that product [L3], which is why the API policy refuses a key for which the product
policy did not run (an all-APIs subscription, the built-in all-access key).

### Who writes what

Installed once, by whoever owns the API Management service (files in `samples/ai-platform/apim/policies`):

| File | Scope | Does |
| --- | --- | --- |
| `global.policy.xml` | all APIs | `on-error`: the gateway's own refusals in protocol shape (§9.8) |
| `api-platform.policy.xml` | API `aip-platform` | forwards to the control plane, unbuffered |
| `api-inference.policy.xml` | APIs `aip-openai`, `aip-anthropic` | strips credentials, managed identity, token metrics, response headers |
| `fragment-aip-registration-gate.xml` | policy fragment | blocked check, `GET models`, model resolution, caller context |
| `fragment-aip-request-fields.xml` | policy fragment | protocol from the path, strict JSON, request member rules, body edits (deployment name, strip, pin), header checks |

`generate.py` beside them writes the five files from multi-line C#; the XML is what gets deployed.

Written on every mint and every grant change, by the control plane through Resource Manager
(`AzureApimProvider`, `AzureApimPolicy`):

- `PUT …/products/{id}`, `PUT …/products/{id}/apis/{api}` for both inference APIs,
- `PUT …/products/{id}/policies/policy` (format `xml`), see `product-registration.sample.xml`,
- `PUT …/subscriptions/{credentialId}` with `scope`, `displayName`, `primaryKey` and **`state: "active"`**
  (Resource Manager's default is `submitted`, which does not authenticate [L4]),
- `DELETE …/subscriptions/{credentialId}` on revoke.

The product policy holds no logic: one JSON variable, one `set-header` per context key, and the limits as
literal numbers. Strings that come from a registration never become policy syntax: inside JSON strings `@`, `{`
and `}` are written as `\u` escapes, so the text holds no `@(…)` expression and no `{{named value}}`.

## 3. §9, requirement by requirement

**Native** = a built-in of API Management. **Policy** = our policy files, running inside API Management.
**Code** = the provider, at change time, not in the request path. **Cannot** = needs our code in the request
path. The full table with all 37 probe ids is `foundry-apim-assessed-matrix.txt` (every row NOT RUN).

| § | Requirement | Met by | Note |
| --- | --- | --- | --- |
| 9.1 | fixed paths, no redirect | Native | both APIs HTTPS-only |
| 9.1 | `count_tokens` served | Policy | UNVERIFIED that Foundry serves the path |
| 9.1 | `anthropic-version`, `anthropic-beta` unchanged | Native | |
| 9.2 | key accepted in each header of `keyHeaders` | Native, with a narrower list | one header name per API plus bearer [L3]. Conforming only if discovery lists `authorization` alone (the emulator's discovery document has the three names fixed in `Discovery.cs`; making the list configurable is a change to shared code that this branch does not make); `x-api-key` then still works on `/anthropic` and `api-key` on `/openai`, unadvertised. Finding F1 |
| 9.2 | `Authorization` wins over another header | **Cannot** | API Management reads the header first, bearer only if no header key [L3]. Finding F2 |
| 9.2 | unknown key is `401 invalid_credential` | Policy | global `on-error` on `SubscriptionKeyNotFound` / `SubscriptionKeyInvalid` [L6] |
| 9.2 | caller's credential never reaches the model | Policy | the key headers and the `subscription-key` query parameter deleted (API Management forwards the key by default [L3]); `authentication-managed-identity` replaces `Authorization` [L9] |
| 9.3 | `GET models` is the grant, both shapes | Policy + Code | answered in the gate from the generated JSON |
| 9.4 | role or granted platform model resolves, else `403 model_not_allowed` | Policy + Code | body read with `preserveContent`; rewritten only when the deployment is named differently |
| 9.4 | response `model` is what the caller sent (SHOULD) | **Cannot** | needs the response body; a stream cannot be rewritten without buffering [L7]. Finding F4 |
| 9.5 | project, app, stage, developer, context sent upstream; reserved keys overridden | Policy + Code | `set-header … override` |
| 9.6 | geography, project, app, stage on every success | Policy | the geography is the catalogue's statement |
| 9.7 | `429 token_limit_exceeded`, `Retry-After`, `{prefix}limit` | Native + Policy | `llm-token-limit` gives 429 (rate) and **403** (quota) [L2]; rewritten in `on-error`. UNVERIFIED that the policy enters `on-error`. Finding F5 |
| 9.8 | error shapes and codes on both surfaces | Policy | one shared expression |
| 9.8 | suspended is `403 registration_suspended` | Policy + Code | via the product policy, not the subscription state (a suspended subscription is a 401). Propagation time UNVERIFIED. Finding F6 |
| 9.8 | revoked key is 401 within 10 s | Native + Code | subscription deleted; propagation time UNVERIFIED |
| 9.8 | upstream 4xx in native shape (SHOULD) | Native | |
| 9.8 | no header identifies the upstream (SHOULD) | Policy, partly | `set-header` deletes exact names only |

Outside §9 but in the path:

| Topic | Met by | Note |
| --- | --- | --- |
| §8.7 `tokensPerMinute`, `tokensPerMonth` | Native | counters are per gateway and region, not aggregated; streamed completions are estimated; concurrent requests can overshoot [L2] |
| §8.7 `requestsPerMinute` | Not done | would be `rate-limit-by-key` in the product policy; the seam does not carry the number. Finding F8 |
| §8.8 key expiry | Code | API Management has no key expiry that it enforces [L3]; the platform's sweep deletes the subscription |
| §9.2 class 2, workload identity tokens (§7.4) | Not done | would be `validate-jwt` plus a lookup the gateway cannot do alone. Finding F7 |
| §14 usage per registration and model | Native + Code | `llm-emit-token-metric` (at most 5 custom dimensions, 100 values each, 1,000 series; the rest is dropped silently [L5]) for dashboards; the LLM log table joined to the gateway log for the platform's ledger [L8]. No cached-token split |
| Streaming | Native | `forward-request buffer-response="false"`, nothing reads the response body [L7] |
| Anthropic Messages through `llm-*` policies | Native | on the v2 tiers only [L2] |

## 4. The adapter

`src/AIPlatform.Emulator/Native/AzureApimProvider.cs` implements `INativeKeyProvider` (the seam every upstream
with keys of its own uses), kind `azure-apim`.

```json
"native": { "kind": "azure-apim", "keys": "caller", "adminKeyVariable": "AIP_ARM_SECRET",
  "settings": { "subscriptionId": "…", "resourceGroup": "rg-ai", "service": "apim-tangkraft",
                "auth": "client-secret", "tenantId": "…", "clientId": "…",
                "logAnalyticsWorkspace": "…" } }
```

| Capability | Value | Why |
| --- | --- | --- |
| `PerCredentialKeys`, `CallerChosenKey` | true | `primaryKey` is settable |
| `ModelScope`, `Limits` | true | product policy |
| `Suspend` | **false** | the platform then calls `EnsureAsync` with `Blocked`, and the block goes into the product policy with the right code. `SuspendAsync` / `ResumeAsync` still set the subscription state for a host that wants that |
| `Usage` | true only with `logAnalyticsWorkspace` | otherwise the platform would wait for usage that never comes |
| `KeyHeader` | null | both APIs accept `Authorization: Bearer` |

`auth` is `token` (the configured value is the bearer; for an emulator or a test), `client-secret` or
`managed-identity`. The identity needs write access to products, product policies and subscriptions in the
service; which built-in role is the narrowest that grants it was not looked up.

Two modes, one adapter:

- **`keys: caller`**, API Management is the origin (the shape in section 2). The platform key *is* the
  subscription key; the control plane keeps only its hash. After the mint the provider is called without the key
  and may only `PATCH`; if the subscription is gone it throws rather than create one with a key nobody holds.
- **`keys: mirrored`** with `dataPlane: passthrough`, the thin platform stands in front of API Management. The
  platform derives a second key (`aipu_…`), registers it as the subscription key and swaps it in. §9 is then met
  by the platform's own data plane and API Management only has to enforce; the two §9.2 findings disappear.
  This is the migration step for an organisation that is not ready to move its public origin.

The hosting verb is `WithAzureApiManagement(name, gatewayUrl, platformKey, armCredential, options, models)` in
`src/Aspire.Hosting.AI/AIGatewayAzureApimExtensions.cs`: `WithOpenAICompatible` (passthrough) plus
`WithNativeKeys(name, "azure-apim", …)`.

### What the seam lacked

Nothing was added to `NativeCapabilities`. The provider reads two things from the platform's own state
(`PlatformStore`, `EmulatorConfig`) that `NativeKeyRequest` does not carry; a provider outside the emulator
process could not:

1. **Role names and protocols.** The request has upstream and platform model ids, but `GET models` and model
   resolution need role → model, and the Anthropic list needs each model's protocols.
2. **Why a registration is blocked.** `Blocked` is a boolean; §9.8 distinguishes `registration_suspended` from
   `registration_pending`.

Also missing, and worked around or left out: the geography per model (read from config), `requestsPerMinute`
(left out), a credential for the key API that is not a static string (the provider gets its own token), and a
time window on `UsageAsync` (totals "since mint" stop being true when the log workspace's retention is shorter
than the life of a key).

## 5. How example 04 (the Foundry emulator) relates

Example 04 (`ai.WithFoundry(foundry, …)`) is the other architecture: the platform is the data plane, calls
Foundry with the resource key, and the Foundry *emulator* additionally lets the platform mirror one key per
credential into it (`UpstreamMirror`). That per-key feature exists only in the emulator; real Foundry has
nothing like it [L1]. API Management subscriptions are what the same idea looks like on real Azure.

| | Example 04 | This provider, mirrored | This provider, caller |
| --- | --- | --- | --- |
| Public origin | platform | platform | API Management |
| Inference path | platform → Foundry | platform → API Management → Foundry | API Management → Foundry |
| Per-credential key at the model side | emulator only | subscription | subscription (= platform key) |
| Who enforces limits | platform | both | API Management |
| Runs locally today | yes | no | no |

To make this provider runnable locally, the Resource Manager emulator in `Aspire.Hosting.AzureResourceManager`
would need a `Microsoft.ApiManagement` provider (products, product policies, subscriptions) and a gateway that
honours subscription keys and at least the handful of policies used here. That is a project of its own; until
then the tests' stand-in for Resource Manager is the only thing this code has talked to.

## 6. Verify first, on a real instance

In this order; each is a claim the design rests on and Learn does not settle.

1. `llm-token-limit` enters the global `on-error` when it refuses, and `context.Response.StatusCode` is 429 or
   403 there. If not, the limit answers keep API Management's own body and §9.7 fails on the code.
2. `PUT` with `If-Match: *` on an entity that does not exist. The provider tries it first and falls back to a
   `PUT` without the header on 412 or 404; if Resource Manager answers something else, creation fails.
3. A `set-variable` whose literal value is a JSON document of a few kilobytes is accepted, and `@` in it is
   not read as the start of an expression.
4. How long a product policy change and a subscription delete take to reach every gateway unit (§8.10, §9.8: 10 s).
5. Foundry's Anthropic endpoint accepts the managed-identity token for `https://cognitiveservices.azure.com`
   and serves `/v1/messages/count_tokens`.
6. `context.Subscription.Name` is the subscription's display name.
7. `set-status` accepts expressions in `code` and `reason` (used for 404 and 5xx answers).
8. The LLM log table has one row per request with tokens, or several; the usage query takes the maximum per
   `CorrelationId` to be safe.
9. An API with an empty path and wildcard operations coexists with APIs on `openai` and `anthropic`, and the
   longer path wins.
10. Foundry's `/openai/v1/…` endpoints take the deployment name in the body's `model`. The whole model rewrite
    rests on this. The classic `/openai/deployments/{name}/…` paths serve the deployment the path names and
    ignore the body, so the fragment `aip-request-fields` admits only the exact paths `/openai/v1/chat/completions`,
    `/openai/v1/responses`, `/openai/v1/embeddings`, `/anthropic/v1/messages` and
    `/anthropic/v1/messages/count_tokens` (one trailing slash allowed); any other path is 404, even with a granted
    model in the body.
11. `context.LastError.Reason` is `BackendConnectionFailure` or `Timeout` when the backend cannot be reached.
    If the strings differ, those cases answer `500 api_error` instead of `502 upstream_unavailable`.
12. Every expression in the policy files compiles. Nothing has compiled them: the tests check that the files are
    well-formed XML, that brackets and quotes balance, and that the names shared with the generator agree.

## 7. Findings for the spec

| # | § | Observed | Suggestion |
| --- | --- | --- | --- |
| F1 | 9.2, 6.4 | A managed gateway reads the key from one header name per API. `credentials.keyHeaders` is one list for the whole platform | Let discovery state key headers per surface, and require only that each surface accepts `Authorization: Bearer` plus the header its own SDKs send (`x-api-key` on Anthropic, `api-key` optional on OpenAI) |
| F2 | 9.2 | "`Authorization` wins" is the opposite of API Management's fixed order | Say that two different credentials in one request MAY be refused with 401, instead of defining a winner. No honest client sends two |
| F3 | 9.3 | `GET models` has to be answered at the edge from data pushed by the control plane; pagination beyond the first page is real work in a policy language | Say that a platform MAY return the whole grant in one page and ignore cursors |
| F4 | 9.4 | The response `model` cannot be rewritten in a stream without our code in the path | Keep it SHOULD, and name a response header (e.g. `{prefix}model`) as the conforming alternative |
| F5 | 9.7 | The gateway's native monthly quota answers 403, and its rate limit has no `{prefix}limit` | Allow the native status as long as `code` is `token_limit_exceeded`; or keep 429 and accept that it needs an error policy |
| F6 | 8.10, 9.8 | Suspension through a management API has no stated propagation time; 10 s is not something an operator can promise for a multi-region gateway | State the bound as "SHOULD within 10 s, MUST within the value discovery states" |
| F7 | 9.2, 7.4 | Workload identity tokens on the data plane need a per-request lookup from token to registration, which a gateway cannot do alone. Discovery's `credentials.workload: null` already lets a platform decline | None; say in §9.2 that class 2 applies only when `credentials.workload` is not null |
| F8 | 8.7 | The same limit object is enforced by a different counter per upstream when a registration's roles span upstreams | Say that limits are per registration *per enforcing gateway* unless discovery says they are global |
| F9 | 14.1 | Cached-token split and exact per-request usage are not available from every gateway's metering; streamed usage is estimated | Allow `cachedInputTokens` to be absent, and a `precision: estimated` marker on usage rows |
| F10 | 5.2, 9.1 | With the gateway as origin, only models behind that gateway are served; a second upstream needs a second origin or our code in the path | Say explicitly that one platform MAY expose a catalogue served by one data plane only, or let discovery name a data-plane origin per surface |

## 8. Sources (Microsoft Learn)

- [L1] Authentication and authorization in Foundry: https://learn.microsoft.com/azure/foundry/concepts/authentication-authorization-foundry
- [L2] `llm-token-limit` policy: https://learn.microsoft.com/azure/api-management/llm-token-limit-policy
- [L3] Subscriptions in API Management: https://learn.microsoft.com/azure/api-management/api-management-subscriptions
- [L4] Subscription, Create Or Update (REST, 2024-05-01): https://learn.microsoft.com/rest/api/apimanagement/subscription/create-or-update
- [L5] `llm-emit-token-metric` policy: https://learn.microsoft.com/azure/api-management/llm-emit-token-metric-policy
- [L6] Error handling in policies: https://learn.microsoft.com/azure/api-management/api-management-error-handling-policies
- [L7] Server-sent events: https://learn.microsoft.com/azure/api-management/how-to-server-sent-events
- [L8] Logging of LLM requests: https://learn.microsoft.com/azure/api-management/api-management-howto-llm-logs
- [L9] Authenticate and authorize access to LLM APIs: https://learn.microsoft.com/azure/api-management/api-management-authenticate-authorize-ai-apis
- [L10] Policy expressions: https://learn.microsoft.com/azure/api-management/api-management-policy-expressions
