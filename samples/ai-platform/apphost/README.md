# ai-platform sample: Tangkraft AI

A complete, fictional AI platform on your machine. Tangkraft, Mikkel Lund and Anders Berg do not
exist, and every key in `Program.cs` is a local constant, not a secret.

| Resource | What it is | URL |
| --- | --- | --- |
| `foundry` | the Foundry emulator, from source, with four deployments in one Swedish account | http://localhost:7381 |
| `ai` → `ai-emulator` | the ai-platform/1 emulator, "Tangkraft AI", in front of Foundry | http://localhost:7300 |
| `home` | the Home portal: my access, my projects, my usage | http://localhost:7373 |
| `home-ai` | Home's registration in project `home`; Home waits for it | — |

The dashboard is on http://localhost:17300.

## Run the demo yourself

You need the .NET 10 SDK, the Aspire 17 CLI, Node 22 and the `pks` CLI.

```bash
cd samples/ai-platform/apphost
aspire start
```

1. Open the dashboard. `ai`, `ai-emulator` and `foundry` turn `Running`. `home-ai` shows
   **Login required** with the exact command, and `home` waits.
2. Sign in, in any terminal:

   ```bash
   pks ai login http://localhost:7300
   ```

   Open the link, pick **Mikkel Lund**, approve. Within a few seconds `home-ai` moves on.
3. It now asks for the project:

   ```bash
   pks ai project create "Home" --id home
   ```

4. `home-ai` turns `Running` with `home/home (dev): chat → chat-eu`, and `home` starts with
   `AI_URI`, `AI_KEY`, `AI_MODELNAME=chat` and the `OPENAI_*` variables. Open
   http://localhost:7373.

Nothing needs a restart: the registration polls every 3 seconds and watches the sign-in file.
The `retry-login` command on `home-ai` does it at once.

Try it from a shell with the same key:

```bash
curl -s http://localhost:7300/openai/v1/chat/completions \
  -H "authorization: Bearer $AI_KEY" -H 'content-type: application/json' \
  -d '{"model":"chat","messages":[{"role":"user","content":"Hej"}]}'
```

## Things to know

- **State survives restarts.** Logins, projects and keys live in `.local/ai-platform/ai`; the
  sign-in and developer keys live in `~/.pks-cli/ai` (or `$PKS_AI_HOME`). After a restart the
  cached key is reused. Delete `.local/` for a clean demo.
- **Ports** are in `appsettings.json` (`Ports:Platform`, `Ports:Foundry`, `Ports:Portal`). The
  platform's address is its identity, so changing the port means signing in again.
- **Scenarios.** Foundry plays scripted replies from `../scenarios`. A message no scenario
  matches gets an echo.
- `HomePortal:Mode=codex` serves the portal from `.local/home-built` instead of the source tree,
  for the "Codex builds the portal" variant.
