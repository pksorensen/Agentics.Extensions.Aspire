# Seat plans

This AppHost runs an AI platform with a Claude Team subscription (USD 150 per seat/month) and a ChatGPT Business subscription (USD 30). Both vendors are local emulators by default. The platform relays vendor seat credentials, records usage, receives client telemetry, serves Codex policy, and allocates the fixed seat price by usage share.

For seat plans alongside the existing API-key demos, see the optional sections in
[Anthropic](../ai-platform/anthropic/README.md#seat-plans-optional) and
[OpenAI](../ai-platform/openai/README.md#seat-plans-optional). Those toggles default to off.

Requires .NET 10, Aspire CLI 17 (matching the hosting packages), and optionally the real `claude` and `codex` CLIs. The default stack runs all three emulators from source; Docker and vendor credentials are unnecessary.

1. From this directory, start the AppHost:

   ```sh
   aspire start --isolated --non-interactive
   aspire wait ai-emulator --non-interactive
   ```

   Open the dashboard URL printed by Aspire. The platform's `http` endpoint is for Claude and the control plane; its `https` endpoint uses a fresh runtime CA for Codex. Ports are assigned at startup. Client files appear under `.local/clients/claude/` and `.local/clients/codex/`. Use the **Generate client files** resource command on `ai` to regenerate them. This also rotates the emulated seat tokens.

2. Retrieve the secret parameters `ai-claude-telemetry` and `ai-codex-telemetry` from your AppHost secret store. You can supply your own values before startup:

   ```sh
   dotnet user-secrets set 'Parameters:ai-claude-telemetry' '<YOUR_PRIVATE_CLAUDE_INGEST_TOKEN>'
   dotnet user-secrets set 'Parameters:ai-codex-telemetry' '<YOUR_PRIVATE_CODEX_INGEST_TOKEN>'
   ```

   Restart after changing parameters. Generated managed files contain the literal `${AIP_TELEMETRY_TOKEN}` placeholder, never its value. Replace it only in private deployment copies. The automatically generated defaults are ephemeral; supplying your own secret parameters makes demo setup repeatable.

3. Run Claude against the generated emulated login. Export the generated server-managed environment, replacing the telemetry placeholder with your private value:

   ```sh
   export AIP_TELEMETRY_TOKEN='<YOUR_PRIVATE_CLAUDE_INGEST_TOKEN>'
   export CLAUDE_CONFIG_DIR="$PWD/.local/clients/claude/emulated/anders.berg@seat.test"
   export CLAUDE_CODE_OAUTH_TOKEN="$(cat "$CLAUDE_CONFIG_DIR/token")"
   eval "$(python3 - <<'PY'
   import json, os, shlex
   with open('.local/clients/claude/server-managed-settings.json') as f:
       for key, value in json.load(f)['env'].items():
           value = value.replace('${AIP_TELEMETRY_TOKEN}', os.environ['AIP_TELEMETRY_TOKEN'])
           print('export ' + key + '=' + shlex.quote(value))
   PY
   )"
   claude -p 'say hi'
   ```

   `.claude.json` holds the fictional OAuth account and `token` holds its emulator bearer. In a managed deployment, upload `server-managed-settings.json` in claude.ai admin › Managed settings, and deploy `managed-settings.json` by MDM to `/Library/Application Support/ClaudeCode/` (macOS), `/etc/claude-code/` (Linux), or `C:\Program Files\ClaudeCode\` (Windows).

4. Run Codex using the generated home and local CA:

   ```sh
   export AIP_TELEMETRY_TOKEN='<YOUR_PRIVATE_CODEX_INGEST_TOKEN>'
   export CODEX_HOME="$PWD/.local/clients/codex/emulated/mikkel.lund@seat.test"
   export CODEX_CA_CERTIFICATE="$PWD/.local/clients/codex/emulated/ca.pem"
   python3 - <<'PY'
   import os, pathlib
   p = pathlib.Path(os.environ['CODEX_HOME']) / 'config.toml'
   p.write_text(p.read_text().replace('${AIP_TELEMETRY_TOKEN}', os.environ['AIP_TELEMETRY_TOKEN']))
   PY
   codex exec --skip-git-repo-check -m gpt-5.1-codex 'say hi'
   ```

   `auth.json` holds the fictional ChatGPT login. `config.toml` sets the single platform `/openai/v1` inference provider and a secure auxiliary relay to the vendor emulator, disables websockets for the emulator, and lets ChatGPT discover a copy of the platform policy bundle through the platform HTTPS auxiliary relay to the vendor emulator. The bundle defaults reasoning effort to `medium` and allows `read-only` and `workspace-write` sandboxes. Required telemetry is also delivered as a managed requirement; its placeholder needs provisioning in a private deployment. The real-client test checks inference and policy loading; it does not claim that a literal placeholder authenticates telemetry.

   For device enforcement, provision the private `requirements.toml` to `/etc/codex/requirements.toml` (or the OS equivalent supported by your Codex build). The installed Codex reads `config_server` from managed requirements and ignores it in user config. Tests use automatic ChatGPT bundle discovery through the generated `chatgpt_base_url` instead of altering the host's `/etc/codex`. This emulator copy applies only to emulated vendors; live discovery uses the vendor's own bundle and need managed requirements to enroll in the platform policy server. User configuration demonstrates behavior; MDM requirements provide enforcement. Trust only the intended policy origin, which receives seat credentials. The runtime CA changes on restart; regenerate homes and never deploy it as a production trust root.

5. Copy the platform HTTP endpoint from the dashboard. Obtain an `ai.admin` access bearer through the platform's device sign-in flow, approving as `anders.berg@seat.test`, the seeded admin. This headless helper uses the local emulator's demo approval hook:

   ```sh
   export PLATFORM_URL='<PLATFORM_HTTP_ENDPOINT_FROM_DASHBOARD>'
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
   post('/x/agentics/demo/device/approve', dict(userCode=code['user_code'], username='anders.berg@seat.test'), True)
   token = post('/idp/token', dict(grant_type='urn:ietf:params:oauth:grant-type:device_code',
                client_id='aip-cli', device_code=code['device_code'], resource=origin, code_verifier=verifier))
   print(token['access_token'])
   PYCODE
   )"
   ```

   Inspect allocation and compliance:

   ```sh
   curl -H "Authorization: Bearer $ADMIN_TOKEN" "$PLATFORM_URL/api/v1/plans"
   # Copy a returned derived id, URL encoded, into PLAN_ID:
   curl -H "Authorization: Bearer $ADMIN_TOKEN" "$PLATFORM_URL/api/v1/plans/$PLAN_ID/allocation"
   curl -H "Authorization: Bearer $ADMIN_TOKEN" "$PLATFORM_URL/api/v1/plans/$PLAN_ID/compliance"
   ```

   Unassigned calls initially appear as `unattributed`. Lane calls missing telemetry appear in compliance after the 60-second grace period. Use the same authorization header to read `/api/v1/plans/{id}/calls`, which includes session ids and telemetry.

6. To attribute a real client's calls by repository, run it in a local Git checkout whose remote is `https://git.example.test/tangkraft/demo-a`; the gateway maps this fictional URL to `demo-a`. No network access to that remote is needed. Claude exports repository telemetry with `OTEL_METRICS_INCLUDE_REPOSITORY=true`. Alternatively, assign a session explicitly:

   ```sh
   curl -X PUT -H "Authorization: Bearer $ADMIN_TOKEN" -H 'Content-Type: application/json' \
     -d '{"project":"demo-b"}' "$PLATFORM_URL/api/v1/plans/sessions/<SESSION_ID>"
   ```

   The session assignment updates earlier unattributed and future calls. An explicit per-call `x-aip-project` takes precedence. Allocation splits each known seat's fixed monthly price by weighted token usage, keeping idle seats and unresolved usage visible.

To use real vendors, set `LiveVendors=true` through AppHost configuration (`LiveVendors=true aspire start --isolated --non-interactive`). This leaves the platform local but sends plan-lane traffic to `https://api.anthropic.com` and `https://chatgpt.com`. Generated managed templates remain local; emulated logins are not created. Supply real vendor logins through each client's normal login flow and configure trusted identity verification before using allocation for billing.

Run the tests from the repository root:

```sh
dotnet test tests/Aspire.Hosting.AI.Tests
RUN_ASPIRE_E2E=1 dotnet test tests/Aspire.Hosting.AI.Tests --filter Category=E2E
RUN_CLAUDE_REAL_CLIENT=1 RUN_CODEX_REAL_CLIENT=1 dotnet test tests/Aspire.Hosting.AI.Tests --filter Category=RealClient
```

The fixture disables MSBuild node reuse for its source builds so build workers release their output streams promptly. No extra shell configuration is needed; startup failures include resource states and recent logs.

The sample tests use a temporary AppHost directory and source emulators. They isolate CLI credentials and block non-loopback traffic. All generated files and credentials remain in ignored `.local` folders.

The gateway uses one `SeatPlan(...)` per vendor, gateway-level `WithStorage`, `WithTelemetry` and
`WithProject` settings. No people or plan ids are configured on the gateway. Emulator seeds belong
to `RunAsEmulator(e => e.WithSeat(...))`. Claude key and login users share `<platform>/anthropic`;
Codex key and login users share `<platform>/openai/v1`. OTLP is `<platform>/otlp/v1/...`.
See [the v2 specification](../../docs/specs/seat-plans.md) for identity confidence and migration.
