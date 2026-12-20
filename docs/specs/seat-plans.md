# Seat plans: vendor subscriptions on an AI platform

Status: design, 2026-12-20. Kit-side design plus the candidate shape for an ai-platform/1 companion
profile. Nothing here changes existing ai-platform/1 behaviour.

## The problem

The platform's model is that it holds the upstream credential and the caller holds a platform key. Seat-based
vendor subscriptions break that model on purpose: the vendor's own client (a coding agent) signs in to the vendor,
and its credential and billing must reach the vendor unchanged. The platform cannot swap the token. It can still:

1. relay the traffic and meter it,
2. receive the client's telemetry,
3. deliver client policy, and
4. allocate the fixed seat cost to projects by **usage share**.

A seat costs a fixed amount per period, whatever the token value of the calls looks like in logs. A person with
one 150-unit seat who works on three projects allocates those 150 units across the projects in proportion to
their usage in the period.

## Concepts

| Term | Meaning |
| --- | --- |
| **Plan** | A vendor subscription with seats, bought outside the platform. Has a vendor profile, a period, and a price per seat per period (configuration, never on the wire to clients). |
| **Seat** | One person's place on a plan. Identified by the vendor account id the profile extracts from the traffic. |
| **Plan lane** | A relay surface on its own paths. Forwards every request below its base URL unchanged except platform-owned inbound headers, which are stripped. Never part of §9 inference. |
| **Vendor profile** | A document that maps one vendor's seat traffic and telemetry onto the neutral model: upstream origin, identity extraction, quota headers, telemetry normaliser, policy delivery format, usage weights. Vendor names live only in profiles. |
| **Usage share** | For a seat and a period: the seat's weighted usage attributed to a project ÷ the seat's total weighted usage. |
| **Allocation** | price per seat × usage share, per project. Computed by the platform from the ledger; cost is configuration, not protocol. |

## Identity and confidence

Every plan-lane and telemetry record carries a principal and a confidence:

- `verified`: taken from a credential the platform can verify (a signed vendor JWT checked against the vendor's
  published keys, or an emulator-issued token).
- `client-asserted`: taken from request metadata or telemetry attributes the client wrote.
- `invalid`: a credential that should have verified did not. The lane still relays it (the vendor decides), and
  the record says so.

Authorization decisions never rest on `client-asserted` identity alone. Allocation may.

## Usage measure

Measured 2026-12-20: Claude's unified 5h utilization has 0.01 resolution and is mostly unchanged between calls, and
Codex reports integer percent. A per-call quota delta therefore cannot split interleaved sessions across projects.

- **Primary key: weighted tokens.** The profile gives weights per model and token class.
- **Calibration:** the vendor's utilization headers, aggregated per seat and period, check that the weights track
  the vendor's own accounting. They are not an allocation key.

## Project attribution per call

Resolved in this order; the first hit wins and is stored with its source:

1. explicit project header set by a per-project client configuration,
2. repository URL in telemetry (`vcs.repository.url.full` or equivalent) mapped to a project,
3. session → project mapping already chosen for this session,
4. unresolved. The platform can ask the user once per session through an MCP tool result that says input is
   required; the client renders it as elicitation, an App UI, or text.

Unresolved usage stays in an `unattributed` bucket and is shown, never dropped.

## Telemetry receive

Optional for a platform. When offered, a platform can require it through client policy ("send OTLP per profile X").
Receivers accept OTLP/HTTP with JSON and protobuf, gzip. Records are normalised into the platform's telemetry model
(session, principal + confidence, project, model, token classes, tool calls, quota snapshot, correlation id).

- The ingest credential identifies a telemetry **source**, not a person. Everything ingested is `client-asserted`.
- Content (prompts, tool arguments) is rejected by default: only allow-listed attributes are stored.
- Compliance is measurable: a seat session seen on the plan lane with no telemetry breaks the requirement.
- Dedup: a lane record and a telemetry record with the same correlation id are one call. The lane record wins
  for tokens; telemetry adds what the lane cannot see (repository, tool calls).

## Client policy

A platform may serve a policy bundle for clients whose vendor supports a self-hosted policy source, and generates
the vendor's managed-settings files for those that do not. Lock-down always needs a one-time file pushed to the
device by MDM or an equivalent; server-delivered settings alone are not enforcement. The policy origin decides where
seat credentials are sent, so it is protected like the identity issuer.

## Kit shape (Aspire)

