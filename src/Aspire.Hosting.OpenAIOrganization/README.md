# Agentics.Extensions.Aspire.OpenAIOrganization

An OpenAI API organisation as an Aspire resource. Under `aspire publish`, and under `aspire start` without an
emulator, it is the real API: `https://api.openai.com/v1`, with a project key and an organisation admin key as
secret parameters. Under `aspire start`, `.RunAsEmulator()` runs a local **OpenAI organisation emulator** instead.
Tests of an OpenAI-backed AI platform then cost nothing, need no OpenAI account and answer the same way every time.
That covers the data plane and the Admin API a platform uses to mint keys.

The name is `OpenAIOrganization`, not `OpenAI`, on purpose. Microsoft ships `Aspire.Hosting.OpenAI`, with
`AddOpenAI`, `OpenAIResource` and the namespace `Aspire.Hosting.OpenAI`: a model client. This package is the
organisation a platform administers — projects, service accounts, keys, spend limits, usage — and an AppHost can
reference both.

## Quick start

```csharp
var openai = builder.AddOpenAIOrganization("openai")
    .RunAsEmulator(e => e
        .WithProtectedProject("Tangkraft production")   // writes to it are logged and recorded
        .WithPort(7772));                               // pin the port when a URL must be a string at build time

builder.AddProject<Projects.Api>("api")
    .WithReference(openai);   // OPENAI_BASE_URL, OPENAI_API_KEY, OPENAI_ADMIN_KEY (+ OPENAI_EMULATOR=true)
```

To use the real API, set the two parameters in user secrets or the deployment. `Parameters:openai-key` is a
project key (`sk-proj-…`) and `Parameters:openai-admin-key` is an organisation admin key (`sk-admin-…`).

Under the emulator both parameters are seeded instead. The admin key, the default project's id and its project
key are generated on the first run and kept in `.local/openai/{name}/credentials.json` beside the AppHost, so
they stay the same between runs. They open the local emulator and nothing else.

`AddOpenAIOrganization(name, apiKey, adminKey)` takes parameters the AppHost already declares. Under the emulator
those are left alone, and the seeded keys are `{name}-emulator-key` and `{name}-emulator-admin-key`.

### With the AI gateway

`Agentics.Extensions.Aspire.AI` takes the resource itself, real or emulated. When the platform starts, it reads the
URL and both keys from it, so a dynamic port and a containerised platform work. Every key mode runs against the
emulator, with the platform minting through the emulated Admin API:

```csharp
var openai = builder.AddOpenAIOrganization("openai").RunAsEmulator();
ai.WithOpenAIOrganization(openai, o =>
{
    o.UpstreamKeys = OpenAIUpstreamKeys.PerRegistration(usdPerMillionTokens: 2.00m);   // or Shared, Pool(n), ProjectPerRegistration()
    o.Models(m => m.Add("chat-fast", "gpt-6.1-terra").Add("chat-big", "gpt-6.2-sol").Embeddings("embed", "text-embedding-3-small"));
});
```

`o.AdminKey` defaults to the resource's admin key whenever the platform mints. It does the same in shared mode
against an emulator, so the admin usage report works. Calling `RunAsEmulator` after `WithOpenAIOrganization` still
takes effect: the catalog is stamped again before start, and the platform waits for the emulator.

### Emulator options

| Method | What it does |
| --- | --- |
| `WithDefaultProject(name, residency)` | The seeded project that holds `{name}-key`. Default "Default project", `GLOBAL`. |
| `WithDefaultKeySpendLimit(cents)` | A monthly spend limit on the seeded key, in whole US cents. |
| `WithProtectedProject(name, refuseWrites)` | A project the platform must never touch. Every Admin API write to it is logged as a warning and listed at `GET /_emulator/protected-writes`; with `refuseWrites` it is also refused `403`. |
| `WithModel(id, in, out, reasoning, embedding, dimensions)` | The models served. The first call replaces the defaults. |
| `WithRetiredModel(id)` | Models that answer `404 model_not_found` "deprecated". The first call replaces the defaults (`gpt-5`, `gpt-5-mini`). |
| `WithUsageLag(seconds)` | How long a request takes to show in usage and costs. Default 0. |
| `WithProjectListLag(ms)` | How long a new project takes to show in the project list. Default 0. |
| `WithAllowListReachingExistingKeys()` | Applies an allow-list to keys minted before it. This is not the measured behaviour; use it to test the stricter case. |
| `WithCredit(usd)` | The organisation's prepaid credit. Past it, every inference is `429 insufficient_quota`. |
| `WithStreaming(chunkSize)` | Characters per streamed delta. Default 16. |
| `WithPort(port)`, `WithDataDir(path)`, `WithInMemoryState()` | Where it listens, and where and whether it keeps its state. |
| `WithImage(image, tag)`, `FromDockerfile(context)`, `FromSource(project)` | Which build runs: the `ghcr.io/pksorensen/openai-emulator` image at this package's version (the default), an image built from a checkout, or the project from source. |

The local control plane takes no authentication. These project and usage endpoints never show API key values.

