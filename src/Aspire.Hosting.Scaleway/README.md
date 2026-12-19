# Agentics.Extensions.Aspire.Scaleway

Scaleway Generative APIs as an Aspire resource. Under `aspire publish`, and under `aspire start` without an
emulator, it is the real service: `https://api.scaleway.ai/v1` (or `https://api.scaleway.ai/{project_id}/v1`),
served from Paris, with an IAM API key's access key and secret key as secret parameters. Under `aspire start`,
`.RunAsEmulator()` runs a local **Scaleway emulator** instead, so tests of a Scaleway-backed AI platform cost
nothing, need no Scaleway account and answer the same way every time.

## Quick start

```csharp
var scaleway = builder.AddScaleway("scaleway")
    .RunAsEmulator(e => e
        .WithRequestsPerMinute(600)      // the Project's rate limit; 0 (default) is no limit
        .WithPort(7772))                 // pin the port when a URL must be a string at build time
    .WithProjectId();                    // optional: requests go to /{project_id}/v1

builder.AddProject<Projects.Api>("api")
    .WithReference(scaleway);   // SCALEWAY_API_KEY, SCALEWAY_BASE_URL (…/v1), SCW_ACCESS_KEY, SCW_SECRET_KEY,
                                // SCW_DEFAULT_PROJECT_ID (with a Project), SCALEWAY_EMULATOR
```

Real service: set `Parameters:scaleway-access-key` and `Parameters:scaleway-secret-key` (an API key of an IAM
application or user whose policy grants `GenerativeApisModelAccess`, or `GenerativeApisFullAccess`, on the
Project), and with `WithProjectId()` also `Parameters:scaleway-project-id`. Only the secret key is sent on
inference (`Authorization: Bearer <secret key>`); the access key is for Scaleway's own SDKs and CLI. Under the
emulator the parameters are seeded instead: an access key in Scaleway's shape (`SCW` + 17) and a secret key (a
UUID), generated on the first run and kept in `.local/scaleway/{name}/credentials.json` beside the AppHost. They
open the local emulator and nothing else.

More keys with the same access, for a platform's key pool:

```csharp
var second = scaleway.AddKey("2");   // secret parameter scaleway-secret-key-2; seeded when emulated
```

An IAM admin key, for a platform that mints a key per registration:

```csharp
var admin = scaleway.AddAdminKey();   // secret parameter scaleway-admin-secret-key; seeded into the emulator's IAM API
```

On the real service it is the secret key of an IAM API key that may manage IAM in the Organization (measured with
`IAMManager`; narrower permission sets were not tried). It is never sent to Generative APIs.

### Behind the AI platform

`Agentics.Extensions.Aspire.AI` takes the resource itself, real or emulated, and reads the URL, the Project and
the keys from it when the platform starts:

```csharp
var scaleway = builder.AddScaleway("scaleway").RunAsEmulator();
ai.WithScaleway(scaleway, s =>
{
    s.UpstreamKeys = ScalewayUpstreamKeys.Pool(scaleway.AddKey("2"));   // or .Shared (default), or .PerRegistration()
    s.Models(m => m
        .Add("chat-eu", "mistral-small-3.2-24b-instruct-2506", protocols: ["openai.chat", "openai.responses"])
        .Embeddings("embed-eu", "bge-multilingual-gemma2"));
});
```

## What the emulator does, and how sure that is

The live key available when this was built authenticated but held no Generative APIs permission, so only the
answers up to authentication were seen. A second round the same day, with a permitted key, confirmed among the
documented answers below the 422 types `model_not_found` and `route_not_supported`, a 404 `route_not_found` for
`/v1/messages`, the `x-ratelimit-*` headers on a 200 and the model echoed as asked, and measured the IAM API.
Everything is marked by where it comes from.

**Measured against api.scaleway.ai (2026-12-14), reproduced byte for byte:**

| Request | Answer |
| --- | --- |
| No `Authorization` header, any path | 401 `{"error":{"code":401,"message":"missing 'Authorization' header","type":"unauthorized","param":""}}` |
| A key that does not exist, a key without the permission | 403 `{"error":{"code":403,"message":"insufficient permissions to access the resource","type":"forbidden","param":""}}`, the same body for both. A Project path the key cannot use answered it too, but the key had no permission at all, so that case was not told apart; Scaleway documents it |
| Every answer | `server: envoy` and a UUID `x-request-id`; no rate-limit headers on 401/403 |

**Documented by Scaleway, not measured:**

- `GET /v1/models`, `POST /v1/chat/completions`, `/v1/responses` (stateless, `function` tools only) and
  `/v1/embeddings`, on `/v1` and `/{project_id}/v1`, in the OpenAI shapes; SSE streaming with `[DONE]` for chat.
- 422 "Missing Model", "Model Not Found", and `route_not_supported` for a route the model is not served on. Only
  the last has a documented body, which the emulator reproduces:
  `{"error":{"code":422,"message":"endpoint '/v1/completions' is not supported for model '…'","type":"route_not_supported","param":""}}`.
