# Home portal

Home is a small Vite + React portal for the people on an AI platform that speaks
**ai-platform/1**. A person signs in and sees:

- **My access**: who they are, the scopes on their sign-in, their project memberships, and the
  platform's model catalogue;
- **Projects**: every project they belong to, each app's dev grant (role → platform model, where it
  is served, limits, status) and their own keys, masked;
- **Usage**: this month's tokens by project, app, platform model and person;
- **Start a project**: creates a project, registers its first app and asks for a dev grant, all
  through the protocol.
- **The assistant**: a chat in the bottom-right corner of every page. The browser posts the
  conversation to `/assistant`; the dev server adds the portal's key and streams the answer from
  role `chat`. Each question goes up as `[<AI_APP>] <question>` with the earlier turns folded into
  the system message, so the recorded `ask-home-*` scenarios answer it (see `../apphost/README.md`).

It is an ordinary consumer app on the platform. It only uses the protocol's own endpoints
(`/.well-known/ai-platform`, the issuer's OpenID metadata, `/api/v1/*`), and its own AI calls go
through its own registration.

## Running it

The sample AppHost starts it with `WithAIPlatform(ai, "home", r => r.Role("chat"))`, which injects:

| Variable | Used for |
| --- | --- |
| `AI_PLATFORMURL` | The platform. The browser fetches its discovery document |
| `AI_PROJECT`, `AI_APP` | The portal's own registration (served in `/config.json`) |
| `AI_URI`, `AI_KEY` | The portal's own inference endpoint and key. **The key never reaches the browser**: `/ai/*` is proxied to `AI_URI` with the key added on the server |
| `PORT` | The dev server's port (`strictPort`) |
| `HOME_PORTAL_THEME_FILE` | Optional. A theme file (below) |

`scripts/home-dev.sh <dir>` is what the AppHost runs. It waits for `<dir>/package.json`, installs
once and starts Vite. `<dir>` is `.` for this ready-made portal, or the folder Codex builds it in.

By hand, against a running platform:

```bash
npm install
AI_PLATFORMURL=http://localhost:7300 PORT=7373 npm run dev
```

## Sign-in

Authorization code with PKCE against the issuer named in discovery (`auth.issuer`), with client
`aip-portal` (or `AIP_PORTAL_CLIENT_ID` when the AppHost sets it), redirect `{portal}/callback`, scope
`ai.develop` and `resource={platform.id}`. When the platform brokers sign-in (`auth.brokered: true`,
an Entra-style tenant), the portal still signs in at the issuer directly and adds
`openid profile offline_access` to the scope, since such an issuer gives a refresh token only then. The tokens
stay in the tab's `sessionStorage` and are refreshed with the refresh token. Control-plane calls go
straight to the platform with `Authorization: Bearer`. If the issuer's metadata cannot be read
cross-origin, the portal's own server reads it (`/issuer-metadata.json`), taking the issuer from the
platform's discovery document.

## Theme: one file

Every colour, the font stacks and the radius are CSS variables (`src/styles/tokens.css`). The
defaults are the neutral Tangkraft theme in `theme.default.json`. Point `HOME_PORTAL_THEME_FILE` at
another JSON file to re-theme the portal; it is laid over the default, so it may be partial.

```json
{
  "name": "Any name",
  "wordmark": "Text shown as the wordmark",
  "product": "Home",
  "marker": "Fictional demo: …",
  "colors": {
    "primary": "#1f6f5c", "primaryDark": "#144a3e", "primaryLight": "#3c9a80", "onPrimary": "#ffffff",
    "surface": "#ffffff", "surfaceWarm": "#f4f6f3", "surfaceSunken": "#eef1ec", "border": "#d5dbd3",
    "text": "#1c2421", "textMuted": "#5a6661", "accent": "#9a6b16", "ok": "#2f7a5b", "alert": "#b3412f"
  },
  "font": { "ui": "Inter, system-ui, sans-serif", "code": "ui-monospace, monospace" },
  "shape": { "radius": "10px" }
}
```

`colors.<name>` becomes `--color-<kebab-name>`, `font.ui` `--font-ui`, `font.code` `--font-code` and
`shape.radius` `--radius`. The marker is always shown; a marker that does not say "Fictional demo"
gets it in front.

### The signed-out front page

A signed-out person sees a full-bleed front page: wordmark, eyebrow, headline, lead, one sign-in
button and a note, with the marker in the footer. All of it comes from the theme's `hero` block:

```json
{
  "wordmarkSvg": "wordmark-light.svg",
  "hero": {
    "eyebrow": "{platform}",
    "headline": "{wordmark} {product}:\nyour AI workspace",
    "lead": "Your access, your projects and your token usage in one place.",
    "button": "Sign in with your {wordmark} account",
    "note": "Your keys, projects and token usage are tied to your account on {platform}.",
    "background": "hero.svg",
    "pattern": "currents",
    "wordmarkSvg": "wordmark-light.svg",
    "colors": {
      "background": "#0f3a31", "text": "#f3f6f1", "muted": "#b9cbc2", "eyebrow": "#e2bd73",
      "button": "#e2bd73", "onButton": "#10261f", "buttonHover": "#efcf8f",
      "line": "#4f8f7a", "lineAccent": "#e2bd73"
    }
  }
}
```

- Text may use `{product}`, `{platform}` (the name in discovery) and `{wordmark}`; a `\n` in the
  headline is a line break.
- `background` is an image (`.svg`, `.png`, `.jpg`, `.webp`, up to 512 KB) that covers the page,
  anchored right; the left of the page is shaded with `colors.background`, so draw the image to
  fade into that colour. Without an image the portal draws its own line field (`pattern:
  "currents"`) in `colors.line` and `colors.lineAccent`; `"none"` leaves the colour plain.
- `wordmarkSvg` at the top level is the wordmark on the sidebar (on `colors.primaryDark`);
  `hero.wordmarkSvg` overrides it on the front page. Without either, the wordmark is text.
- Image paths are relative to the theme file. The dev server inlines them into `/config.json`
  as data URIs; nothing else is read from disk.

The neutral default is a deep green page with the generated line field.

## Checks

```bash
npm run check                  # types, the slug vectors, and the scenario is in step with the files
npm run build                  # production build into dist/
PORTAL_URL=http://localhost:7373 AIP_DEMO_USER=mikkel.lund@tangkraft.test PROJECT2_NAME=Kundeservice \
  node scripts/portal-check.mjs   # a real browser: sign in, find home, start a project (exit 3: no Playwright)
```

`portal-check.mjs` needs Playwright, which is not a dependency:
`npm i --no-save playwright` (its Chromium must be installed).

## The recorded Codex scenario

`../scenarios/build-home-portal.yaml` replays Codex building exactly these files, one step per file,
through the platform. It is generated from this folder and must never be edited by hand:

```bash
node scripts/gen-scenario.mjs            # after every change to any file here
node scripts/gen-scenario.mjs --check    # fails when the scenario is stale
```

Every file here except `node_modules/`, `dist/`, `package-lock.json` and `*.log` is part of the
scenario, so do not leave other files in this folder.