- `GET /_emulator/projects`
- `GET /_emulator/protected-writes`
- `GET /_emulator/requests` (key ids only)
- `GET /_emulator/admin-calls`
- `POST /_emulator/usage` (`{keyId, model, api, input, output}`), which puts spend on a key
- `POST /_emulator/credit` (`{usd}`)

## Seat plans

The emulator has one ChatGPT workspace, with a `team` plan by default. Set `SeatPlan` in
`OPENAI_EMULATOR_JSON` or seed it from the AppHost.

```csharp
.RunAsEmulator(e => e.WithSeatPlan(new OpenAISeatPlan(
    PlanType: "business", WorkspaceName: "Test Fleet",
    Seats: [new("pilot@seat.test", "Test Pilot", "user-pilot")],
    Primary5h: 100_000, Secondary7d: 1_000_000)))
```

Use `PUT /_emulator/workspace` with the same plan fields to configure an empty workspace.
`GET /_emulator/workspace` returns its UUID, name, plan type and seats. Workspace and user IDs are generated
if omitted. Use fictional `.test` addresses and keep the unauthenticated control plane local.

- `POST /_emulator/seats` with `{"email":"crew@seat.test","name":"Test Crew"}` creates a seat and returns
  the complete Codex `auth.json`. Write it directly to a fresh `$CODEX_HOME/auth.json`.
- `GET /_emulator/seats` lists user IDs. `POST /_emulator/seats/{userId}/token` issues a new `auth.json`
  for a seeded or existing seat, replacing the previous token. `DELETE` on that path revokes it.
  The access and ID tokens are valid for 31 days. Verify their RS256 signatures with the emulator's
  `GET /.well-known/jwks.json`. Only the current access token authenticates backend requests.
- `PUT /_emulator/config/bundle` sets the policy returned by `GET /backend-api/wham/config/bundle` for
  `business` and `enterprise`. Send `{"config_toml":{"enterprise_managed":[]},"requirements_toml":{"enterprise_managed":[]}}`
  with any number of `{id,name,contents}` entries in each array. Both default to empty. Codex skips this
  fetch on `team`, where the endpoint returns 404.
- `GET /_emulator/seat-calls` reports the authenticated user and workspace, time, model, token counts,
  status and client request, conversation, session and thread IDs. API project usage and credits stay separate.

Each rolling window charges `(output + input / 5) × model weight`. Set `ModelWeights` by model ID, default 1.
The `x-codex-*` headers report whole percentages and Unix reset times for five hours and seven days. At 100%
of either capacity the attempted usage is reported with `429 usage_limit_reached`. Refusals spend no quota.

Codex requires HTTPS. Configure the standalone host with `ASPNETCORE_URLS=https://127.0.0.1:7772` and
`ASPNETCORE_Kestrel__Certificates__Default__Path` pointing to a CA-signed leaf PFX with a private key and
a matching IP subject alternative name. Set `CODEX_CA_CERTIFICATE` to the CA PEM. In the isolated
`$CODEX_HOME/config.toml`, use the same origin for both URLs.

```toml
model = "gpt-emu"
chatgpt_base_url = "https://127.0.0.1:7772/backend-api/"
openai_base_url = "https://127.0.0.1:7772/backend-api/codex"
```

The WebSocket upgrade on `GET /backend-api/codex/responses` returns 404. Codex falls back to HTTPS POST
and receives Responses API events over SSE. Run the offline tests with a throwaway CA and leaf using
`RUN_CODEX_REAL_CLIENT=1 dotnet test tests/OpenAIOrganization.Emulator.Tests --filter Category=RealClient`.

## What is emulated, what was measured, what is not emulated

"Measured" means checked against the real API on 2026-12-13 and recorded in the measurement round's two documents:

- `openai-live-measurements.md`, the "Measurements" table and "Usage and costs lag" (**M** below)
- `openai-findings.md`, the "Capability per platform operation" and "Not verified live" sections (**F** below)
- the raw responses of the first read-only probe, `openai-probe/` (**P** below)

All three live in the workspace's `data/tmp/aipp-thin/` folder, not in this repository. "Documented" means taken
from OpenAI's API reference; "assumed" means neither measured nor documented, and is listed under the deviations.

The measured behaviours are pinned by tests in `tests/OpenAIOrganization.Emulator.Tests`, one per behaviour.

