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

### Behind the AI platform

`Agentics.Extensions.Aspire.AI` takes the resource itself, real or emulated, and reads the URL, the Project and
the keys from it when the platform starts:

```csharp
var scaleway = builder.AddScaleway("scaleway").RunAsEmulator();
ai.WithScaleway(scaleway, s =>
{
    s.UpstreamKeys = ScalewayUpstreamKeys.Pool(scaleway.AddKey("2"));   // or .Shared (default)
    s.Models(m => m
        .Add("chat-eu", "mistral-small-3.2-24b-instruct-2506", protocols: ["openai.chat", "openai.responses"])
        .Embeddings("embed-eu", "bge-multilingual-gemma2"));
});
```

## What the emulator does, and how sure that is

The live key available when this was built authenticated but held no Generative APIs permission, so only the
answers up to authentication were seen. Everything is marked by where it comes from.

**Measured against api.scaleway.ai (2026-12-14), reproduced byte for byte:**

| Request | Answer |
| --- | --- |
| No `Authorization` header, any path | 401 `{"error":{"code":401,"message":"missing 'Authorization' header","type":"unauthorized","param":""}}` |
| A key that does not exist, a key without the permission, a Project path the key cannot use | 403 `{"error":{"code":403,"message":"insufficient permissions to access the resource","type":"forbidden","param":""}}`, the same body for all three |
| Every answer | `server: envoy` and a UUID `x-request-id`; no rate-limit headers on 401/403 |

**Documented by Scaleway, not measured:**

- `GET /v1/models`, `POST /v1/chat/completions`, `/v1/responses` (stateless, `function` tools only) and
  `/v1/embeddings`, on `/v1` and `/{project_id}/v1`, in the OpenAI shapes; SSE streaming with `[DONE]` for chat.
- 422 for a missing model (`missing_model`), an unknown one (`model_not_found`) and a route the model is not
  served on, with the documentation's example body:
  `{"error":{"code":422,"message":"endpoint '/v1/completions' is not supported for model '…'","type":"route_not_supported","param":""}}`.
- 423 "Model Locked" (no payment method, a Project rate limit or a user budget of 0): `WithLockedModels()`, or a
  key's `WithKeyBudget(name, tokens)` used up (the budget per key is the emulator's own device).
- 429 for requests or tokens per minute: `WithRequestsPerMinute`, `WithTokensPerMinute`.
- `x-ratelimit-limit|remaining|reset-requests|tokens` on answers (600 requests and 1,000,000 tokens a minute by
  default).
- The older error shape `{"object":"error","message","type","param","code"}` for Llama 3.3 and Gemma 3
  (`legacyErrors` per model).
- The model list: a subset of the serverless catalogue, chat and embeddings (`bge-multilingual-gemma2` 3584
  dimensions, `qwen3-embedding-8b` 4096). `WithModel(...)` adds one, `WithOnlyAddedModels()` serves only yours.

**Not reproduced:** the IAM API. The platform's two key modes (shared, pool) use keys the operator made and never
call IAM, so the emulator has none. A key per registration would need an IAM application, a group membership
and an API key per registration, with `IAMApplicationManager` and `IAMGroupManager` on the Organization; it is
not implemented.

The answers are a canned reply (`Emulated reply from {model}.`) and deterministic unit vectors, with token counts
of a quarter of the characters.

## The control plane: `/_emulator`

Unauthenticated, for tests:

| Call | Does |
| --- | --- |
| `GET/POST /_emulator/account` | the Project id; lock the models, set the rate limits |
| `GET /_emulator/keys` | the keys by name and access key (never the secret key), usage, requests |
| `POST /_emulator/keys/{name}` | `{budget, clearBudget, revoked, resetUsage}` |
| `GET/DELETE /_emulator/requests` | what reached the service (path, Project in the path, key name, model, status, body, headers without `Authorization`) |
| `GET/POST/DELETE /_emulator/faults` | inject a failure: `{status, model, type, message, count, retryAfterSeconds}` |

## Running it

`RunAsEmulator` pulls `ghcr.io/pksorensen/scaleway-emulator` at the package's version by default.
`e.FromSource(path)` runs `src/Scaleway.Emulator` with `dotnet` instead (what the samples in this repository
do), `e.FromDockerfile(context)` builds the image locally, `e.WithImage(image, tag)` pins another.
`e.WithInMemoryState()` forgets usage between runs; otherwise it is kept in the data directory.
