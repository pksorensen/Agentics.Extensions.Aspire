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
