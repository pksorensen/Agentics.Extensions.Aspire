# Agentics.Extensions.Aspire.TeamsBot

Lets an app send Microsoft Teams notifications under its own name ("Margin",
"DISCO", …). One call in the AppHost covers both halves:

- **Azure:** an Azure Bot (`Microsoft.BotService/botServices`, F0) with the Teams
  channel switched on. The bot *is* the sender's user-assigned managed identity,
  so there is no app registration and no secret.
- **Teams:** on `aspire deploy`, the Teams app package for the bot that was just
  deployed is written to `aspire-output/<resource>/<bot>.zip` and listed in the
  deploy summary. This zip is what you upload in Teams or hand to IT.

```csharp
var webIdentity = builder.AddAzureUserAssignedIdentity("web-identity");
web.WithAzureUserAssignedIdentity(webIdentity);

var bot = builder.AddTeamsBot("teams-bot", "teams/teams-app.json", environment: "demo")
    .WithIdentity(webIdentity);

web.WithTeamsBot(bot);   // TEAMS_BOT_APP_ID + TEAMS_TENANT_ID
```

## teams-app.json

The file sits beside its two icons. Its paths are relative to the file itself.

```json
{
  "appId": "<a GUID you generate once and never change>",
  "version": "1.0.0",
  "botName": "bot-myapp-notify",
  "name": { "short": "MyApp", "full": "MyApp — notifications" },
  "description": { "short": "≤ 80 chars", "full": "≤ 4000 chars" },
  "developer": { "name": "…", "websiteUrl": "https://…", "privacyUrl": "https://…", "termsOfUseUrl": "https://…" },
  "accentColor": "#4400cc",
  "validDomains": [],
  "icons": { "color": "color.png", "outline": "outline.png" }
}
```

- `color.png` is 192×192. `outline.png` is 32×32, white on transparent.
- `name.short` is the sender's name in every chat. Teams caps it at 30
  characters.

## Group chats and channels

The app goes in the personal chat only, unless you say otherwise:

```csharp
var bot = builder.AddTeamsBot("teams-bot", "teams/teams-app.json", environment)
    .WithIdentity(webIdentity)
    .WithGroupChats()   // group chats, a chat between two people included
    .WithChannels();    // a team's channels
```

`WithScopes(TeamsBotScopes.Personal | TeamsBotScopes.GroupChat)` says the same in
one call, and `"scopes": ["personal", "groupChat", "team"]` in `teams-app.json`
is the default the AppHost starts from. The command menu follows the scopes.
`WithChannels()` covers private and shared channels as well: the manifest then
declares `"supportsChannelFeatures": "tier1"`, which Teams requires before it
offers an app there. Such a channel is added to one at a time, after the app is
in the team.

In a group chat or a channel the bot only receives messages that @mention it,
and everyone there reads its answers: an app that answers with a person's own
data should keep that to the personal chat (`conversation.conversationType`).

## Reading the conversation

`.WithChatHistory()` lets the bot read the group chats and channels it is in:
Teams then delivers every message there, not only those that @mention it, and
the bot's own identity can list the history through Graph
(`GET /chats/{id}/messages`, `GET /teams/{id}/channels/{id}/messages`). The
manifest asks for `ChatMessage.Read.Chat` and `ChannelMessage.Read.Group` as
resource-specific consent, which the chat's or team's owner grants when the app
is added or updated, and only for that chat or team. The bot should go on
answering only when it is @mentioned.

## Offering the package from the app

`WithTeamsBot` also gives the app `TEAMS_APP_MANIFEST`: the `manifest.json` this
package builds (base64 UTF-8 JSON) with `${TEAMS_BOT_APP_ID}` where the bot id
goes. An app with a "download the Teams app" link replaces the placeholder with
`TEAMS_BOT_APP_ID` and zips it with the two icons, so the package people upload
is the one the AppHost describes, never a second copy of these rules.

## Conversational bots

By default the bot is notification-only: Teams shows no compose box. To let
people write to it, set `"conversational": true` in `teams-app.json`, bump
`version`, and give the bot an endpoint for the activities Teams posts:

```csharp
var bot = builder.AddTeamsBot("teams-bot", "teams/teams-app.json", environment)
    .WithIdentity(webIdentity)
    .WithMessagingEndpoint("https://web.example.net/api/teams/messages");
```

A conversational bot without an endpoint fails `aspire deploy` in the package
step. The endpoint is a plain URL, not a reference to the web resource: the web
app already consumes the bot's outputs, and the reverse reference would be a
cycle. The receiving app must verify the Bot Connector's JWT itself (issuer
`https://api.botframework.com`, audience = bot app id, `serviceUrl` claim, key
endorsement for the channel). Locally, `RunAsEmulator` + `WithEmulatorMessagingEndpoint`
take the place of `WithMessagingEndpoint` (below).

