#!/usr/bin/env node
// gen-scenario: writes ../scenarios/build-home-portal.yaml, the recorded Codex scenario that builds
// this portal, from the portal's CURRENT files. The source tree is the truth: regenerate the
// scenario after every change, never edit the YAML by hand.
//
//   node scripts/gen-scenario.mjs                    write the scenario
//   node scripts/gen-scenario.mjs --check            exit 1 if the committed scenario is stale
//   node scripts/gen-scenario.mjs --emulator <url>   also PUT it to a running Foundry emulator
//   --src <dir> --out <file>                         another source tree or target (tests)
//
// Rules, from the Foundry emulator's playback engine and the kit contract:
//  * One step per file. Every step with calls has a non-empty text: the engine finds the next step
//    by counting assistant messages, so one message per step keeps the count in line.
//  * A text-only step ends Codex's turn, so only the last step is text only.
//  * Files up to SPLIT_BYTES are written with writeFile. Larger files are written by shell steps,
//    `cat >` then `cat >>`, one part per step, each with a PowerShell twin.
//  * package.json is written last: scripts/home-dev.sh starts the dev server as soon as it exists.
//  * Every step books a fixed usage, so the whole thread stays far below the tier's tokens/minute.
//  * Playback substitutes a few emulator variables in every string. A source file that contains one
//    would come back changed, so the check refuses it. This file builds those names at runtime.
import { readFileSync, writeFileSync, readdirSync, statSync, existsSync } from 'node:fs';
import { join, relative, dirname, resolve, posix } from 'node:path';
import { fileURLToPath } from 'node:url';
import { Document, parse } from 'yaml';

const HERE = dirname(fileURLToPath(import.meta.url));
const SPLIT_BYTES = 16000;
const MAX_PLANNED_TOKENS = 100000;
const USAGE = { inputTokens: 300, outputTokens: 200, cachedTokens: 0 };
const EOF_MARKER = 'EOF';
const VARS = ['lastUserText', 'firstUserText', 'prompt', 'slug', 'model', 'step', 'cwdUrl', 'projectRemote', 'projectName']
  .map((v) => String.fromCharCode(36) + v);

const NAME = 'build-home-portal';
const PROMPT_REGEX = '(?i)\\bbuild\\b.*\\bhome portal\\b';
const DESCRIPTION = 'Codex builds the Home portal (Vite + React) file by file: access, projects, usage and a new-project flow on an ai-platform/1 platform.';
const FINAL_TEXT = 'The Home portal is ready. It starts on its own in a moment.';

// What Codex says before each file. A file without a line here gets a plain "Writing <path>."
const NOTES = {
  '.gitignore': 'I am building the Home portal as a small Vite + React app on the AI platform. It talks to the platform through the open protocol only. First the ignore file, so build output never lands in git.',
  'README.md': 'A short README: what the portal shows, how it signs in, and the one file that re-themes it.',
  'tsconfig.json': 'TypeScript settings for the browser code.',
  'index.html': 'The page shell. The body carries the marker the checks look for.',
  'vite.config.ts': 'The dev server. It serves /config.json from the environment the AppHost injects, and proxies /ai to the platform with the portal\'s own key, server side, so the browser never holds a key. /assistant is the chat behind the assistant: it adds the key and streams the answer from role chat.',
  'theme.default.json': 'The neutral default theme. A twin replaces it with one file, named in HOME_PORTAL_THEME_FILE.',
  'src/main.tsx': 'The entry point.',
  'src/config.ts': 'Boot: read /config.json, apply the theme, fetch the platform\'s discovery document and check it the way the protocol asks.',
  'src/auth.ts': 'Sign-in: authorization code with PKCE against the issuer from discovery, tokens in session storage, refresh with the refresh token.',
  'src/api.ts': 'The control-plane client. Bearer token, problem+json errors, and a 401 sends the person back to sign-in.',
  'src/slug.ts': 'The slug rule that turns a project name into its id, the same rule the CLI uses.',
  'src/format.ts': 'Number and date formatting. Tokens and requests only.',
  'src/router.ts': 'A small hash router, no library.',
  'src/assistant.tsx': 'The assistant: a chat in the bottom-right corner. It streams the answer from /assistant, keeps focus inside while open, and Esc closes it.',
  'src/ui.tsx': 'Shared pieces: cards, tags, stats, loading and error states.',
  'src/App.tsx': 'The shell: sidebar, top bar with the person\'s name, and the pages.',
  'src/pages/Overview.tsx': 'The front page: who I am, my projects and this month\'s tokens at a glance.',
  'src/pages/Access.tsx': 'My access: scopes, project memberships and the platform\'s model catalogue.',
  'src/pages/Projects.tsx': 'My projects, with each app\'s grant: roles, the platform model each resolves to, where it runs, and the limits.',
  'src/pages/Usage.tsx': 'Usage this month, by project, by app and model, and my own share.',
  'src/pages/SignIn.tsx': 'The signed-out front page: the theme\'s background or a generated line field, the wordmark, one headline and the sign-in button. All of it comes from the theme file.',
  'src/pages/NewProject.tsx': 'Start a project: create it, register its first app and ask for a dev grant, then show the next commands.',
  'src/styles/tokens.css': 'Design tokens. Every colour, the font stack and the radius are variables, so a theme file can change them.',
  'src/styles/base.css': 'Base styles and the shell layout.',
  'src/styles/signin.css': 'Styles for the front page. Its colours are hero variables the theme sets.',
  'src/styles/assistant.css': 'Styles for the assistant: the round button, the panel, the bubbles. On a phone the panel fills the screen.',
  'src/styles/components.css': 'Component styles: cards, tables, tags, forms.',
  'scripts/home-dev.sh': 'The start script the AppHost runs. It waits for package.json, installs once and starts Vite on the injected port.',
  'scripts/portal-check.mjs': 'A headless check: sign in through the picker, find the Home project, start a second one and wait for its grant.',
  'scripts/slug-test.mjs': 'A test for the slug rule against the shared vectors.',
  'scripts/slug-vectors.json': 'The shared slug test vectors.',
  'scripts/gen-scenario.mjs': 'The generator that turns these files into a recorded scenario, so the build can be replayed.',
  'package-lock.json': 'The lockfile, so the install is the same one every time (npm ci).',
  'package.json': 'Last, package.json. Once it exists the AppHost installs the dependencies and starts the portal.',
};

