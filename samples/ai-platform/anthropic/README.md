# ai-platform/1 in front of the Anthropic API

The platform emulator with the Anthropic API as its only model source: Haiku, Sonnet and Opus on both surfaces
(`/anthropic/v1`, and `/openai/v1` for `chat-fast`), and Anthropic API keys as the platform's upstream keys.

```bash
dotnet user-secrets set Parameters:anthropic-key '<API key made in the Console>'
dotnet user-secrets set Parameters:anthropic-key-1 '<another key>'            # pool only, -1 .. -PoolSize
dotnet user-secrets set Parameters:anthropic-admin-key '<Admin API key>'      # only with Anthropic:AdminKey=true
aspire start                                   # platform on http://localhost:7774
```

## Without Anthropic: `Anthropic:Emulated=true`

```bash
Anthropic__Emulated=true aspire start                                  # shared, with attribution
Anthropic__Emulated=true Anthropic__UpstreamKeys=pool aspire start     # no secrets, no account, no money
```

The Anthropic emulator (`AddAnthropicOrganization("anthropic").RunAsEmulator()`, built from this checkout) answers
on `http://localhost:7772` with a seeded API key, an admin key and one key per pool member, and the platform is wired
to it with `ai.WithAnthropic(anthropic, a => …)`. Under the emulator the admin key is always there, so key status,
usage and cost reports and pool suspension work in every mode. The models answer with the emulator's text echo. Its
state is in `.local/anthropic/`.

Ports: the platform on 7774, the dashboard on 7775, OTLP on 7776, the resource service on 7779, the emulator on 7772.

Run on 2026-12-14 with `aspire start` (Aspire 17 CLI), the conformance probe with
`--models chat-fast --admin-user anders.berg@tangkraft.test`:

| Mode | MUST | SHOULD | Against the real API (2026-12-13) |
| --- | --- | --- | --- |
| `shared`, attribution on | 26 pass, 0 fail, 6 n-a | 5 pass, 0 fail | 26 / 0 / 6, SHOULD 5 / 0 |
| `pool` (the upstream's key + 2) | 26 pass, 0 fail, 6 n-a | 5 pass, 0 fail | 26 / 0 / 6, SHOULD 5 / 0 |

The n-a rows need `--inspect` or a second stage. In shared mode the platform made one user profile per probe
registration at the emulator; in pool mode it spread requests over all three keys.

With the Draft 3 probe (more rows, `shared` mode, 2026-12-14): **MUST 37 pass, 0 fail, 21 n-a; SHOULD 7 pass, 0 fail, 3 n-a**. The rows only a fixture upstream can provoke (D9.7-5/6, D9.8-11..13, D14-2) are judged in `tests/AIPlatform.Emulator.Tests/ConformanceProbeTests.cs`, not here.

## The key toggle

`Anthropic:UpstreamKeys` in `appsettings.json` (or `--Anthropic:UpstreamKeys=pool`); any other value stops the AppHost:

| Mode | What the platform does at Anthropic |
| --- | --- |
| `shared` | Uses the one API key for every request. |
| `pool` | Uses `anthropic-key` plus `PoolSize` further keys in one rotation. A key Anthropic refuses is skipped; with an admin key an admin can take a key out of rotation and back (`POST /api/v1/admin/upstreams/anthropic/keys/{member}/suspend|resume`), which sets it inactive/active in the organisation. |

There is no key per registration: the Anthropic API cannot create keys. `Anthropic:Attribution` (default `true`)
makes one Anthropic user profile per registration and sends it as `anthropic-user-profile-id`, so a safety action
lands on that registration and not on the whole organisation. The platform owns the attribution in both forms: a
caller's request that carries the header is stripped of it, and one that carries the body field `user_profile_id`
(which the Messages API also reads) has it removed, with attribution on or off and on either data plane.
`Anthropic:DataPlane` (`full`, the default, or `passthrough`) chooses whether the platform rebuilds each request or
forwards its bytes; Claude Code's `metadata.user_id` is removed on both.

## What a consumer sees

An `aip_` key and nothing else. An Anthropic key is not in a credential, in discovery, in an error body, in a log
line or in a response header.

## Seat plans (optional)

Set `Anthropic:SeatPlan=true` to accept vendor seats on this demo's existing inference base URL.
The default is false. The AppHost uses one `SeatPlan(seatPrice: 150)` setting, with USD/month
pricing. It configures SQLite storage, required telemetry with content rejected, and the platform
repository mapping `https://git.example.test/tangkraft/demo-a` → `demo-a`.

```sh
Anthropic__Emulated=true Anthropic__SeatPlan=true aspire start --isolated --apphost apphost.csproj --non-interactive
aspire wait ai-emulator --non-interactive
```

Emulated mode seeds the fictional people on the vendor emulator. The platform learns them from their
first verified call. Live mode uses the client's normal vendor login and needs profile verification
before creating observed seats. There is no AppHost roster, plan id or plan-type switch.

Generated files live in `.local/clients/claude/`, with local logins under `emulated/<email>/`.
Use **Generate client files** on `ai` to regenerate templates and rotate emulator tokens. Provision
the `ai-claude-telemetry` secret only into private copies of the literal `${AIP_TELEMETRY_TOKEN}`
placeholder. Follow [the seat-plans sample](../../seat-plans/README.md) for client commands and
[the v2 specification](../../../docs/specs/seat-plans.md) for exact inference and auxiliary URLs.

Read `GET /api/v1/plans` with an `ai.admin` Bearer, then use each returned derived id for
`/api/v1/plans/{id}/{allocation|compliance|calls|seats}`. Organisation locks flag unlisted traffic
while still relaying. Header attribution beats repository telemetry, then session mapping;
idle observed seats and unresolved usage remain `unattributed`.
