#!/usr/bin/env node
// Runs the tool-catalog conformance list (toolgate contract T§9, C1–C21) through this kit's platform.
//
//   node samples/ai-platform/toolgate-conformance/conformance.mjs [--keep]
//
// Starts four local processes on free loopback ports: the kit's AIPlatform.Emulator (built-in sign-in,
// fictional Tangkraft people with roles), the Foundry emulator behind it (so the frozen /x/agentics/mcp
// "home" server is served and C14 can check it), the toolgate reference implementation and its
// fictional sample connectors. It seeds the two template connectors and the test registration through the platform's
// public API only, then runs the toolgate repository's own runner (tests/conformance/run.mjs) against
// the platform's public origin, and stops everything again. Exit code: the runner's.
//
// The toolgate source is a local path dependency (it is not published): AGENTICS_TOOLGATE_SOURCE, or
// projects/pks-agent-toolgate next to this kit checkout in the workspace. State goes under
// samples/ai-platform/.local/ (git-ignored); --keep leaves it there for inspection.
import { spawn, spawnSync } from 'node:child_process';
import { existsSync, mkdirSync, rmSync, writeFileSync, createWriteStream } from 'node:fs';
import { createServer } from 'node:net';
import { randomBytes } from 'node:crypto';
import { dirname, join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';

const here = dirname(fileURLToPath(import.meta.url));
const kit = resolve(here, '../../..');
const keep = process.argv.includes('--keep');

function toolgateSource() {
  const candidates = [
    process.env.AGENTICS_TOOLGATE_SOURCE,
    resolve(kit, '../projects/pks-agent-toolgate'),      // kit checked out as <workspace>/aspire
    resolve(kit, '../../projects/pks-agent-toolgate'),   // kit checked out as <workspace>/.worktrees/<name>
  ].filter(Boolean);
  const found = candidates.find((c) => existsSync(join(c, 'src/Toolgate/Toolgate.csproj')));
  if (!found) {
    console.error(`toolgate source not found; set AGENTICS_TOOLGATE_SOURCE (tried ${candidates.join(', ')})`);
    process.exit(2);
  }
  return found;
}
const toolgate = toolgateSource();

const freePort = () => new Promise((ok, fail) => {
  const s = createServer();
  s.once('error', fail);
  s.listen(0, '127.0.0.1', () => { const { port } = s.address(); s.close(() => ok(port)); });
});

const run = `run-${Date.now()}-${randomBytes(2).toString('hex')}`;
const work = join(kit, 'samples/ai-platform/.local/toolgate-conformance', run);
mkdirSync(work, { recursive: true });

// ---- build ----------------------------------------------------------------------------------

const projects = {
  platform: join(kit, 'src/AIPlatform.Emulator/AIPlatform.Emulator.csproj'),
  toolgate: join(toolgate, 'src/Toolgate/Toolgate.csproj'),
  connectors: join(toolgate, 'src/Toolgate.SampleConnectors/Toolgate.SampleConnectors.csproj'),
  foundry: join(kit, 'src/Foundry.Emulator/Foundry.Emulator.csproj'),
};
for (const [name, csproj] of Object.entries(projects)) {
  const out = join(work, 'bin', name);
  const b = spawnSync('dotnet', ['build', csproj, '-c', 'Debug', '-o', out, '-nologo', '-v', 'q'], { stdio: ['ignore', 'pipe', 'pipe'], encoding: 'utf8' });
  if (b.status !== 0) {
    console.error(`build ${name} failed:\n${b.stdout}\n${b.stderr}`);
    process.exit(2);
  }
}
const dll = { platform: 'AIPlatform.Emulator.dll', toolgate: 'Toolgate.dll', connectors: 'Toolgate.SampleConnectors.dll', foundry: 'Foundry.Emulator.dll' };

// ---- configuration --------------------------------------------------------------------------

const [platformPort, toolgatePort, connectorsPort, foundryPort] = [await freePort(), await freePort(), await freePort(), await freePort()];
const platformUrl = `http://localhost:${platformPort}`;
const toolgateUrl = `http://127.0.0.1:${toolgatePort}`;
const connectorsUrl = `http://127.0.0.1:${connectorsPort}`;
const foundryUrl = `http://127.0.0.1:${foundryPort}`;
const key = randomBytes(24).toString('hex');
const accountKey = randomBytes(16).toString('hex');
const foundryConfig = {
  Accounts: [{
    Name: 'tangkraft-se', SubscriptionId: '00000000-0000-4000-8000-0000000000f1', ResourceGroup: 'rg-ai', Location: 'swedencentral', Kind: 'AIServices',
    Deployments: [{ Name: 'gpt-5.1', ModelName: 'gpt-5.1', ModelVersion: '2025-11-13', ModelFormat: 'OpenAI', SkuName: 'DataZoneStandard', Capacity: 100 }],
    Keys: [{ Name: 'key1', Value: accountKey }],
  }],
};

const anders = 'anders.berg@tangkraft.test';
const sara = 'sara.holt@tangkraft.test';
const mikkel = 'mikkel.lund@tangkraft.test';
const nina = 'nina.vest@tangkraft.test';

const platformConfig = {
  publicUrl: platformUrl,
  dataDir: join(work, 'platform'),
  platform: { name: 'Tangkraft AI', operator: 'Tangkraft IT', instance: 'conformance' },
  selfServiceProjects: true,
  defaultTier: 'experiment',
  demoApproval: true,
  users: [
    { username: anders, name: 'Anders Berg', admin: true },
    { username: sara, name: 'Sara Holt', admin: false, roles: ['Tangkraft.Service'] },
    { username: mikkel, name: 'Mikkel Lund', admin: false },
    { username: nina, name: 'Nina Vest', admin: false },
  ],
  clients: [{
    clientId: 'aip-cli', grants: ['device_code', 'authorization_code', 'refresh_token'],
    redirectUris: [51789, 51790, 51791].map(port => `http://127.0.0.1:${port}/callback`),
  }],
  tiers: { experiment: { tokensPerMinute: 200000, tokensPerMonth: 5000000 } },
  upstreams: [{ id: 'foundry', kind: 'foundry-emulator', baseUrl: foundryUrl, account: 'tangkraft-se', accountKey }],
  models: [{ id: 'chat-eu', family: 'gpt-5.1', kinds: ['chat'], protocols: ['openai.chat', 'openai.responses'], geography: ['SE'], attestation: 'declared', upstream: 'foundry', deployment: 'gpt-5.1' }],
  tierDefaults: { chat: 'chat-eu' },
  seedProjects: [{
    id: 'service-desk', displayName: 'Service desk', owner: anders, members: [sara, mikkel],
    apps: [{ id: 'assistant', displayName: 'Assistant', stage: 'dev' }, { id: 'paused', displayName: 'Paused probe', stage: 'dev' }],
  }],
  // The key is not in this document: it arrives as AIPLATFORM_TOOLGATE_KEY.
  toolCatalog: { url: toolgateUrl },
};
const toolgateConfig = {
  publicUrl: platformUrl,
  dataDir: join(work, 'toolgate'),
  serverName: 'tangkraft-tools',
  platformName: 'Tangkraft AI',
  claims: ['roles'],
  approvalTtl: 'PT15M',
  refreshSeconds: 60,
};

// ---- processes ------------------------------------------------------------------------------

const children = [];
function start(name, env) {
  const log = createWriteStream(join(work, `${name}.log`));
  const child = spawn('dotnet', [join(work, 'bin', name, dll[name])], {
    cwd: join(work, 'bin', name),
    env: { ...process.env, DOTNET_ENVIRONMENT: 'Development', ASPNETCORE_ENVIRONMENT: 'Development', Logging__LogLevel__Default: 'Warning', ...env },
    stdio: ['ignore', 'pipe', 'pipe'],
  });
  child.stdout.pipe(log);
  child.stderr.pipe(log);
  children.push(child);
  return child;
}
function stopAll() {
  for (const c of children) if (c.exitCode === null) c.kill('SIGTERM');
}
process.on('exit', stopAll);
process.on('SIGINT', () => { stopAll(); process.exit(130); });

async function healthy(url, name) {
  for (let i = 0; i < 120; i++) {
    try { if ((await fetch(url)).ok) return; } catch { /* not up yet */ }
    await new Promise((r) => setTimeout(r, 500));
  }
  throw new Error(`${name} did not become healthy at ${url}; see ${join(work, name + '.log')}`);
}

let exitCode = 1;
try {
  start('foundry', { ASPNETCORE_URLS: foundryUrl, FOUNDRY_EMULATOR_JSON: JSON.stringify(foundryConfig) });
  start('connectors', { ASPNETCORE_URLS: connectorsUrl, SAMPLE_CONNECTORS_STATE: join(work, 'connectors') });
  start('toolgate', { ASPNETCORE_URLS: toolgateUrl, TOOLGATE_JSON: JSON.stringify(toolgateConfig), TOOLGATE_PLATFORM_KEY: key });
  start('platform', { ASPNETCORE_URLS: platformUrl, AIP_EMULATOR_JSON: JSON.stringify(platformConfig), AIPLATFORM_TOOLGATE_KEY: key });
  await healthy(`${connectorsUrl}/healthz`, 'connectors');
  await healthy(`${foundryUrl}/healthz`, 'foundry');
  await healthy(`${toolgateUrl}/healthz`, 'toolgate');
  await healthy(`${platformUrl}/healthz`, 'platform');

  // ---- seed through the public origin: the two template connectors the runner copies -----------
  const discovery = await (await fetch(`${platformUrl}/.well-known/ai-platform`)).json();
  if (!discovery.toolCatalog) throw new Error('the platform does not advertise a tool catalog');
  const admin = await personToken(discovery, anders, true);
  for (const c of ['field-service', 'manuals']) {
    const r = await fetch(`${platformUrl}/api/v1/catalog/connectors/${c}`, {
      method: 'PUT',
      headers: { authorization: `Bearer ${admin}`, 'content-type': 'application/json' },
      body: JSON.stringify({
        displayName: c === 'manuals' ? 'Manuals' : 'Field service',
        source: { type: 'mcp', url: `${connectorsUrl}/${c}/mcp` },
        tools: { '*': { active: true, policy: 'direct' } },
        managedBy: 'conformance:seed',
      }),
    });
    if (r.status >= 300) throw new Error(`seed connector ${c}: ${r.status} ${await r.text()}`);
  }

  // C20: a key on a registration the platform has suspended.
  const auth = { authorization: `Bearer ${admin}`, 'content-type': 'application/json' };
  const paused = `${platformUrl}/api/v1/projects/service-desk/apps/paused/stages/dev`;
  const mint = await fetch(`${paused}/credentials`, { method: 'POST', headers: auth, body: JSON.stringify({ label: 'conformance-suspended' }) });
  if (mint.status !== 201) throw new Error(`mint the suspended probe key: ${mint.status} ${await mint.text()}`);
  const suspendedKey = (await mint.json()).key;
  const suspend = await fetch(`${paused}/suspend`, { method: 'POST', headers: auth, body: JSON.stringify({ reason: 'conformance C20' }) });
  if (suspend.status >= 300) throw new Error(`suspend the probe registration: ${suspend.status} ${await suspend.text()}`);
  process.env.CONFORMANCE_SUSPENDED_KEY = suspendedKey;

  const profile = {
    platform: platformUrl,
    demo: true,
    admin: anders,
    member: { username: sara, claim: { claim: 'roles', value: 'Tangkraft.Service' } },
    nonMember: mikkel,
    pickerPerson: nina,
    registration: { project: 'service-desk', app: 'assistant', stage: 'dev' },
    otherRegistration: null,
    connectors: ['field-service', 'manuals'],
    mainTool: 'get_machine',
    askTool: { connector: 'field-service', tool: 'create_service_order' },
    arguments: {
      'field-service': {
        list_installed_base: { limit: 5 },
        get_machine: { serial: 'TK-2231' },
        list_service_orders: { status: 'open' },
        create_service_order: { serial: 'TK-3107', summary: 'Conformance run: drum does not heat', priority: 'low' },
        list_spare_parts: { serial: 'TK-2231' },
      },
      manuals: { search_manuals: { query: 'bearing' }, get_manual_section: { manual: 's-400', section: '2' } },
    },
    suspendedKey: 'CONFORMANCE_SUSPENDED_KEY', // the runner reads the key from this environment variable
    requiredFeatures: ['claimMembers', 'askPolicy', 'accessRequests', 'activity', 'managedBy'],
    tokens: {},
  };
  const profilePath = join(work, 'profile.json');
  writeFileSync(profilePath, JSON.stringify(profile, null, 2));
  console.log(`platform ${platformUrl}  toolgate ${toolgateUrl}  connectors ${connectorsUrl}`);

  const runner = spawn(process.execPath, [join(toolgate, 'tests/conformance/run.mjs'), profilePath], { stdio: 'inherit' });
  exitCode = await new Promise((ok) => runner.on('exit', (code) => ok(code ?? 1)));
} catch (e) {
  console.error(e?.message ?? e);
  exitCode = 1;
} finally {
  stopAll();
  await new Promise((r) => setTimeout(r, 500));
  if (!keep && exitCode === 0) rmSync(work, { recursive: true, force: true });
  else console.log(`state and logs kept in ${work}`);
}
process.exit(exitCode);

/** Device code + the demo approval hook, as the runner itself does it (built-in sign-in only). */
async function personToken(discovery, username, adminScope) {
  const form = (o) => ({ method: 'POST', headers: { 'content-type': 'application/x-www-form-urlencoded' }, body: new URLSearchParams(o).toString() });
  const oidc = await (await fetch(`${discovery.auth.issuer.replace(/\/+$/, '')}/.well-known/openid-configuration`)).json();
  const scope = adminScope ? `${discovery.auth.scopes.develop} ${discovery.auth.scopes.admin}` : discovery.auth.scopes.develop;
  const client = discovery.auth.clientId;
  const code = await (await fetch(oidc.device_authorization_endpoint, form({ client_id: client, scope, resource: platformUrl }))).json();
  const approve = await fetch(`${platformUrl}/x/agentics/demo/device/approve`, {
    method: 'POST', headers: { 'content-type': 'application/json' }, body: JSON.stringify({ userCode: code.user_code, username }),
  });
  if (approve.status >= 300) throw new Error(`demo approve ${username}: ${approve.status}`);
  const t = await (await fetch(oidc.token_endpoint, form({
    grant_type: 'urn:ietf:params:oauth:grant-type:device_code', device_code: code.device_code, client_id: client, resource: platformUrl,
  }))).json();
  if (!t.access_token) throw new Error(`token for ${username}: ${JSON.stringify(t)}`);
  return t.access_token;
}
