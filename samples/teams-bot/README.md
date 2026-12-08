# Teams bot sample

A conversational Microsoft Teams bot that runs without Azure. Everything in it is invented:
Tangkraft, its people, the bot.

| Resource | What it is | Port |
| --- | --- | --- |
| `tangkraft-id` | Microsoft tenant emulator: who you can sign in as (Mikkel Lund, Anders Berg) | 7465 |
| `helper-bot` → `teams` | `AddTeamsBot("helper-bot", "teams/teams-app.json").RunAsEmulator(...)`: the Teams emulator | 7476 |
| `helper` | The bot, [`bot/bot.mjs`](bot/bot.mjs): plain Node 20, no dependencies | 7477 |
| dashboard | Aspire dashboard | 17400 |

From the repository root:

```bash
aspire start --apphost samples/teams-bot/apphost/apphost.csproj
```

Open http://localhost:7476 and sign in as Mikkel Lund. Then, in the chat with Tangkraft Helper:

- Write anything, and the answer is **streamed**: an informative update, the text growing
  every few words, then a final message.
- `card` sends an Adaptive Card. *Send* uses `Action.Submit`, and the bot replies.
  *Update card* uses `Action.Execute`, and the bot replaces the card.
- `notify me` makes the bot write on its own a few seconds later, through `POST /v3/conversations`.

The bot checks the JWT on every activity against the emulator's published key. The emulator
injects the settings it needs as environment variables, documented in
[the TeamsBot README](../../src/Aspire.Hosting.TeamsBot/README.md#running-locally-the-teams-emulator).
Under `aspire deploy`, the same `AddTeamsBot` provisions a real Azure Bot instead.