A conversational bot can also list its commands. Teams shows them in a menu by
the compose box, and choosing one sends its title to the bot as an ordinary
message:

```json
"commands": [
  { "title": "portfolio", "description": "Your portfolios with customers and projects" },
  { "title": "team", "description": "Your team and its allocation this month" }
]
```

At most 10 are used; a title is cut at 32 characters and a description at 128.
Bump `version` and re-upload the package when the list changes.

## Running locally: the Teams emulator

`RunAsEmulator()` makes the same AppHost code run without Azure under `aspire start`.
The bot is not provisioned. Instead, a **Teams emulator** runs next to it: a web chat client
in the shape of Teams, plus the Bot Connector API the bot talks to. The app from
`teams-app.json` is installed in it with its name, icons, accent colour and commands. Under
`aspire deploy`/`aspire publish` the call does nothing, and the bot deploys as before.

```csharp
var tenant = builder.AddMicrosoftTenant("contoso.test", tenantId, o => o.HostPort = 7465)
    .AddUser("mikkel.lund@contoso.test", "Mikkel Lund", "Developer", []);

var bot = builder.AddTeamsBot("teams-bot", "teams/teams-app.json", environment)
    .WithIdentity(webIdentity)              // used on deploy, ignored by the emulator
    .RunAsEmulator(o => o.HostPort = 7476)  // before WithTeamsBot
    .WithTenant(tenant);                    // optional: sign in through the tenant emulator

web.WithTeamsBot(bot);
bot.WithEmulatorMessagingEndpoint(web.GetEndpoint("http"), "/api/teams/messages");
```

Open the emulator from the dashboard (the bot resource carries a "Chat with …" link). With
`WithTenant`, sign-in is OpenID Connect against the tenant emulator: the emulator registers
itself there as a confidential client. Without it, you type a name. Each person gets a
personal chat with the bot, and the bot receives `installationUpdate` and `conversationUpdate`
the first time they open it.

What the emulator implements, with `channelId` `msteams`:

