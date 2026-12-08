# Agentics.Extensions.Aspire.AI

An AI platform in your AppHost, and the one verb that connects an app to it.

The platform speaks **ai-platform/1 (Draft 1)**: discovery at `/.well-known/ai-platform`, sign-in
through an OAuth device flow, a control plane at `/api/v1` (projects, apps, stages, keys) and an
OpenAI-compatible data plane at `/openai/v1`. Locally it runs as an emulator in front of the
Foundry emulator from `Agentics.Extensions.Aspire.Foundry`.

> **Slice 1 runs from source.** The container image that `RunAsEmulator()` falls back to
> (`ghcr.io/pksorensen/ai-platform-emulator:<package version>`) is built by the release workflow,
> but no release has published it yet, and the AI and Foundry packages are not on nuget.org yet.
> Until they are, run the emulator from a checkout of this repository with
> `o.SourceProject = "<path>/src/AIPlatform.Emulator/AIPlatform.Emulator.csproj"` (or
> `o.DockerfileContext = "<repo root>"`), as `samples/ai-platform/apphost` does. That sample is the
> tested way in.

```csharp
var foundry = builder.AddFoundryEmulator("foundry")
    .WithAccount("tangkraft-se", a => a.WithKeys("tangkraft-local-account-key").WithDeployment("gpt-5.1"));

var ai = builder.AddAIGateway("ai")
    .RunAsEmulator(o =>
    {
        o.HostPort = 7300; o.Name = "Tangkraft AI"; o.Operator = "Tangkraft IT";
        // From source until the image is published (see above); omit to pull the image.
        o.SourceProject = "../Agentics.Extensions.Aspire/src/AIPlatform.Emulator/AIPlatform.Emulator.csproj";
    })
    .WithFoundry(foundry, "tangkraft-se", m => m
        .Model("chat-eu", "gpt-5.1", "gpt-5.1", ["SE"])
        .Default("chat", "chat-eu"))
    .WithUser("mikkel.lund@tangkraft.test", "Mikkel Lund")
    .WithUser("anders.berg@tangkraft.test", "Anders Berg", admin: true);

builder.AddProject<Projects.Chatbot>("chatbot")
    .WithAIPlatform(ai, "home", r => r.Role("chat"));
```

## What `WithAIPlatform` does

It adds a child resource `{app}-ai` (`AIRegistration`) and makes the app wait for it. The
registration:

1. waits for the platform to be healthy;
2. reads the developer's sign-in from the token cache that `pks ai login` writes
   (`$PKS_AI_HOME`, default `~/.pks-cli/ai/platforms/<key>.json`), refreshing the access token if
   it has under a minute left;
3. puts the app and its stage (`dev`) in the project, with the roles you asked for;
4. reuses the cached developer key while more than a third of its lifetime is left, or mints a
   new one and caches it;
5. lets the app start, with these variables:

| Variable | Value |
| --- | --- |
| `AI_URI`, `AI_ENDPOINT`, `OPENAI_BASE_URL` | `{platform}/openai/v1` (rewritten for containers) |
| `AI_KEY`, `OPENAI_API_KEY` | the developer key, `aip_…` |
| `AI_MODELNAME` | the default role; send it as `model` |
| `AI_MODELS`, `AI_MODELNAME_{ROLE}` | every role |
| `AI_PLATFORMURL`, `AI_PROJECT`, `AI_APP`, `AI_STAGE` | where the key belongs |
| `ANTHROPIC_BASE_URL`, `ANTHROPIC_AUTH_TOKEN`, `ANTHROPIC_API_KEY` | empty, unless you ask for `Families("anthropic")` |

Variables a binding does not claim are written empty, so nothing leaks in from your shell.

### The states you will see

| State | Meaning | What to do |
| --- | --- | --- |
| `Waiting` "Waiting for the AI platform" | the platform is starting | nothing |
| `Login required` "Sign in: pks ai login http://localhost:7300" | nobody has signed in on this machine | run the command |
| `Waiting` "Create the project: pks ai project create \"Home\" --id home" | the project does not exist | run the command |
| `Waiting` "Waiting for approval: …" | the grant needs an approver | approve it |
| `FailedToStart` with reasons | the grant was denied (e.g. a role outside the data boundary) | change the roles |
| `Running` "home/home (dev): chat → chat-eu" | done; the app starts | — |

It retries every 3 seconds and whenever the token-cache file changes, so a login in another
terminal brings the app up on its own. The `retry-login` command repeats it at once and restarts
the app.

A second overload, `WithAIPlatform("https://ai.tangkraft.test", "home")`, binds to a platform
outside this AppHost.

## Emulator modes

- `o.SourceProject = ".../AIPlatform.Emulator.csproj"` runs it from source as a .NET project, on a
  fixed unproxied port (`HostPort`). This is what the sample does.
- Otherwise it runs as a container, `ghcr.io/pksorensen/ai-platform-emulator:<package version>`
  (or `o.DockerfileContext` to build it), with `DataDir` mounted at `/data`.

State (logins, projects, keys) lives in `DataDir`, default `{AppHost}/.local/ai-platform/{name}`,
and survives restarts. Delete it for a clean demo.

The resource graph is: `ai` (logical, `AIGateway`), with a child `ai-emulator` that actually runs;
the gateway shows `Running` once the emulator is running and healthy.

Run mode only: in publish mode `WithAIPlatform` adds nothing.

See `samples/ai-platform/apphost` for a complete AppHost.
