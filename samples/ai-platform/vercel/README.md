# ai-platform/1 in front of Vercel AI Gateway

The platform emulator with Vercel AI Gateway as its only model source: two chat models and an embeddings model,
checked against the gateway's catalogue at start, and AI Gateway keys as the platform's upstream keys.

```bash
dotnet user-secrets set Parameters:vercel-key '<AI Gateway key>'
dotnet user-secrets set Parameters:vercel-key-2 '<another AI Gateway key>'    # pool only, -2, -3, …
aspire start                                   # platform on http://localhost:7774
```

## Without Vercel: `Vercel:Emulated=true`

```bash
Vercel__Emulated=true Vercel__EmulatorPaidPlan=true aspire start                          # no secrets, no account, no credit
Vercel__Emulated=true Vercel__EmulatorPaidPlan=true Vercel__UpstreamKeys=pool aspire start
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

The free-tier failures (D9.7-1, D9.7-3, D9.8-4, D9.8-5) are the gateway's 5-a-minute limit answering before the row
can test what it is about; they are not platform defects, and they pass without the limit.

## The key toggle

`Vercel:UpstreamKeys` in `appsettings.json` (or `--Vercel:UpstreamKeys=pool`); any other value stops the AppHost:

| Mode | What the platform does at the gateway |
| --- | --- |
| `shared` | Uses the one AI Gateway key for every request. |
| `pool` | Uses `vercel-key` and `vercel-key-2` … `vercel-key-{PoolSize}` in one rotation, and moves off a key the gateway refuses. |

There is no registration mode: minting AI Gateway keys takes a Vercel account access token, not an AI Gateway key.
`Vercel:Attribution=true` sends the registration id (never a person) as `ai-reporting-user`; the gateway bills each
reporting write.

## What a consumer sees

An `aip_` key and nothing else. A gateway key, generation id or gateway response header is not in a credential, in
discovery, in an error body, in a log line or in a response header. The caller's own steering (model headers,
fallback lists, provider options) is removed before the request reaches the gateway.
