# Agentics.Extensions.Aspire

Reusable [.NET Aspire](https://learn.microsoft.com/dotnet/aspire/) **hosting** extensions
used across the Agentics platform, published to NuGet so any AppHost can consume them.

> **Naming:** `Aspire.*` is a reserved package-ID prefix owned by Microsoft on nuget.org,
> so these publish as `Agentics.Extensions.Aspire.*` while keeping the ergonomic
> `namespace Aspire.Hosting;` in code (the same split CommunityToolkit.Aspire uses).
> Your `using Aspire.Hosting;` is unaffected.

## Packages

| Package | What it adds |
| --- | --- |
| [`Agentics.Extensions.Aspire.Terminal`](src/Aspire.Hosting.Terminal/) | A terminal application served **in the browser** via `ttyd` + xterm.js, managed as an Aspire resource. Builds from local Go source, reuses an existing binary, or downloads a prebuilt CLI from the agentics.dk install store. |
| [`Agentics.Extensions.Aspire.QrCode`](src/Aspire.Hosting.QrCode/) | `WithUrlQRCode` / `WithEndpointQRCode` — a localhost page rendering a QR code for a resource URL (lazy-resolved), handy for opening a tunnelled endpoint on a phone. |
| [`Agentics.Extensions.Aspire.Testing.Videos`](src/Aspire.Hosting.Testing.Videos/) | Cinematic video-recording helpers for `Aspire.Hosting.Testing`: a Playwright walkthrough with TTS voiceover, burned-in subtitles, and ffmpeg muxing. |
| [`Agentics.Extensions.Aspire.Testkit`](src/Aspire.Hosting.Agentics.Testkit/) | One-container Agentics API, Keycloak, and hosted-Git fixture for integrator E2E tests. |
| [`Agentics.Extensions.Aspire.NextJs`](src/Aspire.Hosting.NextJs/) | Shared Next.js development defaults, Turbopack tracing, slow-start notifications, cache limits, and a dashboard cache-reset command. |
| [`Agentics.Extensions.Aspire.MicrosoftTenant`](src/Aspire.Hosting.MicrosoftTenant/) | A local Microsoft tenant resource, seeded app registrations, and OAuth client-credentials endpoint. |
| [`Agentics.Extensions.Aspire.MicrosoftGraph`](src/Aspire.Hosting.MicrosoftGraph/) | Partial, versioned Microsoft Graph emulation for app registrations, service principals, and credentials. |
| [`Agentics.Extensions.Aspire.AzureResourceManager`](src/Aspire.Hosting.AzureResourceManager/) | Extensible ARM routing with composable, API-version-aware provider emulators. |
| [`Agentics.Extensions.Aspire.Registry`](src/Aspire.Hosting.Registry/) | `UseAgenticsRegistry()` — checks before startup whether this machine can pull the AppHost's private images, and puts the sign-in steps in the dashboard when it cannot. |
| [`Agentics.Extensions.Aspire.TeamsBot`](src/Aspire.Hosting.TeamsBot/) | `AddTeamsBot` — an Azure Bot with the Teams channel on the sending app's own managed identity, and the Teams app package (manifest + icons) written to `aspire-output/` on every `aspire deploy`. Under `aspire start`, `.RunAsEmulator()` runs the same bot against a local **Teams emulator** (a web chat client signed in through the tenant emulator, plus the Bot Connector API) instead. |
| [`Agentics.Extensions.Aspire.FordConnect`](src/Aspire.Hosting.FordConnect/) | An emulated FordConnect 2.0 — the account-link door, the B2C token endpoint and the Query API — with Ford's measured rate limit, twenty-minute access tokens, and a browser portal for driving the car. |
| [`Agentics.Extensions.Aspire.Foundry`](src/Aspire.Hosting.Foundry/) | An emulated Azure AI Foundry / Azure OpenAI — `/openai/v1/responses` (streaming SSE), chat completions in v1 and dated form, scripted playback so a coding agent such as Codex gets a deterministic sequence of replies and tool calls, a per-customer usage log, and `Microsoft.CognitiveServices` + `Microsoft.Insights` metrics over ARM. Accepts api-keys, gateway subscription keys and the tenant emulator's Entra tokens. |
| [`Agentics.Extensions.Aspire.Fabric`](src/Aspire.Hosting.Fabric/) | `AddFabric` — a Fabric / Power BI workspace and its semantic models (`.pbip`, `.pbit`, `model.bim`). Under `aspire start`, `.RunAsEmulator()` serves them from a local **Fabric emulator**: Power BI `executeQueries` with a DAX subset that refuses what it cannot evaluate, the Fabric REST API, an MCP server, and a portal with the model diagram, data and a DAX view, signed in through the tenant emulator. `WithReference(model)` hands an app the API URL and ids, emulated or real. |
| [`Agentics.Extensions.Aspire.Hetzner`](src/Aspire.Hosting.Hetzner/) | `AddHetzner` — Hetzner's Inference API: the real service with its key and API token as secret parameters, or under `aspire start` with `.RunAsEmulator()` a local **Hetzner emulator** on two ports — inference (Chat Completions, Responses, Embeddings and Anthropic Messages, with the Foundry emulator's scripted playback) and the inference-token management API with Hetzner's prices, VAT, cost caps, rate limit, token limit and measured error bodies. |
| [`Agentics.Extensions.Aspire.Anthropic`](src/Aspire.Hosting.Anthropic/) | `AddAnthropicOrganization` — an Anthropic API organisation: the real API with its API key, optional admin key and pool keys as secret parameters, or under `aspire start` with `.RunAsEmulator()` a local **Anthropic emulator** on one port — Messages (with streaming and `count_tokens`), Models, and the Admin API a platform reads and writes (API keys and their status, user profiles for attribution, rate limits, usage and cost reports), with measured headers and error bodies. |
| [`Agentics.Extensions.Aspire.OpenAIOrganization`](src/Aspire.Hosting.OpenAIOrganization/) | `AddOpenAIOrganization` — an OpenAI API organisation: the real API with a project key and an admin key as secret parameters, or under `aspire start` with `.RunAsEmulator()` a local **OpenAI organisation emulator** on one port — Chat Completions, Responses and Embeddings, plus the Admin API a platform mints with (projects, service accounts, keys with spend limits, model permissions, rate limits, usage and costs), with measured error bodies. |
| [`Agentics.Extensions.Aspire.VercelAIGateway`](src/Aspire.Hosting.VercelAIGateway/) | `AddVercelAIGateway` — Vercel AI Gateway: the real gateway with its AI Gateway key as a secret parameter, or under `aspire start` with `.RunAsEmulator()` a local **Vercel AI Gateway emulator** (Chat Completions, Responses, Embeddings, Anthropic Messages, the public catalogue with pricing and availability, credits, spend report) with the free tier's limits, model steering, gateway headers and billing fields as measured. |
| [`Agentics.Extensions.Aspire.Scaleway`](src/Aspire.Hosting.Scaleway/) | `AddScaleway` — Scaleway Generative APIs: the real service with an IAM API key's access and secret key as secret parameters (and optionally a Project id), or under `aspire start` with `.RunAsEmulator()` a local **Scaleway emulator** (Chat Completions, Responses, Embeddings, the serverless model list, `/{project_id}/v1`) with the 401/403 answers and headers as measured and the documented 422/423/429, and the IAM API a platform mints a key per registration with (`AddAdminKey()`), with the measured naming rules, expiry and the minute a deleted key keeps answering. |
| [`Agentics.Extensions.Aspire.AI`](src/Aspire.Hosting.AI/) | An AI platform speaking ai-platform/1 (Draft 1), run locally as an emulator in front of Foundry, and `WithAIPlatform(...)`: an app registers itself in a project with the developer's `pks ai login`, gets a key, and receives `AI_*`/`OPENAI_*` variables. The app waits, showing `Login required`, until someone has signed in. `WithToolCatalog` puts a Draft 2 tool catalog (connectors, groups, grants, `{platform}/mcp`) behind the platform. |
| [`Agentics.Extensions.Aspire.AI.Azure`](src/Aspire.Hosting.AI.Azure/) | `PublishAsAzureApiManagement` — the publish-mode counterpart of the AI platform's `RunAsEmulator`: under `aspire publish`/`deploy` the same platform goes to Azure with Azure API Management as its origin, Microsoft Foundry behind it and the control plane on Azure Container Apps, minting a product per registration and a subscription per key. Run mode is unchanged. |
| [`Agentics.Extensions.Aspire.Git`](src/Aspire.Hosting.Git/) | `AddGitHost` — a git host that is GitHub (`.GitHub(owner)`, token or GitHub App as parameters) or Azure DevOps when deployed, and a local pks-agent-git server under `aspire start` (`.RunAsEmulator()`). `WithReference(git)` hands an app the repository base, API and credential; the AI platform binds to it with `ai.WithGit(git)`. |
| [`Agentics.Extensions.Aspire.Stripe`](src/Aspire.Hosting.Stripe/) | `AddStripeListen` — the Stripe CLI as Aspire-managed webhook listeners, standard **and** Connect, installing the CLI itself when it is missing instead of failing with `executable file not found in $PATH`. |
| [`Agentics.Extensions.Aspire.UserData`](src/Aspire.Hosting.UserData/) | `WithUserData` — points a file-backed app at its data directory and adds a dashboard command that pulls a redacted copy of production down over SSH, so debugging against real data does not mean carrying real credentials. `aspire start -- --sync-prod` fetches before anything starts, so a release can be rehearsed against production's data at boot. |
| [`Agentics.Extensions.Aspire.Declare`](src/Aspire.Hosting.Agentics.Declare/) | `AddAgenticsDeclare` / `AddAgenticsCapability` — the AppHost declares which parameters it needs and what kind of credential would satisfy them, in a dependency-free pipeline step that starts nothing. [`pks aspire run`](https://github.com/pksorensen/pks-cli) reads that and starts the real run with the answers already in the environment, so no endpoint or key is pasted, prompted for, or left in user secrets. |
| [`Agentics.Extensions.Aspire.MitID`](src/Aspire.Hosting.MitID/) | `AddMitIdTestUsers` / `WithMitIdTestUsers` — points an AppHost at a running `agent-mitid` registry and injects `MITID_SERVICE_URL` + `MITID_MCP_TOKEN`, so an integration test can approve a MitID **pre-production** login without a phone. Injects nothing when unconfigured, so the suite still runs on a laptop with no token. |
| [`Agentics.MitID.Testing`](src/Agentics.MitID.Testing/) | The client behind it — plays the MitID code app over REST against `pp.mitid.dk`, either directly or through an `agent-mitid` registry. One call at the moment a login is waiting; no browser, no phone, about a second. Test environment only: the host is a constant, not a setting. |

Each package has its own README with usage.

**Samples:** [`samples/ai-platform`](samples/ai-platform/apphost/) is a complete, fictional AI
platform on your machine (Foundry emulator, ai-platform/1 emulator, a Home portal built on
`WithAIPlatform`), with a step-by-step demo, a variant where Codex builds the portal, and an
optional tool catalog that takes the unpublished toolgate reference implementation as a local path
dependency.
One upstream each, real or emulated with no account and no keys (`<Name>__Emulated=true`):
[`hetzner`](samples/ai-platform/hetzner/), [`anthropic`](samples/ai-platform/anthropic/),
[`openai`](samples/ai-platform/openai/), [`vercel`](samples/ai-platform/vercel/) and
[`scaleway`](samples/ai-platform/scaleway/), each with its key
modes and the conformance probe's result against the emulator.
[`samples/teams-bot`](samples/teams-bot/apphost/) runs a conversational Teams bot against the
Teams emulator: sign in through the tenant emulator, then streamed answers, Adaptive Cards and
proactive messages, with no Azure subscription.
[`samples/fabric`](samples/fabric/apphost/) runs a fictional group's sales model in the Fabric
emulator, three people with different roles, and a KPI app that queries it with DAX.

## Install

```bash
dotnet add package Agentics.Extensions.Aspire.Terminal
dotnet add package Agentics.Extensions.Aspire.QrCode
dotnet add package Agentics.Extensions.Aspire.Testing.Videos
dotnet add package Agentics.Extensions.Aspire.Testkit
dotnet add package Agentics.Extensions.Aspire.NextJs
dotnet add package Agentics.Extensions.Aspire.MicrosoftTenant
dotnet add package Agentics.Extensions.Aspire.MicrosoftGraph
dotnet add package Agentics.Extensions.Aspire.AzureResourceManager
dotnet add package Agentics.Extensions.Aspire.Registry
dotnet add package Agentics.Extensions.Aspire.FordConnect
dotnet add package Agentics.Extensions.Aspire.Foundry
dotnet add package Agentics.Extensions.Aspire.AI
dotnet add package Agentics.Extensions.Aspire.Git
dotnet add package Agentics.Extensions.Aspire.TeamsBot
dotnet add package Agentics.Extensions.Aspire.Fabric
dotnet add package Agentics.Extensions.Aspire.Stripe
dotnet add package Agentics.Extensions.Aspire.UserData
dotnet add package Agentics.Extensions.Aspire.Declare
dotnet add package Agentics.Extensions.Aspire.MitID
dotnet add package Agentics.MitID.Testing
```

## Versioning & release

All packages share one version (`version.txt`), bumped by
[release-please](https://github.com/googleapis/release-please) from Conventional Commits.
On release, `.github/workflows/release.yml` runs every test suite, packs and pushes all packages to
nuget.org via **NuGet.org Trusted Publishing (OIDC)** — no stored `NUGET_API_KEY` — and publishes the
emulator images the packages pull by default, tagged with the same version:
`ghcr.io/pksorensen/{microsoft-tenant,fordconnect,foundry,ai-platform,teams}-emulator`. The git host
image (`ghcr.io/pksorensen/agent-git`) has a prepared job that only runs when asked to; until it is
published, `RunAsEmulator()` on a git host needs a pks-agent-git checkout or an image of your own.

## License

[MIT](LICENSE)
