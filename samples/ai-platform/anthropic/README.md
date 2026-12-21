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

`Anthropic:Plan` adds a second, opt-in subscription lane alongside this demo's existing API-key lane.
An empty value (the default) keeps the demo unchanged: no plans in discovery and no client-file command.
Use `team` or `enterprise`; other values fail at startup. Both use plan id `claude-team` and a fictional
USD 150 monthly price per seat (enterprise pricing here is illustrative). Mikkel Lund and Anders Berg
(`mikkel.lund@tangkraft.test`, `anders.berg@tangkraft.test`) are the two seats. The plan maps
`https://git.example.test/tangkraft/demo-a` to project `demo-a`.

When enabled, the platform stores the plan ledger in SQLite and requires client telemetry with content rejected,
as in [the seat-plans sample](../../seat-plans/README.md). The key mode, models and attribution remain as configured.
In live mode, seats are listed by email only with generated demo principal ids; replace those ids with the vendor's
actual principal ids before using allocation for billing. Live mode creates managed templates but no emulated
login files; use the client's normal subscription login. Existing live API-key secrets are still required.

1. From this demo directory, start the emulated stack:

   ```sh
   Anthropic__Emulated=true Anthropic__Plan=team aspire start --apphost apphost.csproj --non-interactive
   aspire wait ai-emulator --apphost apphost.csproj --non-interactive
   ```

   Use `Anthropic__Plan=enterprise` for the enterprise variant, or omit `Emulated=true` for live mode.
   Run these vendor demos one at a time: platform HTTP 7774, vendor 7772, dashboard 7775, OTLP 7776,
   resource service 7779.
   `--isolated` randomizes ports and isolates secrets for concurrent runs; use the printed dashboard endpoints then.
   The dashboard shows `ai`, `ai-emulator`, `anthropic`, its emulator/build resources, and secret parameter
   `ai-claude-team-telemetry`. Client files generate automatically when the platform is ready under
   `.local/plans/claude-team/`. On `ai`, **Generate client files** regenerates templates and rotates emulated seat tokens.
   Plans are also visible in platform discovery; the emulator itself has sign-in pages but no Home/admin UI.

2. Supply a private telemetry ingest token before startup for repeatable setup:

   ```sh
   dotnet user-secrets set 'Parameters:ai-claude-team-telemetry' '<YOUR_PRIVATE_INGEST_TOKEN>'
   ```

   Restart after changing it. With `--isolated`, pass the parameter to the AppHost in that isolated run instead.
   Defaults are ephemeral, and generated templates retain the literal `${AIP_TELEMETRY_TOKEN}` placeholder.
   Provision its value only in private copies; the [seat-plans guide](../../seat-plans/README.md) explains managed
   settings and device enforcement. Regenerate after restarts (including the fresh local CA for Codex).

3. Run the real Claude Code CLI against Mikkel's emulated seat:

   ```sh
   export AIP_TELEMETRY_TOKEN='<YOUR_PRIVATE_INGEST_TOKEN>'
   export CLAUDE_CONFIG_DIR="$PWD/.local/plans/claude-team/emulated/mikkel.lund@tangkraft.test"
   export CLAUDE_CODE_OAUTH_TOKEN="$(cat "$CLAUDE_CONFIG_DIR/token")"
   eval "$(python3 - <<'PY'
   import json, os, shlex
   with open('.local/plans/claude-team/server-managed-settings.json') as f:
       for key, value in json.load(f)['env'].items():
           value = value.replace('${AIP_TELEMETRY_TOKEN}', os.environ['AIP_TELEMETRY_TOKEN'])
           print('export ' + key + '=' + shlex.quote(value))
   PY
   )"
   claude -p 'say hi'
   ```

   `.claude.json` is the fictional OAuth account; `token` is its seat bearer. `ANTHROPIC_BASE_URL` from the
   generated settings selects `/plans/claude-team`; the ordinary platform key lane remains available.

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
   curl -H "Authorization: Bearer $ADMIN_TOKEN" "$PLATFORM_URL/api/v1/plans/claude-team/allocation"
   curl -H "Authorization: Bearer $ADMIN_TOKEN" "$PLATFORM_URL/api/v1/plans/claude-team/compliance"
   curl -H "Authorization: Bearer $ADMIN_TOKEN" "$PLATFORM_URL/api/v1/plans/claude-team/calls"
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

   Start again with `Anthropic__Plan=` to review the original demo. Previously generated `.local/plans/` files may
   remain on disk; they do not enable a lane. Discovery and the dashboard command reflect the current toggle.
