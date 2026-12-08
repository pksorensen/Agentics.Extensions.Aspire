# Agentics.Extensions.Aspire.Git

A git host as an Aspire resource, in the same idiom as Aspire's Azure integrations: the **real
provider** is what the AppHost deploys against, and under `aspire start` a **local emulator** answers
in its place. The same AppHost runs on a laptop with no GitHub token and deploys against the real thing.

```csharp
var git = builder.AddGitHost("git")
    .GitHub("tangkraft")                  // deploy: repos under github.com/tangkraft
    .RunAsEmulator(o =>                   // aspire start: a local pks-agent-git server instead
    {
        o.DockerfileContext = "../../pks-agent-git";   // or o.Image = "…"; see "Image" below
        o.HostPort = 7691;
    });

builder.AddProject<Projects.Api>("api")
    .WithReference(git);
```

| Mode | `GitHub(...)` / `AzureDevOps(...)` | `RunAsEmulator()` |
| --- | --- | --- |
| `aspire start` | kept, not used | a `git-emulator` container (pks-agent-git) runs; `git` mirrors its state |
| `aspire start` without `RunAsEmulator` | used: the real host, locally | — |
| `aspire publish` / `aspire deploy` | used | does nothing |


> **AGXGIT001.** The emulator is pks-agent-git, a public image built from closed source. `RunAsEmulator()`
> (and `AddAIGateway(...).WithGit(o => ...)`) fail the build until you accept that with
> `<NoWarn>$(NoWarn);AGXGIT001</NoWarn>` or `#pragma warning disable AGXGIT001`. See
> [docs/diagnostics/AGXGIT001.md](../../docs/diagnostics/AGXGIT001.md).

## Providers

- **`GitHub(owner, o => …)`** — repos under an organisation (`POST /orgs/{owner}/repos`), or a user
  with `o.UserAccount = true`. Credentials are Aspire parameters: `o.Token`, or a GitHub App with
  `o.AppId`, `o.InstallationId` and `o.PrivateKey` (PEM). With neither, a secret parameter
  `{name}-github-token` is added, which you set in user secrets or answer at the deploy prompt.
  `o.ApiUrl`/`o.WebUrl` point it at GitHub Enterprise Server.
- **`AzureDevOps(organization, project, o => …)`** — repos in one project. `o.Token` (a PAT with
  Code read/write/manage), default parameter `{name}-ado-token`.
- **`RunAsEmulator(o => …)`** — [pks-agent-git](https://github.com/pksorensen/pks-agent-git): git
  smart HTTP plus the `/_mgmt` API (repos, tokens, deploy keys, webhooks). A generated admin token
  (`{name}-admin`), a volume for the repos (`{name}-data`, `o.Volume = ""` for none), and
  `o.Owner` for the owner segment (default: the GitHub owner, the Azure DevOps project, or the name).

### Image

`RunAsEmulator` pulls `registry.agentics.dk/agentics/pks-agent-git:1.1.0` by default (public, no login;
linux/amd64), or `o.Image`/`o.Tag`, or builds from a pks-agent-git checkout (`o.DockerfileContext`).
The image is built from closed source, hence AGXGIT001.

## What an app gets — `WithReference(git, envPrefix = "GIT")`

| Variable | Emulator | GitHub | Azure DevOps |
| --- | --- | --- | --- |
| `GIT_PROVIDER` | `emulator` | `github` | `azure-devops` |
| `GIT_URL` | `http://…/{owner}` | `https://github.com/{owner}` | `https://dev.azure.com/{org}/{project}/_git` |
| `GIT_API` | `http://…/_mgmt` | `https://api.github.com` | `https://dev.azure.com/{org}` |
| `GIT_OWNER` | owner segment | owner | project |
| `GIT_TOKEN` | the admin token | the token parameter | the PAT parameter |
| `GIT_GITHUB_APP_ID`, `…_INSTALLATION_ID`, `…_PRIVATE_KEY` | — | with a GitHub App | — |

A repo is `{GIT_URL}/{repo}.git` (Azure DevOps: `{GIT_URL}/{repo}`). Credentials are always passed as
parameters, never as values in the manifest.

## With the AI platform

`Agentics.Extensions.Aspire.AI` binds its platform to a git host with `ai.WithGit(git)`: one repo per
project, created through the provider. See that package's README for what changes between the emulator
(the platform proxies git at `/x/agentics/git`) and a real provider (the platform hands out the real remote).
