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

`OpenAI:Plan` adds a second, opt-in subscription lane alongside this demo's existing API-key lane.
An empty value (the default) keeps the demo unchanged: no plans in discovery and no client-file command.
Use `business` or `enterprise`; other values fail at startup. Both use plan id `chatgpt` and a fictional
USD 30 monthly price per seat (enterprise pricing here is illustrative). Mikkel Lund and Anders Berg
(`mikkel.lund@tangkraft.test`, `anders.berg@tangkraft.test`) are the two seats. The plan maps
`https://git.example.test/tangkraft/demo-a` to project `demo-a`.

When enabled, the platform stores the plan ledger in SQLite and requires client telemetry with content rejected,
as in [the seat-plans sample](../../seat-plans/README.md). The key mode, models and attribution remain as configured.
In live mode, seats are listed by email only with generated demo principal ids; replace those ids with the vendor's
actual principal ids before using allocation for billing. Live mode creates managed templates but no emulated
login files; use the client's normal subscription login. Existing live API-key secrets are still required.

1. From this demo directory, start the emulated stack:

   ```sh
   OpenAI__Emulated=true OpenAI__Plan=business aspire start --apphost apphost.csproj --non-interactive
   aspire wait ai-emulator --apphost apphost.csproj --non-interactive
   ```

   Use `OpenAI__Plan=enterprise` for the enterprise variant, or omit `Emulated=true` for live mode.
   Run these vendor demos one at a time: platform HTTP 7774, vendor 7772, dashboard 7775, OTLP 7776,
   resource service 7779, and platform HTTPS 7773 (`Ports:PlanHttps`) for Codex.
   `--isolated` randomizes ports and isolates secrets for concurrent runs; use the printed dashboard endpoints then.
   The dashboard shows `ai`, `ai-emulator`, `openai`, its emulator/build resources, and secret parameter
   `ai-chatgpt-telemetry`. Client files generate automatically when the platform is ready under
   `.local/plans/chatgpt/`. On `ai`, **Generate client files** regenerates templates and rotates emulated seat tokens.
   Plans are also visible in platform discovery; the emulator itself has sign-in pages but no Home/admin UI.

2. Supply a private telemetry ingest token before startup for repeatable setup:

   ```sh
   dotnet user-secrets set 'Parameters:ai-chatgpt-telemetry' '<YOUR_PRIVATE_INGEST_TOKEN>'
   ```

   Restart after changing it. With `--isolated`, pass the parameter to the AppHost in that isolated run instead.
   Defaults are ephemeral, and generated templates retain the literal `${AIP_TELEMETRY_TOKEN}` placeholder.
   Provision its value only in private copies; the [seat-plans guide](../../seat-plans/README.md) explains managed
   settings and device enforcement. Regenerate after restarts (including the fresh local CA for Codex).

3. Run the real Codex CLI against Mikkel's emulated seat:

   ```sh
   export AIP_TELEMETRY_TOKEN='<YOUR_PRIVATE_INGEST_TOKEN>'
   export CODEX_HOME="$PWD/.local/plans/chatgpt/emulated/mikkel.lund@tangkraft.test"
   export CODEX_CA_CERTIFICATE="$PWD/.local/plans/chatgpt/emulated/ca.pem"
   python3 - <<'PY'
   import os, pathlib
   p = pathlib.Path(os.environ['CODEX_HOME']) / 'config.toml'
   p.write_text(p.read_text().replace('${AIP_TELEMETRY_TOKEN}', os.environ['AIP_TELEMETRY_TOKEN']))
   PY
   codex exec --skip-git-repo-check -m gpt-5.1-codex 'say hi'
   ```

   `auth.json` is the fictional ChatGPT login; `config.toml` selects the subscription backend and telemetry.
   The emulated backend automatically supplies the policy bundle (medium reasoning, read-only/workspace-write).
   Live policy enrollment needs managed `requirements.toml`; see the seat-plans guide. The local CA changes on restart.

4. Get an admin bearer, using the local sign-in flow as Anders (the following helper uses the emulator's demo approval hook):

   ```sh
   export PLATFORM_URL='http://localhost:7774'
   export ADMIN_TOKEN="$(python3 - <<'PYCODE'
   import base64, hashlib, json, os, secrets, urllib.parse, urllib.request
   origin = os.environ['PLATFORM_URL'].rstrip('/')
   def post(path, data, is_json=False):
       body = json.dumps(data) if is_json else urllib.parse.urlencode(data)
       content_type = 'application/json' if is_json else 'application/x-www-form-urlencoded'
       request = urllib.request.Request(origin + path, body.encode(), {'Content-Type': content_type})
       with urllib.request.urlopen(request) as response:
           raw = response.read()
           return json.loads(raw) if raw else None
   verifier = secrets.token_urlsafe(32)
   challenge = base64.urlsafe_b64encode(hashlib.sha256(verifier.encode()).digest()).decode().rstrip('=')
   code = post('/idp/device/code', dict(client_id='aip-cli', scope='ai.admin', resource=origin,
               code_challenge=challenge, code_challenge_method='S256'))
   post('/x/agentics/demo/device/approve', dict(userCode=code['user_code'], username='anders.berg@tangkraft.test'), True)
   token = post('/idp/token', dict(grant_type='urn:ietf:params:oauth:grant-type:device_code',
                client_id='aip-cli', device_code=code['device_code'], resource=origin, code_verifier=verifier))
   print(token['access_token'])
   PYCODE
   )"
   ```

   Read the roster, allocation and compliance:

   ```sh
   curl -H "Authorization: Bearer $ADMIN_TOKEN" "$PLATFORM_URL/api/v1/plans/"
   curl -H "Authorization: Bearer $ADMIN_TOKEN" "$PLATFORM_URL/api/v1/plans/chatgpt/allocation"
   curl -H "Authorization: Bearer $ADMIN_TOKEN" "$PLATFORM_URL/api/v1/plans/chatgpt/compliance"
   curl -H "Authorization: Bearer $ADMIN_TOKEN" "$PLATFORM_URL/api/v1/plans/chatgpt/calls"
   ```

   Allocation splits each seat's fixed price by weighted tokens per project and retains idle seats as `unattributed`.
   Compliance reports missing telemetry after a 60-second grace period. Run the client in a Git checkout whose remote
   is the fictional URL above to attribute repository telemetry; no access to that remote is needed. For a direct
   relay probe, use `x-aip-project: demo-a`, or assign its session through `PUT /api/v1/plans/sessions/{sessionId}`
   with JSON `{"project":"demo-a"}`. Session assignment updates earlier and future unattributed calls.

5. Stop this stack:

   ```sh
   aspire stop --apphost apphost.csproj --non-interactive
   ```

   Start again with `OpenAI__Plan=` to review the original demo. Previously generated `.local/plans/` files may
   remain on disk; they do not enable a lane. Discovery and the dashboard command reflect the current toggle.
