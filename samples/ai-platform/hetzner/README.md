# ai-platform/1 in front of Hetzner

The platform emulator with Hetzner's Inference API as its only model source: three models in Hetzner's own
EU data centres, served on both surfaces (`/openai/v1` and `/anthropic/v1`), and Hetzner inference tokens as
the platform's upstream keys.

```bash
dotnet user-secrets set Parameters:hetzner-key '<inference token>'
dotnet user-secrets set Parameters:hetzner-api-token '<Hetzner API token, read/write>'   # pool / registration
aspire start                                   # platform on http://localhost:7774
```

## Without Hetzner: `Hetzner:Emulated=true`

```bash
Hetzner__Emulated=true Hetzner__UpstreamKeys=pool aspire start    # no secrets, no account, no money
```

The Hetzner emulator (`AddHetzner("hetzner").RunAsEmulator()`, built from this checkout) answers on
`http://localhost:7772` (inference) and `:7773` (management), with a seeded inference key and API token, and the
platform is wired to it with `ai.WithHetzner(hetzner, h => …)`. Every key mode works as it does at Hetzner: in
`pool` and `registration` the platform mints, labels, lists and deletes tokens at the emulator. The models answer
with the emulator's deterministic placeholder text (no scenarios are loaded). Its state is in `.local/hetzner/`.

Ports: the platform on 7774, the dashboard on 7775, OTLP on 7776, the resource service on 7779, the emulator on
7772 and 7773.

Run on 2026-12-13 in `pool` mode with `aspire start` (Aspire 17 CLI): the platform minted two labelled tokens at
the emulator and left the seeded one unused; the .NET smoke client passed 10 of 10; the conformance probe with
`--models chat-eu --admin-user anders.berg@tangkraft.test` gave **MUST 26 pass, 0 fail, 6 n-a; SHOULD 5 pass, 0 fail**, the same as against Hetzner (the
n-a rows need `--inspect` or a second stage). Without `--admin-user` the suspension row (D9.8-4) is n-a too: 25/0/7. Re-run on 2026-12-14 on the branch with all four upstreams: the same 26/0/6, SHOULD 5/0. With the Draft 3 probe (more rows, `pool` mode, 2026-12-14): **MUST 38 pass, 0 fail, 20 n-a; SHOULD 6 pass, 1 fail, 3 n-a**. The SHOULD failure is D9.8-8: the platform relays the Hetzner emulator's own diagnostic header `x-hetzner-emulator-scenario`, which is not on the §9.6 allow-list. The rows only a fixture upstream can provoke (D9.7-5/6, D9.8-11..13, D14-2) are judged in `tests/AIPlatform.Emulator.Tests/ConformanceProbeTests.cs`, not here.

## The key toggle

`Hetzner:UpstreamKeys` in `appsettings.json` (or `--Hetzner:UpstreamKeys=pool`); any other value stops the AppHost:

| Mode | What the platform does at Hetzner |
| --- | --- |
| `shared` | Uses the inference token you gave it for every request. Needs no API token and mints nothing. |
| `pool` | Mints `PoolSize` tokens labelled `aip-platform`, `aip-upstream`, `aip-mode=pool`, spreads requests over them, skips a token that hit its cap or a rate limit, and rotates on demand (`POST /api/v1/admin/upstreams/hetzner/rotate`) or on a schedule, new token first. |
| `registration` | One token per registration (1:1). Its monthly cost cap is the registration's `tokensPerMonth` × `EurPerMillionTokens`, clamped to Hetzner's 1.00–20000.00. Suspend deletes it (Hetzner cannot pause a token), resume mints a new one, revoking the last credential deletes it. |

Hetzner allows 20 inference tokens per account. When the account is full a registration still gets its
platform key, and a request answers `502` saying no key could be issued, until there is room.

The platform only ever changes or deletes tokens that carry its own labels; your own tokens in the same project
are never touched. Flipping the toggle is safe: on the next start (same data directory) the platform deletes the
tokens it minted in the earlier mode, also in `shared` as long as the API token is still configured. If you delete
`.local/` (the data directory) while in `pool` or `registration`, the platform can no longer recognise its old
tokens: delete them in the Hetzner Console (they carry `aip-mode`). `GET /api/v1/admin/upstreams/hetzner/native-usage` (admin) shows each of the
platform's tokens with its month-to-date usage per model, by token id, never by key.

## What a consumer sees

An `aip_` key and nothing else. A Hetzner key is not in a credential, in discovery, in an error body, in a log
line or in a response header; error bodies that would quote one are scrubbed. Whether a platform should ever
hand out the upstream key is open for spec Draft 3 and is not implemented.

| Hetzner says | The caller gets |
| --- | --- |
| (a model the platform does not grant) | `403 model_not_allowed` from the platform's own gate, before Hetzner is asked |
| 401 `inference error: …` (a catalogue entry Hetzner does not serve, e.g. a retired id) | `502`, never `invalid_credential`; no Hetzner API call, no second request |
| 429 naming the cost cap (wording not yet captured live) | registration mode: `429 token_limit_exceeded`, `ai-platform-limit: tokensPerMonth`, Hetzner's `Retry-After` or else to the end of the month. Shared and pool mode (the operator's cap, no registration's): `503 api_error` with Hetzner's `Retry-After` or else 300 s, no protocol limit named. A pool parks the token only once Hetzner's usage confirms the cap is spent |
| 429 rate limit | a native `429` with Hetzner's `Retry-After` |
