# ai-platform/1 in front of the OpenAI API

The platform emulator with the OpenAI API as its only model source: two chat models and an embeddings model on the
OpenAI surface, and keys the platform mints in its own OpenAI project as its upstream keys.

```bash
dotnet user-secrets set Parameters:openai-admin-key '<organisation admin key>'   # pool and registration
dotnet user-secrets set Parameters:openai-key '<project API key>'               # shared only
aspire start                                   # platform on http://localhost:7774
```

## Without OpenAI: `OpenAI:Emulated=true`

```bash
OpenAI__Emulated=true OpenAI__UpstreamKeys=registration aspire start    # no secrets, no account, no money
```

The OpenAI organisation emulator (`AddOpenAIOrganization("openai").RunAsEmulator()`, built from this checkout)
answers on `http://localhost:7772` with a seeded project key and admin key, and the platform is wired to it with
`ai.WithOpenAIOrganization(openai, o => …)`. Every key mode works as it does at OpenAI: in `pool` and
`registration` the platform creates its project, service accounts and keys with spend limits at the emulator. The
models answer with the emulator's deterministic echo. Its state is in `.local/openai/`.

Ports: the platform on 7774, the dashboard on 7775, OTLP on 7776, the resource service on 7779, the emulator on 7772.

Run on 2026-12-14 with `aspire start` (Aspire 17 CLI), the conformance probe with
`--models chat-fast --admin-user anders.berg@tangkraft.test`:

| Mode | MUST | SHOULD | Against the real API (2026-12-13, run 2) |
| --- | --- | --- | --- |
| `registration` | 20 pass, 0 fail, 12 n-a | 5 pass, 0 fail | 20 / 0 / 12, SHOULD 5 / 0 |
| `pool` (2) | 20 pass, 0 fail, 12 n-a | 5 pass, 0 fail | 20 / 0 / 12, SHOULD 5 / 0 |
| `shared` | 20 pass, 0 fail, 12 n-a | 5 pass, 0 fail | 20 / 0 / 12, SHOULD 5 / 0 |

OpenAI's models speak only the OpenAI surface, so the Anthropic-surface rows are n-a, as are the rows that need
`--inspect` or a second stage.

With the Draft 3 probe (more rows, `registration` mode, 2026-12-14): **MUST 32 pass, 0 fail, 26 n-a; SHOULD 7 pass, 0 fail, 3 n-a**. The rows only a fixture upstream can provoke (D9.7-5/6, D9.8-11..13, D14-2) are judged in `tests/AIPlatform.Emulator.Tests/ConformanceProbeTests.cs`, not here.

## The key toggle

`OpenAI:UpstreamKeys` in `appsettings.json` (or `--OpenAI:UpstreamKeys=pool`); any other value stops the AppHost:

| Mode | What the platform does at OpenAI |
| --- | --- |
| `shared` | Uses the project key you gave it for every request. Mints nothing. |
| `pool` | Creates its project (`ProjectName`), mints `PoolSize` service-account keys with `SpendLimitUsd` each, spreads requests over them and rotates on demand or every `RotateMinutes`. |
| `registration` | One service account and key per registration, with a monthly spend limit. It is deleted while the registration is suspended (OpenAI cannot disable a key) and when its last credential is revoked, and minted again on resume. |

OpenAI projects can only be archived, never deleted, so keep a recognisable `ProjectName` in a shared
organisation. `OpenAI:CleanUp=true` asks for the admin key in shared mode too, so the platform can delete the
service accounts an earlier pool or registration run made.

## What a consumer sees

An `aip_` key and nothing else. An OpenAI key, project id or organisation id is not in a credential, in discovery,
in an error body, in a log line or in a response header.

## Seat plans (optional)

Set `OpenAI:SeatPlan=true` to accept vendor seats on this demo's existing inference base URL.
The default is false. The AppHost uses one `SeatPlan(seatPrice: 30)` setting, with USD/month
pricing. It configures SQLite storage, required telemetry with content rejected, and the platform
repository mapping `https://git.example.test/tangkraft/demo-a` → `demo-a`.

```sh
OpenAI__Emulated=true OpenAI__SeatPlan=true aspire start --isolated --apphost apphost.csproj --non-interactive
aspire wait ai-emulator --non-interactive
```

Emulated mode seeds the fictional people on the vendor emulator. The platform learns them from their
first verified call. Live mode uses the client's normal vendor login and needs profile verification
before creating observed seats. There is no AppHost roster, plan id or plan-type switch.

Generated files live in `.local/clients/codex/`, with local logins under `emulated/<email>/`.
Use **Generate client files** on `ai` to regenerate templates and rotate emulator tokens. Provision
the `ai-codex-telemetry` secret only into private copies of the literal `${AIP_TELEMETRY_TOKEN}`
placeholder. Follow [the seat-plans sample](../../seat-plans/README.md) for client commands and
[the v2 specification](../../../docs/specs/seat-plans.md) for exact inference and auxiliary URLs.

Read `GET /api/v1/plans` with an `ai.admin` Bearer, then use each returned derived id for
`/api/v1/plans/{id}/{allocation|compliance|calls|seats}`. Organisation locks flag unlisted traffic
while still relaying. Header attribution beats repository telemetry, then session mapping;
idle observed seats and unresolved usage remain `unattributed`.