// ---- arguments ---------------------------------------------------------------------------------
const args = process.argv.slice(2);
let check = false, emulator = null;
let src = resolve(HERE, '..');
let out = resolve(HERE, '..', '..', 'scenarios', `${NAME}.yaml`);
for (let i = 0; i < args.length; i++) {
  const a = args[i];
  if (a === '--check') check = true;
  else if (a === '--emulator') emulator = args[++i];
  else if (a === '--src') src = resolve(args[++i]);
  else if (a === '--out') out = resolve(args[++i]);
  else { console.error(`Unknown argument: ${a}\nUsage: node scripts/gen-scenario.mjs [--check] [--emulator <url>] [--src <dir>] [--out <file>]`); process.exit(2); }
}

// ---- files: exactly what the acceptance byte rule compares ------------------------------------
// find . -path ./node_modules -prune -o -path ./dist -prune -o -type f  minus *.log. The lockfile is
// included, so the Codex-built folder installs with `npm ci` exactly like the ready-made one.
function walk(dir) {
  const files = [];
  for (const entry of readdirSync(dir).sort()) {
    const full = join(dir, entry);
    const rel = relative(src, full).split('\\').join('/');
    if (rel === 'node_modules' || rel === 'dist') continue;
    if (statSync(full).isDirectory()) files.push(...walk(full));
    else if (!/\.log$/.test(rel)) files.push(rel);
  }
  return files;
}

function problems(rel, buf) {
  const found = [];
  let text;
  try { text = new TextDecoder('utf-8', { fatal: true }).decode(buf); } catch { return [`${rel}: not valid UTF-8`]; }
  if (text.length === 0) return [`${rel}: empty file`];
  if (text.charCodeAt(0) === 0xfeff) found.push(`${rel}: starts with a BOM`);
  if (text.includes('\r')) found.push(`${rel}: has CR characters (LF only)`);
  if (!text.endsWith('\n')) found.push(`${rel}: no trailing newline`);
  else if (text.endsWith('\n\n')) found.push(`${rel}: more than one trailing newline`);
  text.split('\n').forEach((line, i) => {
    if (line === EOF_MARKER) found.push(`${rel}:${i + 1}: a line reads ${EOF_MARKER}`);
    if (line.startsWith("'@")) found.push(`${rel}:${i + 1}: a line starts with '@`);
    if (line === 'FOUNDRY_EMULATOR_EOF') found.push(`${rel}:${i + 1}: a line is the emulator's heredoc marker`);
  });
  for (const v of VARS) if (text.includes(v)) found.push(`${rel}: contains the emulator variable ${v}, which playback would replace`);
  return found;
}

const sq = (s) => `'${s.replace(/'/g, `'\\''`)}'`;
const pq = (s) => `'${s.replace(/'/g, "''")}'`;

function splitLines(text, max) {
  const parts = [];
  let current = '';
  for (const line of text.slice(0, -1).split('\n')) {
    const add = line + '\n';
    if (current && Buffer.byteLength(current + add) > max) { parts.push(current); current = ''; }
    current += add;
  }
  if (current) parts.push(current);
  return parts;
}

function shellParts(path, text) {
  const dir = posix.dirname(path);
  return splitLines(text, SPLIT_BYTES).map((part, i) => ({
    shell: (i === 0 && dir !== '.' ? `mkdir -p ${sq(dir)} && ` : '') +
      `cat ${i === 0 ? '>' : '>>'} ${sq(path)} <<'${EOF_MARKER}'\n${part.slice(0, -1)}\n${EOF_MARKER}`,
    powerShell: (i === 0 && dir !== '.' ? `New-Item -ItemType Directory -Force -Path ${pq(dir)} | Out-Null\n` : '') +
      `[System.IO.File]::${i === 0 ? 'WriteAllText' : 'AppendAllText'}((Join-Path (Get-Location) ${pq(path)}), @'\n${part}'@ + "\`n")`,
  }));
}