- 423 "Model Locked" (no payment method, a Project rate limit or a user budget of 0): `WithLockedModels()`, or
  `WithUserBudget(model, 0)`.
- User budgets per Project and model, one value for every key, each key counting its own use:
  `WithUserBudget(model, tokens)`.
- 429 for requests or tokens per minute: `WithRequestsPerMinute`, `WithTokensPerMinute`.
- A retired model id may be answered by an alternative model: `WithReroute(model, answeredBy)`.
- `x-ratelimit-limit|remaining|reset-requests|tokens` on answers (600 requests and 1,000,000 tokens a minute by
  default).
- The older error shape `{"object":"error","message","type","param","code"}` for Llama 3.3 and Gemma 3
  (`legacyErrors` per model).
- The model list: a subset of the serverless catalogue, chat and embeddings (`bge-multilingual-gemma2` 3584
  dimensions, `qwen3-embedding-8b` 4096). `WithModel(...)` adds one, `WithOnlyAddedModels()` serves only yours.

**Assumed by the emulator, not documented:** the `type` and `message` of every error body past authentication
except `route_not_supported` (`missing_model`, `model_not_found`, `model_locked`, `rate_limit_exceeded`); the answer
once a budget above 0 is used up (the emulator answers the 423 of a budget of 0); and that a rerouted answer's
`model` names the model that answered. The platform's Scaleway provider reads 423 and 429 by status, and a 422 by
`route_not_supported` or by the words of the documented titles ("Model Not Found", "Missing Model") in its message;
the real messages are not documented, so that last match is unconfirmed.

**The IAM API, measured against api.scaleway.com (2026-12-14) with an `IAMManager` key:** what the platform's
per-registration mode calls, on the same port as Generative APIs (`X-Auth-Token: <admin secret key>`).

| Call | Measured behaviour the emulator reproduces |
| --- | --- |
| `GET /account/v3/projects/{id}` | the Project with its `organization_id` |
| `GET/POST/DELETE /iam/v1alpha1/applications`, `/groups` (+ `add-member`), `/policies`, `/api-keys` | names of 1–64 runes (400 `invalid_arguments`, the measured body); a duplicate application name is 409; `name=` and `tag=` filters are exact; `page_size` at most 100; a missing object is 404 `not_found` |
| `POST /iam/v1alpha1/api-keys` | `secret_key` only in this answer; without `expires_at` the key expires at the Organization's maximum (one year), and a later `expires_at` is 400 "too far in the future" |
| A new key | works on its first call (measured 0.2–0.6 s after the mint, 19 of 19 probes over 14 s): `WithKeyPropagation(seconds)` delays it for tests |
| `DELETE` of an application | its keys and its group membership go, its own policy stays |
| A deleted key | keeps answering for about a minute (measured: last 200 at 57.8 and 59.5 s, flapping before that): `WithRevocationLag(seconds)`, 60 by default |
| No `X-Auth-Token`, an unknown key / a key without IAM permission | 401 `denied_authentication` / 403 `permissions_denied` |

Assumed, not measured: the status of `quotas_exceeded` (403; the type and its `details` are from Scaleway's SDK),
the body of the 409, and the quota numbers themselves (Scaleway's documented defaults: 100 applications, 100 API
keys, 50 policies, 50 groups; the control plane can lower them). Not reproduced: a key presented before its
permission existed was measured to be refused for up to about 13 s after the permission was added (a cached
denial); the emulator grants it at once, and the platform never presents a key early.

The answers are a canned reply (`Emulated reply from {model}.`) and deterministic unit vectors, with token counts
of a quarter of the characters.

## The control plane: `/_emulator`

Unauthenticated, for tests:

| Call | Does |
| --- | --- |
| `GET/POST /_emulator/account` | the Project and Organization ids; lock the models, set the rate limits, `userBudgets` (model → tokens, `null` removes), `reroutes` (model → model, `null` removes), `propagationSeconds`, `revocationLagSeconds`, `applicationQuota` and `apiKeyQuota` |
| `GET /_emulator/iam` | the IAM applications, groups, policies and API keys (never a secret key) |
| `GET /_emulator/keys` | the keys by name and access key (never the secret key), usage in total and per model, requests |
| `POST /_emulator/keys/{name}` | `{revoked, resetUsage}` |
| `GET/DELETE /_emulator/requests` | what reached the service (path, Project in the path, key name, model, status, body, headers without `Authorization`) |
| `GET/POST/DELETE /_emulator/faults` | inject a failure: `{status, model, type, message, count, retryAfterSeconds}` |

## Running it

`RunAsEmulator` pulls `ghcr.io/pksorensen/scaleway-emulator` at the package's version by default.
`e.FromSource(path)` runs `src/Scaleway.Emulator` with `dotnet` instead (what the samples in this repository
do), `e.FromDockerfile(context)` builds the image locally, `e.WithImage(image, tag)` pins another.
`e.WithInMemoryState()` forgets usage between runs; otherwise it is kept in the data directory.
