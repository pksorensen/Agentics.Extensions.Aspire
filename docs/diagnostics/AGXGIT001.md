# AGXGIT001: the git emulator runs a closed-source image

`AddGitHost(...).RunAsEmulator()` and the shorthand `AddAIGateway(...).WithGit(o => ...)` start a local
git server for `aspire start`. That server is **pks-agent-git**, a git Smart-HTTP server written in Go on
go-git (no native `git` binary, no hooks, no submodule fetching). Its image is public
(`registry.agentics.dk/agentics/pks-agent-git`, pullable without login), but its **source code is not**.

Because of that, these APIs are marked experimental with the diagnostic id `AGXGIT001`, and your build
fails until you say, in your own project, that you accept it.

## What you accept

- The image is provided **as is**, without warranty of any kind, for local development and tests. Do not
  use it to store code or data you cannot afford to lose, and do not expose it to the internet.
- You cannot inspect or build its source yourself. If you need the source (a security review, a fix,
  an audit), open an issue in this repository and ask for access.
- Under `aspire publish`/`deploy` the emulator does nothing: a deployed app talks to the real provider
  you configured (`.GitHub(...)` or `.AzureDevOps(...)`), never to this image.

## How to accept it

For the whole AppHost project, in its `.csproj`:

```xml
<PropertyGroup>
  <NoWarn>$(NoWarn);AGXGIT001</NoWarn>
</PropertyGroup>
```

Or only around the call:

```csharp
#pragma warning disable AGXGIT001 // closed-source git emulator image, accepted
var git = builder.AddGitHost("git").GitHub("tangkraft").RunAsEmulator();
#pragma warning restore AGXGIT001
```

Building the emulator from a pks-agent-git checkout you have access to
(`RunAsEmulator(o => o.DockerfileContext = "...")`) carries the same diagnostic: it is the same software.
