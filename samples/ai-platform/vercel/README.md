# ai-platform/1 in front of Vercel AI Gateway

The platform emulator with Vercel AI Gateway as its only model source: two chat models and an embeddings model,
checked against the gateway's catalogue at start, and AI Gateway keys as the platform's upstream keys.

```bash
dotnet user-secrets set Parameters:vercel-key '<AI Gateway key>'
dotnet user-secrets set Parameters:vercel-key-2 '<another AI Gateway key>'    # pool only, -2, -3, …
dotnet user-secrets set Parameters:vercel-account-token '<Vercel account access token>'   # registration only
aspire start                                   # platform on http://localhost:7774
```

## Without Vercel: `Vercel:Emulated=true`

```bash
Vercel__Emulated=true Vercel__EmulatorPaidPlan=true aspire start                          # no secrets, no account, no credit
Vercel__Emulated=true Vercel__EmulatorPaidPlan=true Vercel__UpstreamKeys=pool aspire start
Vercel__Emulated=true Vercel__UpstreamKeys=registration aspire start                       # keys minted through the emulated account API
```

The Vercel AI Gateway emulator (`AddVercelAIGateway("vercel").RunAsEmulator()`, built from this checkout) answers on
`http://localhost:7772` with a seeded default key and one seeded key per pool member, and the platform is wired to
it with `ai.WithVercelAIGateway(vercel, v => …)`. The models answer with the emulator's canned reply. Its state is in
`.local/vercel-ai-gateway/`.

By default the emulator keeps the free tier's limit of 5 requests a minute per model, as a real hobby account does.
`Vercel:EmulatorPaidPlan=true` lifts it (`e.WithPaidPlan()`).

Ports: the platform on 7774, the dashboard on 7775, OTLP on 7776, the resource service on 7779, the emulator on 7772.

Run on 2026-12-14 with `aspire start` (Aspire 17 CLI), the conformance probe with
`--models chat-fast --admin-user anders.berg@tangkraft.test`:

| Mode | MUST | SHOULD | Against the real gateway (2026-12-13, free tier) |
| --- | --- | --- | --- |
| `shared`, free tier | 23 pass, 3 fail, 6 n-a | 4 pass, 1 fail | 23 / 3 / 6, SHOULD 4 / 1, the same rows |
| `shared`, paid plan | 26 pass, 0 fail, 6 n-a | 5 pass, 0 fail | — |
| `pool` (2), paid plan | 26 pass, 0 fail, 6 n-a | 5 pass, 0 fail | — |
| `registration`, free tier | 23 pass, 3 fail, 6 n-a | 4 pass, 1 fail | 23 / 3 / 6, SHOULD 4 / 1, the same rows (2026-12-14, keys capped at $1) |

The free-tier failures (D9.7-1, D9.7-3, D9.8-4, D9.8-5) are the gateway's 5-a-minute limit answering before the row
can test what it is about; they are not platform defects, and they pass without the limit. With the Draft 3 probe (more rows, `shared` mode, 2026-12-14): on the paid plan **MUST 38 pass, 0 fail, 20 n-a; SHOULD 7 pass, 0 fail, 3 n-a**; on the free tier D9.7-1 failed with `429 upstream_rate_limited` (the gateway's 5-a-minute limit again, mapped correctly), which the probe now reports as n-a rather than as the registration's limit: on the free tier **MUST 35 pass, 0 fail, 23 n-a; SHOULD 6 pass, 0 fail, 4 n-a**. The rows only a fixture upstream can provoke (D9.7-5/6, D9.8-11..13, D14-2) are judged in `tests/AIPlatform.Emulator.Tests/ConformanceProbeTests.cs`, not here. In `registration` mode
the limit still bites after one call: on the free tier it applies to the account per model, not to each key. Against
the real gateway the run minted four keys (main, limit, suspend, and its re-mint after resume; the platform deleted
the suspended one on suspend, three were left to clean up), each usable at its `readyAt` about 3 s after the mint,
and cost $0.0008. Under the Aspire 17 CLI, `~/.aspire/secrets/<UserSecretsId>` overrides `dotnet user-secrets`: a
stale `vercel-account-token` there makes every mint fail with 403 from `/v2/teams`.

## The key toggle

`Vercel:UpstreamKeys` in `appsettings.json` (or `--Vercel:UpstreamKeys=pool`); any other value stops the AppHost:

| Mode | What the platform does at the gateway |
| --- | --- |
| `shared` | Uses the one AI Gateway key for every request. |
| `pool` | Uses `vercel-key` and `vercel-key-2` … `vercel-key-{PoolSize}` in one rotation, and moves off a key the gateway refuses. |
| `registration` | Mints one AI Gateway key per registration with `vercel-account-token` (a Vercel account access token, not an AI Gateway key), named `aipp-tangkraft-sample-vercel-{project}.{app}.{stage}-{time}`, with a budget of `Vercel:KeyBudgetUsd` (default 1.00, Vercel's minimum). Revoking a registration's last credential, or suspending it, deletes its key. |

In registration mode the platform only ever deletes keys whose name starts with `aipp-tangkraft-sample-vercel-`;
keys you made yourself are never touched. Stopping the AppHost deletes nothing: a registration's key lives as long
as its credentials. To clean up after a test run, revoke the credentials (or delete those prefixed keys in the
Vercel dashboard). Emulated, `Vercel:EmulatorKeyActivationMs` (1000) and `Vercel:EmulatorKeyRevocationMs` (70000)
reproduce the measured activation and deletion lag.
`Vercel:Attribution=true` sends the registration id (never a person) as `ai-reporting-user`; the gateway bills each
reporting write.

## What a consumer sees

An `aip_` key and nothing else. A gateway key, generation id or gateway response header is not in a credential, in
discovery, in an error body, in a log line or in a response header. The caller's own steering (model headers,
fallback lists, provider options) is removed before the request reaches the gateway.
