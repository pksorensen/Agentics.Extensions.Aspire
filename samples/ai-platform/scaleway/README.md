# ai-platform/1 in front of Scaleway Generative APIs

The platform emulator with Scaleway Generative APIs as its only model source: two chat models and an embeddings
model, published as `FR` (Scaleway documents its Serverless models as hosted in Paris; the platform pins nothing),
and Scaleway IAM API keys as the platform's upstream keys.

```bash
dotnet user-secrets set Parameters:scaleway-access-key '<access key, SCW…>'
dotnet user-secrets set Parameters:scaleway-secret-key '<secret key>'
dotnet user-secrets set Parameters:scaleway-project-id '<project id>'          # Scaleway:ProjectScoped=true only
dotnet user-secrets set Parameters:scaleway-secret-key-2 '<another secret key>' # pool only, -2, -3, …
dotnet user-secrets set Parameters:scaleway-admin-secret-key '<IAM key>'        # registration only
aspire start                                   # platform on http://localhost:7774
```

The key needs a policy that grants `GenerativeApisModelAccess` (or `GenerativeApisFullAccess`) on the Project. A
key that authenticates but lacks it answers 403 on every inference call, which the platform reports as its own 502
("The model service refused the platform's credentials"), never as the caller's `invalid_credential`.

## Without Scaleway: `Scaleway:Emulated=true`

```bash
Scaleway__Emulated=true aspire start                                   # no secrets, no account, no spend
Scaleway__Emulated=true Scaleway__UpstreamKeys=pool Scaleway__ProjectScoped=true aspire start
Scaleway__Emulated=true Scaleway__UpstreamKeys=registration aspire start   # the emulator's IAM API mints the keys
```

The Scaleway emulator (`AddScaleway("scaleway").RunAsEmulator()`, built from this checkout) answers on
`http://localhost:7772` with seeded keys (and a seeded Project with `ProjectScoped`), and the platform is wired
to it with `ai.WithScaleway(scaleway, s => …)`. The models answer with the emulator's canned reply. Its state is
in `.local/scaleway/`.

Ports: the platform on 7774, the dashboard on 7775, OTLP on 7776, the resource service on 7779, the emulator on 7772.

## Conformance probe

Run on 2026-12-14 with `aspire start` (Aspire 17 CLI) and the conformance probe with
`--models chat-eu --admin-user anders.berg@tangkraft.test`:

| Run | MUST | SHOULD |
| --- | --- | --- |
| emulated, `shared` | 20 pass, 0 fail, 12 n-a | 5 pass, 0 fail, 0 n-a |
| emulated, `pool` (2), `ProjectScoped` | 20 pass, 0 fail, 12 n-a | 5 pass, 0 fail, 0 n-a |
| **live**, `shared`, `ProjectScoped` | 13 pass, 5 fail, 14 n-a | 2 pass, 1 fail, 2 n-a |
| emulated, `shared`, `ProjectScoped`, its key revoked | 13 pass, 5 fail, 14 n-a | 2 pass, 1 fail, 2 n-a |

The live key held no Generative APIs permission, so every inference call was Scaleway's 403. The failing rows
(D9.4-1, D9.4-2, D9.7-1, D9.8-4, D9.8-5, D9.8-7) are the rows that need one successful inference call; each
answered the platform's 502, as designed. The last line reproduces that with the emulator: every row and every
verdict equals the live run. Of the twelve n-a MUST rows of a working run, six are the Anthropic surface, which
Scaleway does not have, five need `--inspect` and one a second stage; the live run adds D9.6-5 and D9.7-2 (and
SHOULD D9.4-5, D9.7-3), which need a successful call to read.

## The key toggle

`Scaleway:UpstreamKeys` in `appsettings.json` (or `--Scaleway:UpstreamKeys=pool`); any other value stops the AppHost:

| Mode | What the platform does at Scaleway |
| --- | --- |
| `shared` | Uses `scaleway-secret-key` for every request. |
| `pool` | Uses `scaleway-secret-key` and `scaleway-secret-key-2` … `-{PoolSize}` in one rotation; a key Scaleway refuses (403) is skipped for a while and the request goes to the next. A 423 or 429 is not retried on another key: its documented causes apply to every key in the Project. |
| `registration` | Mints, with `scaleway-admin-secret-key`, one IAM application and API key per registration, named `aipp-{instance}-scaleway-{project}.{app}.{stage}-{time}`. The applications join one group, `aipp-{instance}-scaleway-group`, whose one policy grants `GenerativeApisModelAccess` on the Project. A credential's `readyAt` is 1 s on (measured: a new key worked on its first call). Revoking the last credential deletes the application; the platform refuses the credential at once, while Scaleway answers the deleted key for about a minute more. Every 5 minutes the platform deletes its own applications that no credential refers to, once older than 2 minutes; nothing outside its prefix is touched. |

Registration mode in numbers: an Organization holds 100 applications and 100 API keys by default, the platform's
own keys included, so a few under 100 registrations; a refused mint is 503 `upstream_capacity_exhausted`, and the
half-made application is deleted again. Scaleway has **no spending cap per key**: the platform's own limits are the
only cap per registration, and there is no `upstream_budget_exhausted` from Scaleway. A Project-wide daily or monthly
token budget per model ("user budget", in the console's consumption limits) is a backstop that applies to every key
alike; Scaleway documents a budget of 0 as 423 Model Locked, which the caller gets as the platform's 503 with
`Retry-After` (what Scaleway answers once a budget above 0 is used up was not measured). For a test against a real Organization use
`--Scaleway:KeyPrefix=aipp-test- --Scaleway:KeyLifetimeHours=2`.

## What a consumer sees

An `aip_` key and nothing else. A Scaleway secret key, access key or Project id is not in a credential, in
discovery, in an error body or in a response header, and a secret key is not in the platform's log; Scaleway's
`server`, `x-request-id` and `x-ratelimit-*` headers stay at the platform. The Project id is in the operator's own
log, as part of the upstream URL the HTTP client logs.