```csharp
var ai = builder.AddAIGateway("ai").RunAsEmulator(...)
    .WithSqliteStorage();                               // or .WithSqlStorage(db), default file storage

ai.WithAnthropic(anthropic, a => a.Plans(p => p.ClaudeTeam(seatPrice: 150)));
ai.WithOpenAI(openai, o => o.Plans(p => p.ChatGptBusiness(seatPrice: 30)));
```

- `Plans(...)` adds a plan lane, the vendor profile and the generated client files (Claude managed settings,
  Codex `requirements.toml`) with placeholders for secrets.
- Storage is one abstraction for usage, telemetry and allocation: file (default), SQLite, SQL resource.
- Emulated vendors provide seats, OAuth-shaped tokens and quota headers, so the real `claude` and `codex` clients run
  end to end offline.

## pks-agent-gateway

Not the platform. It is an edge data plane: tunnel/connector reach, simulator, cassettes. The plan lane is defined
as an interface the platform emulator implements first; pks-agent-gateway can implement the same lane for
customer-side deployment later (relay, usage and quota capture, telemetry forward).

## Slices

1. Anthropic seat emulation (seats, OAuth bearer, unified quota headers, per-seat metering, real-client test).
2. OpenAI/ChatGPT seat emulation (HTTPS, JWT seats, workspace discovery, codex responses, quota headers, policy bundle
   gated by plan type, real-client test).
3. Plan lane + ledger + allocation in the platform emulator, storage abstraction.
4. OTLP receive + normalisation + compliance.
5. `Plans()` API, generated client files, example 15.

## Running the plan lane in AIPlatform.Emulator (slice 3)

Add these members to the platform's `AIP_EMULATOR_JSON` or `AIP_EMULATOR_CONFIG` document. The example uses
local vendor emulators. Replace the origins with the addresses in your environment.

```json
{
  "planStorage": "file",
  "plans": [
    {
      "id": "team", "profile": "anthropic-seat", "upstream": "http://127.0.0.1:7301",
      "period": "month", "pricePerSeat": 150, "currency": "EUR",
      "seats": [{ "principalId": "00000000-0000-4000-8000-000000000001", "email": "pilot@seat.test" }]
    },
    {
      "id": "business", "profile": "chatgpt-seat", "upstream": "http://127.0.0.1:7302",
      "period": "month", "pricePerSeat": 30, "currency": "EUR"
    }
  ],
  "planProfiles": {
    "chatgpt-seat": { "identity": { "jwksUrl": "http://127.0.0.1:7302/.well-known/jwks.json" } },
    "anthropic-seat": { "identity": { "introspectionUrl": "http://127.0.0.1:7301/_emulator/seats/introspect" } }
  }
}
```

Omitting `upstream` selects the real origin in the profile. Only configure trusted destinations. The relay
forwards vendor credentials, and optional introspection POSTs the bearer to the configured endpoint. The
emulator returns `active`, `sub`, `email`, `workspace` and `planType`. Without verification endpoints, both built-ins use
client-asserted identities. The JWT profile checks RS256, lifetime and the configured issuer and audience.
Verification failures are labelled invalid and the vendor still decides whether to accept the call.

The [embedded profiles](../../src/AIPlatform.Emulator/Profiles) are also examples of complete custom profile
documents. Under `planProfiles`, a new name defines a profile and an existing name overrides fields recursively
(arrays replace). Claim and metadata paths are arrays of literal property names, including any URL-shaped keys.
Weights use the exact model first, then the longest matching family substring, then `*`. Input excludes cache
reads and cache creation. Quota utilization is a fraction and reset times are UTC timestamps.

Discovery lists only `id`, `profile` and `baseUrl` under `extensions.agentics.plans`. Append the vendor path
to that base, for example `/plans/team/v1/messages` or `/plans/business/backend-api/codex/responses`.
Request inspection reads at most 32 MiB of decompressed content. If decoding fails or exceeds that size,
the relay still forwards the original bytes. The following routes require a platform admin bearer.

- `GET /api/v1/plans` lists settings and known seats. The first observation of a principal discovers its seat.
- `GET /api/v1/plans/{id}/calls` separates usage-bearing `calls` from `diagnostics` and `nonUsageCount`.
  Only identified seats with verified or client-asserted confidence contribute to allocation.
- `PUT /api/v1/plans/sessions/{sessionId}` with `{"project":"demo-a"}` assigns future calls and earlier
  unattributed calls for that session. An explicit `x-aip-project` always wins and is stripped on relay.