// ---- build ---------------------------------------------------------------------------------------
const errors = [];
if (!existsSync(src)) { console.error(`No source directory: ${src}`); process.exit(2); }
const files = walk(src);
if (!files.includes('package.json')) errors.push('package.json is missing');
const ordered = [...files.filter((f) => f !== 'package.json'), ...files.filter((f) => f === 'package.json')];
const content = new Map();
for (const f of ordered) {
  const buf = readFileSync(join(src, f));
  errors.push(...problems(f, buf));
  content.set(f, buf.toString('utf8'));
}
if (errors.length) fail(errors);

const steps = [];
for (const f of ordered) {
  const text = content.get(f);
  const note = NOTES[f] ?? `Writing ${f}.`;
  if (Buffer.byteLength(text) <= SPLIT_BYTES) {
    steps.push({ text: note, calls: [{ writeFile: { path: f, content: text } }], usage: { ...USAGE } });
  } else {
    const parts = shellParts(f, text);
    parts.forEach((call, i) => steps.push({
      text: i === 0 ? `${note} (part 1 of ${parts.length})` : `Continuing ${f} (part ${i + 1} of ${parts.length}).`,
      calls: [call],
      usage: { ...USAGE },
    }));
  }
}
steps.push({ text: FINAL_TEXT, usage: { ...USAGE } });

steps.forEach((s, i) => {
  if (s.calls?.length && !s.text?.trim()) errors.push(`step ${i}: has calls but no text`);
  if (!s.calls?.length && i !== steps.length - 1) errors.push(`step ${i}: text only before the end would stop Codex`);
});
const planned = steps.length * (USAGE.inputTokens + USAGE.outputTokens + USAGE.cachedTokens);
if (planned > MAX_PLANNED_TOKENS) errors.push(`planned usage ${planned} tokens exceeds ${MAX_PLANNED_TOKENS} (fewer or merged files)`);
const last = steps.findLastIndex((s) => s.calls?.some((c) => c.writeFile?.path === 'package.json' || c.shell?.includes(`${sq('package.json')} <<`)));
if (last !== steps.length - 2) errors.push('package.json must be the last file written');
if (errors.length) fail(errors);

const doc = new Document({
  name: NAME,
  description: DESCRIPTION,
  onExhausted: 'last',
  trigger: { promptRegex: PROMPT_REGEX },
  steps,
});
doc.commentBefore = ' GENERATED by home-portal/scripts/gen-scenario.mjs from the files in home-portal/.\n' +
  ' Do not edit by hand: change the portal and run `node scripts/gen-scenario.mjs`.';
const yaml = doc.toString({ lineWidth: 0, minContentWidth: 0, blockQuote: 'literal' });

// Round trip: every file must come back byte for byte from the YAML.
const back = parse(yaml);
for (const f of ordered) {
  const calls = back.steps.flatMap((s) => s.calls ?? []);
  const whole = calls.find((c) => c.writeFile?.path === f)?.writeFile.content;
  const joined = whole ?? calls
    .filter((c) => c.shell && (c.shell.includes(`cat > ${sq(f)} <<`) || c.shell.includes(`cat >> ${sq(f)} <<`)))
    .map((c) => c.shell.split('\n').slice(1, -1).join('\n') + '\n').join('');
  if (joined !== content.get(f)) errors.push(`${f}: does not survive the YAML round trip`);
}
if (errors.length) fail(errors);

const summary = `${ordered.length} files, ${steps.length} steps, ${planned} planned tokens`;
if (check) {
  const current = existsSync(out) ? readFileSync(out, 'utf8') : null;
  if (current !== yaml) fail([`${relative(process.cwd(), out)} is stale. Run: node scripts/gen-scenario.mjs`]);
  console.log(`ok ${NAME}: in step with the portal (${summary})`);
} else {
  writeFileSync(out, yaml);
  console.log(`ok ${NAME}: wrote ${relative(process.cwd(), out)} (${summary})`);
}

if (emulator) {
  const base = emulator.replace(/\/+$/, '');
  const res = await fetch(`${base}/_emulator/scenarios/${NAME}`, { method: 'PUT', headers: { 'content-type': 'application/yaml' }, body: yaml });
  if (!res.ok) fail([`the emulator refused the scenario (HTTP ${res.status}): ${await res.text()}`]);
  const health = await (await fetch(`${base}/healthz`)).json();
  if (health.scenarioErrors?.length) fail([`the emulator reports scenario errors: ${JSON.stringify(health.scenarioErrors)}`]);
  console.log(`ok ${NAME}: loaded into ${base}`);
}

function fail(list) {
  console.error(`gen-scenario failed:\n  ${list.join('\n  ')}`);
  process.exit(1);
}
