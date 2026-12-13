# Agentics.Extensions.Aspire.Hetzner

Hetzner's Inference API as an Aspire resource. Under `aspire publish`, and under `aspire start`
without an emulator, it is the real service: `https://inference.hetzner.com/v1` and
`https://api.hetzner.com/v1`, with the key and the API token as secret parameters. Under
`aspire start`, `.RunAsEmulator()` runs a local **Hetzner emulator** instead, so tests of a
Hetzner-backed AI platform cost nothing and answer the same way every time.

```csharp
var hetzner = builder.AddHetzner("hetzner")
    .RunAsEmulator(e => e
        .WithScenarios("scenarios")          // Foundry-emulator playback scenarios (*.yaml, *.json)
        .WithTokenLimit(20)                  // 21st token: 403 resource_limit_exceeded
        .WithInferencePort(7774)             // pin the ports when a URL must be a string at build time
        .WithManagementPort(7775));

builder.AddProject<Projects.Api>("api")
    .WithReference(hetzner);   // HETZNER_INFERENCE_URL, HETZNER_API_URL, HETZNER_INFERENCE_KEY, HETZNER_API_TOKEN
```

Real service: set the two parameters (`Parameters:hetzner-key` is an inference token, `hit_…`;
`Parameters:hetzner-api-token` is a Hetzner Console API token) in user secrets or the deployment.
Under the emulator both parameters are seeded instead: the key and API token are generated on the first
run and kept in `.local/hetzner/{name}/credentials.json` beside the AppHost, so they stay the same
between runs. They open the local emulator and nothing else.

## The two settings a platform needs

A platform that uses Hetzner (an AI gateway's `WithHetzner`, a key provider that mints inference
tokens per customer) needs exactly two base URLs, and gets the emulator by swapping them:

| Setting | Real | Emulator | From the resource |
| --- | --- | --- | --- |
| Inference base URL | `https://inference.hetzner.com/v1` | `http://localhost:{inference port}/v1` | `hetzner.Resource.InferenceUrl` (`ReferenceExpression`), or `InferenceUrlLiteral` (string) |
| Management base URL | `https://api.hetzner.com/v1` | `http://localhost:{management port}/v1` | `hetzner.Resource.ManagementUrl`, or `ManagementUrlLiteral` |

The credentials go with them: `hetzner.Resource.InferenceKey` and `hetzner.Resource.ApiToken` are
secret `ParameterResource`s in both modes. An API that takes the base URL as a plain string needs the
port pinned (`WithInferencePort`), since a dynamic port is known only once the app runs;
`InferenceUrlLiteral` is null otherwise.

The AI gateway takes the resource itself, real or emulated, and reads both URLs and both credentials from it
when the platform starts (endpoint expressions, so a dynamic port and a containerised platform work):

```csharp
var hetzner = builder.AddHetzner("hetzner").RunAsEmulator();
ai.WithHetzner(hetzner, h =>
{
    h.UpstreamKeys = HetznerUpstreamKeys.Pool(2);   // the platform mints at the emulator with its seeded API token
    h.Models(m => m.Add("chat-eu", "zai-org/GLM-5.3-Flash"));
});
```

## What the emulator does

**Inference** (`{inference}/v1`, `Authorization: Bearer hit_…` on every route):

- `GET /models`: every id Hetzner lists, canonical and lower-case alias. A response always names the canonical id.
- `POST /chat/completions` (+ `stream`, with running usage in every chunk under `stream_options.include_usage`).
  The answer is in vLLM's shape: reasoning in `message.reasoning`, and `id` = `chatcmpl-{x-request-id}`.
- `POST /responses` (+ `stream`): never stored. `background: true` is a 400 and `previous_response_id` a 404,
  both with Hetzner's own bodies. `GET /responses/{id}` is `404 route not found`.
- `POST /embeddings` on bge-m3: 1024-dimensional unit vectors, deterministic per text.
- `POST /messages` and `/messages/count_tokens` in Anthropic's shape. They take a Bearer key only: `x-api-key` is a 401.
  Kolibri answers with a `thinking` block before the text.