- `GET /api/v1/plans/{id}/allocation?from=2026-04-01&to=2026-04-16` uses a half-open UTC range, defaulting to
  the full current calendar month. Each month contributes the fraction of its duration covered by the range.
  The example costs half a monthly seat price. Shares use weighted usage over the entire range. All known seats
  count for the range, with idle seats fully unattributed. Amounts retain decimal precision and the largest
  share absorbs rounding residue. The top-level projects sum amounts and weighted tokens across seats.

The default file store appends to `plans.jsonl`. Set `planStorage` to `sqlite` for `plans.db`. Both live in
the platform data directory and replay the same ordered calls and session mappings on startup. They are
independent of `state.json` and the §14 usage log. Neither request bodies nor bearer tokens belong in the ledger.

## Receiving plan telemetry (slice 4)

Add a `telemetry` object to each participating plan. For example, replace the hash placeholder with the
64 hexadecimal digits of SHA-256 over a new high-entropy bearer token's UTF-8 bytes. Supply only that token to
the exporter. Source ids and hashes must each be unique across plans.

```json
{
  "telemetry": {
    "sources": [
      { "id": "managed-devices", "profiles": ["claude-code"], "tokenHash": "<sha256-hex>" }
    ],
    "repositories": { "https://git.example.test/team/demo.git": "demo-a" },
    "required": true,
    "content": "reject",
    "includeInAllocation": true,
    "joinWindowSeconds": 300,
    "graceSeconds": 60
  }
}
```

Discovery advertises the public base URL in `extensions.agentics.telemetry.endpoint`, the union of enabled
profiles, the two HTTP protocols and whether any plan requires telemetry. The plan id `telemetry` is reserved
when this receiver is enabled. Send `Authorization: Bearer <token>` to
`POST /plans/telemetry/v1/{logs|traces|metrics}` with `application/json` or `application/x-protobuf`.
Plain and gzip bodies have a 4 MiB limit on both wire and expanded bytes. Success returns HTTP 200 with
an empty OTLP export response. Bad credentials return 401, malformed payloads 400, large bodies 413 and
unsupported formats 415. Traces and metrics are decoded and acknowledged. Only recognized log events
contribute to the ledger, avoiding a second charge for aggregate metrics.

The [embedded telemetry profiles](../../src/AIPlatform.Emulator/TelemetryProfiles) select services and events
and name the allowed fields. Use `claude-code` for the messages client and `codex` for the responses client.
A source can enable multiple profiles. Its token selects a plan and a source, never an identity. All observations
are `client-asserted`. An email without a subject resolves to a unique known seat email, otherwise the email is
the allocation id. Workspace ids are never treated as people. Unidentified usage remains visible in the report.
The default `content: "reject"` discards prompts, tool arguments, response content and log bodies before writing
to either store. Explicit `"allow"` retains the profile's named content fields and string log body. A source
can override the plan setting. Changing it does not erase previously stored data.

Repository matching uses scheme, host, non-default port and case-sensitive path, without credentials,
query, fragment, trailing slash or final `.git`. A match applies within that plan to the session's earlier
unattributed and future calls. A per-call project header wins, and an existing explicit session assignment
prevents an automatic mapping.

The admin `GET /api/v1/plans/{id}/calls` response includes normalized `telemetry`, session tool counts and
usage-bearing `calls`. Matching request ids within `joinWindowSeconds` (default 300) count once in either
arrival order. The `joined` observation enriches the lane call without replacing its identity or tokens.
When the completion has no request id, only a unique unmatched call in the same plan, session and window
with identical model and token classes and no conflicting identity or workspace qualifies. A different
request id never uses this fallback. Tool events add counters, never tokens.

Unmatched usage appears as `telemetry-only` with `source: "telemetry"` on the derived call. It participates
in allocation by default. Set `includeInAllocation: false` to exclude it and any otherwise undiscovered seats
from billing while keeping the observations for compliance. Allocation lists weighted tokens by source per seat.
The admin `GET /api/v1/plans/{id}/compliance?from=2026-04-01&to=2026-05-01` uses the allocation date rules.
Each finding groups calls by principal, session and reason, with count and first/last timestamps. Unmatched
telemetry gives `bypassed-lane`. Lane usage without a match after `graceSeconds` (default 60) gives
`missing-telemetry`. The latter also appears in `violations` if `required` is true (default false).
