# ai-platform sample: Tangkraft AI

A complete, fictional AI platform on your machine. Tangkraft and its people (Mikkel Lund, Anders
Berg, Sara Holt, Nina Vest) do not exist, and every key in `Program.cs` is a local constant, not a secret.

| Resource | What it is | URL |
| --- | --- | --- |
| `foundry` | the Foundry emulator, from source, with four deployments in one Swedish account | http://localhost:7381 |
| `tangkraft-id` | the Microsoft tenant (Entra) emulator, built from this checkout: Tangkraft's sign-in, with Mikkel Lund, Anders Berg (admin, app role `Platform.Admin`), Sara Holt (app role `Tangkraft.Service`) and Nina Vest | http://localhost:7365 |
| `ai` → `ai-emulator` | the ai-platform/1 emulator, "Tangkraft AI", in front of Foundry | http://localhost:7300 |
| `home` | the Home portal: my access, my projects, my usage | http://localhost:7373 |
| `home-ai` | Home's registration in project `home`; Home waits for it | — |
| `tools` → `tools-server` | *optional, see [Tool catalog](#tool-catalog-optional)*: the toolgate reference implementation behind the platform | http://localhost:7394 |
| `tool-connectors` | *optional*: two fictional MCP servers, field service and manuals | http://localhost:7395 |
| `ai-tool-catalog` | *optional*: applies the declared connectors, groups and grants through the platform | — |

The dashboard is on http://localhost:17300.

## Start your own demo from this folder

This folder is also the starting point for a new demo. Inside this repository the AppHost runs the
emulators from source. Copied anywhere else, the same AppHost takes the released NuGet packages
(`Agentics.Extensions.Aspire.AI`, `.Foundry`, `.MicrosoftTenant`) and pulls the emulators as images
from `ghcr.io/pksorensen` at the same version. Nothing points back into this repository.

```bash
cp -r samples/ai-platform ~/src/my-demo        # apphost/, home-portal/, scenarios/
cd ~/src/my-demo/apphost && aspire start
```

Then change what makes it yours, all in `Program.cs` and `branding/`: the company name, the people
(`AddUser`), the Foundry account and deployments, the sign-in branding, the ports in
`appsettings.json`, and any projects that should already exist (`WithSeedProject`).
`AgenticsKitVersion` in `apphost.csproj` picks the package version, and `AGENTICS_KIT_SOURCE=<a
checkout>` runs a copy from source again.

## What you need

- the .NET 10 SDK, the Aspire 17 CLI and Node 22;
- `pks` with the `ai` command group (below);
- for the Codex variant only: Codex CLI (tested with `codex-cli 0.170.0`).

### Get `pks ai`

`pks ai` is on pks-cli `main` and ships in the release after 7.24 (until then as a preview package).
Before that release, build it from a [pks-cli](https://github.com/pksorensen/pks-cli) checkout of
`main` and use a shell function (about 15 seconds):

```bash
# ~/src/pks-cli: a pks-cli checkout of main
dotnet build ~/src/pks-cli/src/pks-cli.csproj
pks() { dotnet run --project ~/src/pks-cli/src/pks-cli.csproj --no-build --no-launch-profile -- "$@"; }
pks ai --help        # must list login, project, codex; an older pks says "Unknown command 'ai'"
```

`--no-launch-profile` matters: without it `dotnet run` prints a "Using launch settings…" line that
breaks every `--json` read.

### Keep the demo out of your own settings

The demo writes a sign-in, developer keys and (in the Codex variant) a Codex profile. Point both at
the sample folder, in every terminal you use for it:

```bash
cd samples/ai-platform/apphost
export PKS_AI_HOME=$PWD/.local/pks-ai CODEX_HOME=$PWD/.local/codex
```

## Run the demo yourself

```bash
aspire start --apphost apphost.csproj
```

Always name the AppHost: `aspire start` alone picks the nearest *parent* Aspire configuration if
there is one, which may be another AppHost entirely. This folder's `aspire.config.json` names
`apphost.csproj` too.

1. Open the dashboard. `ai`, `ai-emulator` and `foundry` turn `Running`. `home-ai` shows
   **Login required** with the exact command, and `home` waits.
2. Sign in, in a terminal (`pks ai login` needs a person at a terminal; it refuses to run from a
   script):

   ```bash
   pks ai login http://localhost:7300
   ```

   Open the link and press **Continue to Tangkraft sign-in**. The platform sends you on to
   Tangkraft's sign-in page at the tenant emulator; pick **Mikkel Lund**. Within a few seconds
   `home-ai` moves on. The token `pks ai` keeps is the tenant's own, not the platform's.
3. It now asks for the project:

   ```bash
   pks ai project create "Home" --id home
   ```

4. `home-ai` turns `Running` with `home/home (dev): chat → chat-eu`, and `home` starts with
   `AI_URI`, `AI_KEY`, `AI_MODELNAME=chat` and the `OPENAI_*` variables.
5. Open http://localhost:7373, click **Sign in** and pick **Mikkel Lund** on the same Tangkraft
   sign-in page. The portal has four
   pages:
   - **Overview**: your projects and tokens this month;
   - **My access**: who you are, the scopes on your sign-in, your memberships, the model catalogue;
   - **Projects**: each project's apps, their dev grant (role → platform model, where it is served,
     limits) and masked keys;
   - **Usage**: tokens and requests by project, app and person.
   - and on every page, the **assistant** in the bottom-right corner (the portal's own
     registration, role `chat`; try one of its suggested questions, then a follow-up).
6. Start a second project from the portal: **Start a project**, name it *Kundeservice*, keep the
   role `chat`, **Start the project**. The three steps turn done, and the grant shows
   `chat → chat-eu` (SE), active. *Next, from a terminal* then gives the commands to work in it
   with Codex:

   ```bash
   pks ai codex config --project kundeservice       # registers the app codex in the project
   source "$PKS_AI_HOME/env.sh" && codex -p aip-kundeservice
   ```

Nothing needs a restart: the registration polls every 3 seconds and watches the sign-in file.
The `retry-login` command on `home-ai` does it at once.

Try the platform from a shell with your own developer key:

```bash
eval "$(pks ai env --project home --app codex)"
curl -s "$AI_URI/chat/completions" \
  -H "authorization: Bearer $AI_KEY" -H 'content-type: application/json' \
  -d '{"model":"chat","messages":[{"role":"user","content":"Hej"}]}'
```

## Tool catalog (optional)

The platform can put MCP tools behind it: connectors, groups and grants (ai-platform/1 Draft 2).
The implementation is the toolgate reference implementation, which is not published. The sample
therefore takes it only as a **local path dependency**, and only when the kit runs from source:

- `AGENTICS_TOOLGATE_SOURCE=<a pks-agent-toolgate checkout>`, or
- `projects/pks-agent-toolgate` in the workspace this kit is checked out in (found automatically).

Toolgate's own hosting project references this kit by path too (`AGENTICS_AI_KIT_SOURCE`, default
the workspace's `.worktrees/aspire-toolgate`). The build stops with the command to fix it if the two
would point at different kits. Without the source, in a copied folder (NuGet mode), or with
`-p:AgenticsToolgate=false`, the sample builds and runs exactly as described above.

With it, `Program.cs` (under `#if AGENTICS_TOOLGATE`) adds:

- `tool-connectors`: two fictional MCP servers, `field-service` and `manuals`;
- `tools`: toolgate in front of them. `create_service_order` is `Ask`, so a call is held until
  someone approves that exact call;
- a group `service-team` for everyone with the app role `Tangkraft.Service` (Sara Holt), granted
  both connectors;
- project `service-desk` with app `assistant`. Anders owns it; Sara and Mikkel are members.

Within a minute of starting, `ai-tool-catalog` reads **Applied 2 connectors, 1 groups, 2 grants**.
Then tools reach an agent at `http://localhost:7300/mcp` with a person's token, or with a developer
key on `service-desk` (`api-key` header; a developer key counts as its person and its workload).
Sara sees seven tools either way. Mikkel has no role and sees none until he is added to the group
or asks for access (`POST /api/v1/access-requests`). Below, `AI_KEY_SERVICE_DESK` holds a key of
Sara's on `service-desk/assistant/dev`.

```toml
[mcp_servers.tangkraft-tools]
url = "http://localhost:7300/mcp"
env_http_headers = { "api-key" = "AI_KEY_SERVICE_DESK" }
```

The whole conformance list for a tool catalog behind this platform runs without the AppHost:

```bash
node samples/ai-platform/toolgate-conformance/conformance.mjs      # from the kit root; --keep keeps logs
```

## Variant: Codex builds the portal

The same demo, but the portal does not exist yet: Codex writes it, file by file, through the
platform, from the recorded scenario in `../scenarios/build-home-portal.yaml`. The result is
byte-identical to `../home-portal` (30 files), and `home` starts by itself once `package.json`
exists.

```bash
aspire start --apphost apphost.csproj -- --HomePortal:Mode=codex
pks ai login http://localhost:7300                    # click Mikkel Lund
pks ai project create "Home" --id home
pks ai codex config --project home --default          # CODEX_HOME is the sample's own, see above
source "$PKS_AI_HOME/env.sh"
codex exec --skip-git-repo-check --dangerously-bypass-approvals-and-sandbox \
  -C .local/home-built \
  "Build the Home portal: my access, my projects and my token usage, and a button to start a new project." \
  </dev/null
```

About fifteen seconds later http://localhost:7373 answers; continue at step 5.

- `</dev/null` is required: without it `codex exec` waits for stdin.
- `--dangerously-bypass-approvals-and-sandbox` is what was tested. `-s workspace-write` fails in
  containers without bubblewrap.
- `pks ai codex config` without `--default` only adds a profile (`codex -p aip-home`) and leaves
  your Codex default alone. `--default` changes the top-level `model`/`model_provider`; with the
  sample's own `CODEX_HOME` that is harmless, and `pks ai logout` puts the old values back.
- Both portal folders install with `npm ci --prefer-offline` from the lockfile. The first run
  needs the npm registry (and NuGet for the AppHost); after that the caches are enough.

## Stop and clean up

```bash
aspire stop --apphost apphost.csproj
pks ai logout                     # also removes the Codex profile it added
rm -rf .local                     # platform state, PKS_AI_HOME, CODEX_HOME and the Codex-built portal
```

## Things to know

- **Seat plans** are an optional addition in the [Anthropic](../anthropic/README.md#seat-plans-optional) and
  [OpenAI](../openai/README.md#seat-plans-optional) vendor demos; their API-key lanes remain the default.

- **State survives restarts.** Logins, projects and keys live in `.local/ai-platform/ai`; the
  sign-in and developer keys live in `$PKS_AI_HOME` (default `~/.pks-cli/ai`). After a restart
  the cached key is reused. Delete `.local/` for a clean demo.
- **Ports** are in `appsettings.json` (`Ports:Platform`, `Ports:Foundry`, `Ports:Portal`,
  `Ports:Tenant`, and `Ports:Toolgate`, `Ports:ToolConnectors` for the tool catalog). The platform's address is its identity, so changing the port means signing in
  again.
- **Sign-in is the tenant emulator** (`ai.WithSignIn(tenant)` in `Program.cs`). Its first start
  builds a container image from this checkout, which takes a minute. It keeps its signing key in
  memory: after restarting it, run `pks ai logout` and sign in again. Without a tenant
  (`ai.WithUser(...)` instead), the platform serves its own simple picker at `/idp`.
- **Scenarios.** Foundry plays scripted replies from `../scenarios`: the portal build for Codex;
  `ask-home-*.yaml` for the assistant's questions, which arrive tagged `[home]`, with
  `ask-y-home-fallback.yaml` answering anything else it is asked; and `ask-anything.yaml` for any
  untagged question on the chat role. So the assistant never shows the emulator's echo.
  Playback pins a scenario on the *first* user message that matches, so the assistant sends one
  user message (the latest question) and folds the earlier turns into the system message.