- Usage carries cached tokens (a re-sent conversation is cached) and reasoning tokens.
  `max_tokens` above 65,536 is clamped, not refused, and an answer that hits the limit is cut there.
- Every response carries `x-request-id`.

**Management** (`{management}/v1`, `Authorization: Bearer {API token}`):

- `GET/POST /inference_tokens`: paginated, with `name`, `label_selector` and `sort`.
- `GET/PUT/DELETE /inference_tokens/{id}`.
- `GET /inference_tokens/{id}/models`: this month's usage per model and line.
- `GET /inference_models` and `GET /inference_token_types`.
- Rules:
  - The key is returned once (`hit_` + 48 characters), and `key_prefix` is its first 12.
  - Names are unique.
  - `cost_cap` must be between 1.00 and 20000.00.
  - The 21st token is refused (the limit is configurable).
  - `DELETE` makes the key a 401 at once.
- Prices are the list prices in EUR per million tokens (net). Gross = net × (1 + VAT); VAT defaults to 0, because a
  business account is billed with reverse charge and the real API shows gross == net. `WithVat(0.25)` adds 25 %:

  | Model | Input | Cached | Output |
  | --- | --- | --- | --- |
  | GLM-5.3-Flash | 0.10 | 0.025 | 0.40 |
  | GLM-5.3 | 0.63 | 0.158 | 2.52 |
  | Kolibri-1 | 0.07 | 0.018 | 0.28 |
  | bge-m3 | 0.01 | – | – |

  Each line is rounded up to 0.0001 EUR, as Hetzner shows it.

**Limits and errors** (bodies measured against the real service on 2026-12-13 unless marked inferred):

| Case | Status | Body |
| --- | --- | --- |
| Unknown, missing, deleted or not-yet-propagated key; `x-api-key` | 401 | `unauthorized` (no content type) |
| Unknown model | 401 | `inference error: Unauthorized - unauthorized` |
| Body that is not JSON | 400 | `inference error: BadRequest - failed to parse request body: …` |
| Chat without `messages` | 400 | vLLM JSON error |
| 100 requests/min per model per key | 429 + `Retry-After` | `inference error: ResourceExhausted - rate limit exceeded` (inferred) |
| Month's cost ≥ `cost_cap` | 429 | `inference error: ResourceExhausted - token limit exceeded` (inferred) |
| Body over 32 MiB | 413 | `inference error: RequestEntityTooLarge - request body too large` (inferred) |

**Playback.** Replies come from scenarios in the Foundry emulator's YAML format, played by the same engine. A
request picks a scenario in one of these ways:

- the `x-hetzner-sim` (or `x-gateway-sim`) header, as `echo` or `scenario:<name>`;
- a scenario pinned to the model (`WithModelScenario`);
- a scenario pinned to the key (`WithToken(..., scenario:)`);
- a scenario's `trigger.promptRegex`.

Otherwise a deterministic fallback echoes the prompt. The response header `x-hetzner-emulator-scenario` names the
scenario that answered. `HETZNER_REQUEST_LOG_DIR` keeps every request body.

**Test knobs** (`/_emulator`, unauthenticated):

- `GET /tokens`
- `POST/DELETE /faults`: `{surface, status, model?, body?, count, retryAfterSeconds?}` fails the next matching requests.
- `POST /usage`: `{token|tokenId, model, input, cached, output}` puts usage on a key, for example to reach its cost cap.
- `GET /scenarios`
- `WithPropagationDelay(ms)` makes a new key answer 401 for that long.

State (tokens and usage) persists in `.local/hetzner/{name}/state.json` unless `WithInMemoryState()` is used.

Run it from source with `.FromSource("../src/Hetzner.Emulator/Hetzner.Emulator.csproj")` or
`.FromDockerfile(repoRoot)`. Otherwise it pulls `ghcr.io/pksorensen/hetzner-emulator` at the package's version.