| | |
| --- | --- |
| Activities to the bot | `message` (text, or `value` from a card's `Action.Submit`), `invoke` `adaptiveCard/action` (`Action.Execute`; a card in the response replaces the card), `conversationUpdate`, `installationUpdate` |
| Bot Connector | `POST /v3/conversations` (proactive, personal chats), `POST …/activities`, `POST …/activities/{id}`, `PUT` and `DELETE` an activity, `typing`, `GET …/members`, `pagedmembers`, `members/{id}` |
| Streaming | The Teams REST protocol: an `informative` or `streaming` typing activity with `streaminfo` opens a stream (`201 {id}`), later updates carry the stream id and the whole text so far (`202`), and a `message` with `streamType: final` closes it. A non-cumulative update or one after `final` gets `403 ContentStreamNotAllowed`; an out-of-order sequence gets `202 ContentStreamSequenceOrderPreConditionFailed`. |
| Client | Markdown, Adaptive Cards (the `adaptivecards` renderer, vendored), hero cards, the commands menu, a typing indicator, edits and deletes, live over SSE |

Not emulated: group chats, channels, meetings, message extensions, task modules, SSO
(`signin/*` invokes), file consent, and uploading a Teams app package zip. A bot's call to
the connector is not authenticated, so a wrong client secret does not fail here.

`WithTeamsBot` on an emulated bot injects literal values instead of the Bicep outputs:

| Variable | Value |
| --- | --- |
| `TEAMS_BOT_APP_ID` | A stable GUID derived from the bot name; the audience of every token the emulator sends |
| `TEAMS_TENANT_ID` | The tenant from `WithTenant`, else a fixed placeholder |
| `TEAMS_SERVICE_URL` | The emulator's own URL with a trailing slash: the `serviceUrl` on every activity, and where proactive messages go |
| `TEAMS_BOT_OPENID_METADATA` | `{emulator}/botframework/v1/.well-known/openidconfiguration` |
| `TEAMS_BOT_TOKEN_ISSUER` | `{emulator}/botframework` |
| `TEAMS_BOT_TOKEN_ENDPOINT` | `{emulator}/botframework/oauth2/v2.0/token` (client credentials, for calling the connector) |
| `TEAMS_BOT_APP_PASSWORD` | A fixed local password for that token request |
| `TEAMS_EMULATOR` | `true` |

### How a bot checks the emulator's tokens

The emulator signs every activity with its own RSA key and publishes it at its own OpenID
metadata. The claims are the same as Teams': `iss` is the issuer above, `aud` is the bot app
id, there is a `serviceurl` claim, and the key carries the endorsement `msteams`. A bot that
validates tokens therefore needs three settings changed: the metadata URL, the issuer and the
audience. Nothing is switched off.

- **Hand-written validation** (as in [`samples/teams-bot/bot/bot.mjs`](../../samples/teams-bot/bot/bot.mjs)):
  take the metadata, issuer and audience from the three variables. This runs end to end over
  plain `http://localhost`.
- **Microsoft 365 Agents SDK** (the `AspNetExtensions.cs` from Microsoft's samples): set
  `TokenValidation:Audiences` = `[TEAMS_BOT_APP_ID]`, `TokenValidation:ValidIssuers` =
  `[TEAMS_BOT_TOKEN_ISSUER]`, and `TokenValidation:OpenIdMetadataUrl` = `TEAMS_BOT_OPENID_METADATA`.
  `AzureBotServiceOpenIdMetadataUrl` does not apply: it is used only for tokens whose issuer
  is exactly `https://api.botframework.com`, and every other issuer is looked up at
  `OpenIdMetadataUrl`.
- **Bot Framework SDK** (`ConfigurationBotFrameworkAuthentication`): set
  `ToBotFromChannelOpenIdMetadataUrl` = `TEAMS_BOT_OPENID_METADATA` and
  `ToBotFromChannelTokenIssuer` = `TEAMS_BOT_TOKEN_ISSUER` for inbound tokens. For the
  token the bot uses to call the connector, `ToChannelFromBotLoginUrl` (with
  `ValidateAuthority` = `false`) is the setting to point at the emulator. MSAL builds its own
  token path from that authority, so it is not yet known which value reaches
  `TEAMS_BOT_TOKEN_ENDPOINT`. The connector does not check the token either way.

Neither SDK has been run against the emulator yet; the setting names above were read from
their source. Two things to confirm first:

- Both SDKs fetch the metadata through IdentityModel's `ConfigurationManager`, and its default
  document retriever allows only `https`. Over plain `http://localhost`, an SDK bot will
  probably need an HTTPS URL for the emulator (`PublicUrl`, for example behind a dev
  certificate or a tunnel).
- The Agents SDK also calls `EnableAadSigningKeyIssuerValidation()`, which checks the signing
  key against Entra's conventions. It may reject the emulator's key, which is not an Entra key.

### Source or image

As with the other emulators, `SourceProject` runs the emulator from a checkout of this
repository with `dotnet run`, and `DockerfileContext` builds its image from one. With
neither set, it pulls `ghcr.io/pksorensen/teams-emulator:<package version>`, and conversations
are kept in a bind-mounted `DataDir`. The sample
[`samples/teams-bot`](../../samples/teams-bot/apphost/) uses the source mode.

## Environments

Any `environment` other than empty or `prod` gets these suffixes:

- the bot: `<botName>-<env>`
- the Teams name: ` (<env>)`
- its own Teams app id, derived stably from `appId`

So demo and prod can live side by side in the tenant's app catalog. If the
suffix would push the short name past 30 characters, the environment appears
in the full name only.

### Your own name

`WithName` names the Teams app outright, replacing `teams-app.json`'s name and
the environment suffix, for example so people can tell a demo bot from
production at a glance:

```csharp
var bot = builder.AddTeamsBot("teams-bot", "teams/teams-app.json", environment);
if (environment != "prod")
    bot.WithName("Kant DEMO", "Kant DEMO — test environment");
```

The short name is at most 30 characters and the full name at most 100; the
full name defaults to the short one. The bot's Azure name and the Teams app id
still follow the environment, so both apps keep living side by side. Bump
`version` and re-upload the package after a rename.

## Pipeline

| Step | Runs after | Does |
|---|---|---|
| `provision-<name>` | `create-provisioning-context` | Deploys the bot (Aspire's standard Bicep step) |
| `teams-package-<name>` | `provision-<name>` | Reads `botAppId`, writes `<bot>.zip` + `<bot>.manifest.json` |

`aspire do teams-package-<name>` rebuilds the package against an existing
deployment.

The package changes only when `teams-app.json` or the icons change. In that
case, bump `version`: Teams only accepts an update with a higher version.

## Before the first deploy

- The subscription must have `Microsoft.BotService` registered:
  `az provider register -n Microsoft.BotService`.
- Sending needs no Graph permissions. The recipient must have the app
  installed, otherwise creating the conversation fails with
  `403 ForbiddenOperationException`.
- Approval is IT's step. They upload the zip in Teams Admin Center → Manage apps,
  or allow custom app upload and push the app via a setup policy.