| Behaviour | Emulated as | Source |
| --- | --- | --- |
| Chat Completions | Non-stream and stream. The answer names the requested model, not a dated snapshot. `completion_tokens` includes the reasoning tokens. The usage detail fields include `cache_write_tokens`. | M: Chat, Model echo |
| Streaming | The model is named in every chunk, and every chunk has an `obfuscation` field. The first delta is `{role, content:"", refusal:null}`. With `include_usage`, a last chunk has `choices:[]` and the usage, then `[DONE]`. | M: Streaming |
| `max_tokens` on a gpt-6 model | `400 unsupported_parameter`, param `max_tokens`. `max_completion_tokens` works. | M |
| Responses API | Non-stream and stream (the event sequence with `sequence_number`). Status `completed`. The usage includes `cache_write_tokens_details`. | M (non-stream); stream events documented |
| Embeddings | `text-embedding-3-small`: 1536 dimensions, usage `{prompt_tokens, total_tokens}`. `dimensions` and `encoding_format: base64` are supported. | M; options documented |
| `GET /v1/models` | The current models, filtered at once by the project's allow-list. | M |
| Retired models | `gpt-5` and `gpt-5-mini`: `404 model_not_found` "has been deprecated". | M (gpt-5-mini) |
| Admin key on the data plane | `403` with `error` as a plain string (missing scope `api.model.read`). | P (`models_w_admin`) |
| Deleted key | Refused on the next request. On `/v1/models`: `401 invalid_api_key` with the key masked. On inference: `401 token_invalidated` with type null and a top-level `status`. | M: Delete, then refused |
| New key | Usable at once, with no propagation delay. | M: Create, then key usable |
| Projects | Create, list, get, modify, archive. Archive only: there is no delete (F), and a DELETE is the unknown-route 404 (assumed). `residency` is kept and returned (documented). A new project is readable by id at once and listed after `WithProjectListLag` (measured ~5.7 s). | M: Project create; F |
| Service accounts | Create returns `api_key.value` once, never again. Ids are `user-…`. Delete answers `organization.project.service_account.deleted` and takes its keys with it. In an archived project even a read is `400 project_archived`. | M (create, delete, `user-` ids); F (`project_archived` on list); object names documented; taking the keys along assumed |
| API keys | List, get, update (scopes, expiry, spend limit) and delete. Delete answers `deleted: true`; a get after it is `404 object_not_found`. | M; the update fields documented |
| Spend limit | `threshold_amount` in whole US cents, at least 1. `currency` must be `"USD"`: `"usd"` is `400 invalid_value`, param `spend_limit.currency`. The echo is `enforcement.status: inactive`. | M |
| Spend-limit enforcement | **Not measured.** When a key's month reaches its cap, the emulator answers `429 insufficient_quota` with the documented wording. The real answer has never been observed. | F: Not verified live |
| Model permissions | `404 object_not_found` until set. An allow-list or deny-list reaches only keys minted after it, unless `WithAllowListReachingExistingKeys`. A key it reaches gets `403 model_not_found` "Project … does not have access to model …". | M |
| Rate limits | The measured entry, listed only for allowed models. Above the organisation's limit: `400 organization_rate_limit_exceeded`, param null. RPM and TPM are enforced per project and model with `429 rate_limit_exceeded`, `Retry-After` and `x-ratelimit-*`. | M (entry, 400); the 429 documented |
| Usage and costs | Usage is grouped by project, key and model; costs by project, key and line item, at list prices. `group_by` is a repeated parameter, and a comma-joined value is `400 invalid_value` naming the supported values. Data appears after `WithUsageLag`, all at once. | F (repeated `group_by`); P (`costs`, the comma 400); M (~15 min lag); prices assumed (terra $1/$5 per M; sol $2/$10) |
| Error envelope | `{error:{message,type,param,code}}`. An unknown route is 404 "Invalid URL (METHOD /path)" with a null code. | M (envelope); the unknown-route wording assumed |
| Protected project | Writes are logged as warnings and recorded; with `refuseWrites` they are refused `403 protected_project`. | The emulator's own feature |

**Not emulated:**

- Model output. Answers are a deterministic echo that names the model and quotes the prompt. There is no
  scenario playback; the Hetzner emulator's Foundry scenarios are not wired in here.
- Tool calls, structured outputs, logprobs, audio, images, files, batches, fine-tuning, assistants, vector
  stores, realtime and moderation.
- Users, invites, admin keys, organisation settings, audit logs, certificates and project users or groups.
- Regional hosts. Residency is stored and returned, but every project answers on the same URL.
- The way usage fills in piecemeal, with requests first and output tokens later (M: "Usage and costs lag").
  Usage arrives after the lag in one piece.
- Cached-input accounting. `cached_tokens` is always 0.
- Project rate-limit headers beyond the `x-ratelimit-*` four, and organisation-level (as opposed to project-level)
  limits.
- Whether an allow-list reaches an existing key after more than 80 s (F: Not verified live). The emulator keeps
  the measured 80 s behaviour indefinitely.

## Deviations from what was measured

- **Spend limit reached.** The emulator answers `429 insufficient_quota` the moment the month's spend reaches
  the cap, and `enforcement.status` turns `enforcing`. The real limit was never reached in a run, and the real
  enforcement probably acts on the lagging cost data.
- **Allow-list on an existing key.** It is never applied unless configured. Measured: not applied within 80 s.
- **Writes to an archived project.** They answer `400 project_archived`. This was measured only for listing an
  archived project's service accounts.
- **Usage lag.** The default is 0, so tests do not wait. The measured lag was 15 minutes or more.
- **Assumed, not measured:** the unknown-route 404 wording, a DELETE on a project being that 404, a service
  account's delete taking its keys with it, and the list prices (only terra's $1/$5 per million is implied by the
  measured costs; sol's input price is a guess).
