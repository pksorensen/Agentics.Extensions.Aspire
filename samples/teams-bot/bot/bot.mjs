// Tangkraft Helper — the Teams emulator's sample bot. Plain Node (20+), no dependencies, so
// every request it makes is visible here: the same Bot Framework REST calls an SDK would make.
//
//   POST /api/messages   activities from Teams (or the emulator), Bearer JWT checked
//
// Environment (set by WithTeamsBot under RunAsEmulator):
//   PORT                       where to listen
//   TEAMS_BOT_APP_ID           the audience of the JWT on each activity
//   TEAMS_BOT_OPENID_METADATA  where the signing keys are published
//   TEAMS_BOT_TOKEN_ISSUER     the issuer to expect
//   TEAMS_BOT_TOKEN_ENDPOINT   where to get a token for calling the connector
//   TEAMS_SERVICE_URL          the connector, for proactive messages
import http from 'node:http';
import crypto from 'node:crypto';

const port = Number(process.env.PORT || 3978);
const appId = process.env.TEAMS_BOT_APP_ID;
const metadataUrl = process.env.TEAMS_BOT_OPENID_METADATA;
const issuer = process.env.TEAMS_BOT_TOKEN_ISSUER;
const tokenEndpoint = process.env.TEAMS_BOT_TOKEN_ENDPOINT;
const appPassword = process.env.TEAMS_BOT_APP_PASSWORD || '';
const log = (...a) => console.log(new Date().toISOString(), ...a);
const sleep = ms => new Promise(r => setTimeout(r, ms));

// ------------------------------------------------------------------ inbound auth
let keys = null, keysAt = 0;
async function signingKeys() {
  if (keys && Date.now() - keysAt < 60 * 60 * 1000) return keys;
  const metadata = await (await fetch(metadataUrl)).json();
  keys = (await (await fetch(metadata.jwks_uri)).json()).keys;
  keysAt = Date.now();
  return keys;
}

/** Verifies the channel's JWT: RS256, a published key endorsed for the channel, issuer, audience, expiry. */
async function verify(req, activity) {
  if (!metadataUrl) return true; // no metadata configured: nothing to check against
  const m = /^Bearer (.+)$/.exec(req.headers.authorization || '');
  if (!m) return false;
  const [h, p, s] = m[1].split('.');
  const header = JSON.parse(Buffer.from(h, 'base64url'));
  const claims = JSON.parse(Buffer.from(p, 'base64url'));
  let jwk = (await signingKeys()).find(k => k.kid === header.kid);
  if (!jwk) { keys = null; jwk = (await signingKeys()).find(k => k.kid === header.kid); } // keys rotate on restart
  if (!jwk || header.alg !== 'RS256') return false;
  if (jwk.endorsements && !jwk.endorsements.includes(activity.channelId)) return false;
  const key = crypto.createPublicKey({ key: jwk, format: 'jwk' });
  const ok = crypto.verify('RSA-SHA256', Buffer.from(`${h}.${p}`), key, Buffer.from(s, 'base64url'));
  const now = Date.now() / 1000;
  return ok && claims.iss === issuer && claims.aud === appId && claims.exp > now - 300
    && (!claims.serviceurl || claims.serviceurl === activity.serviceUrl);
}

// ------------------------------------------------------------------ outbound: the connector
let token = null, tokenExp = 0;
async function connectorToken() {
  if (!tokenEndpoint) return null;
  if (token && Date.now() < tokenExp - 60_000) return token;
  const res = await fetch(tokenEndpoint, {
    method: 'POST',
    headers: { 'content-type': 'application/x-www-form-urlencoded' },
    body: new URLSearchParams({ grant_type: 'client_credentials', client_id: appId, client_secret: appPassword, scope: 'https://api.botframework.com/.default' }),
  });
  const body = await res.json();
  token = body.access_token; tokenExp = Date.now() + body.expires_in * 1000;
  return token;
}

async function connector(serviceUrl, method, path, body) {
  const res = await fetch(new URL(path.replace(/^\//, ''), serviceUrl.endsWith('/') ? serviceUrl : serviceUrl + '/'), {
    method,
    headers: { 'content-type': 'application/json', authorization: `Bearer ${await connectorToken()}` },
    body: body ? JSON.stringify(body) : undefined,
  });
  const text = await res.text();
  if (!res.ok && res.status !== 202) throw new Error(`${method} ${path}: ${res.status} ${text}`);
  return text ? JSON.parse(text) : {};
}

const reply = (activity, body) => connector(activity.serviceUrl, 'POST',
  `v3/conversations/${encodeURIComponent(activity.conversation.id)}/activities`,
  { type: 'message', from: activity.recipient, recipient: activity.from, conversation: activity.conversation, replyToId: activity.id, ...body });

// ------------------------------------------------------------------ streaming (Teams REST protocol)
/** Opens a stream with an informative update, streams cumulative text, then closes it. */
async function streamAnswer(activity, informative, text) {
  const conv = `v3/conversations/${encodeURIComponent(activity.conversation.id)}/activities`;
  const base = { from: activity.recipient, recipient: activity.from, conversation: activity.conversation, replyToId: activity.id };
  let seq = 1;
  const open = await connector(activity.serviceUrl, 'POST', conv,
    { ...base, type: 'typing', text: informative, entities: [{ type: 'streaminfo', streamType: 'informative', streamSequence: seq }] });
  const streamId = open.id;
  await sleep(900);
  // Send whole words, the accumulated text each time, as the protocol requires.
  const words = text.split(/(?<=\s)/);
  let sent = '';
  for (let i = 0; i < words.length; i++) {
    sent += words[i];
    if (i % 3 === 2 || i === words.length - 1) {
      await connector(activity.serviceUrl, 'POST', conv,
        { ...base, type: 'typing', text: sent, entities: [{ type: 'streaminfo', streamId, streamType: 'streaming', streamSequence: ++seq }] });
      await sleep(120);
    }
  }
  await connector(activity.serviceUrl, 'POST', conv,
    { ...base, type: 'message', text, textFormat: 'markdown', entities: [{ type: 'streaminfo', streamId, streamType: 'final' }] });
}

// ------------------------------------------------------------------ the bot
const statusCard = (name, chosen) => ({
  $schema: 'http://adaptivecards.io/schemas/adaptive-card.json',
  type: 'AdaptiveCard', version: '1.5',
  body: [
    { type: 'TextBlock', text: 'Line 3 — shift status', weight: 'Bolder', size: 'Medium' },
    { type: 'TextBlock', text: `Prepared for ${name}. Every figure here is invented.`, isSubtle: true, wrap: true, spacing: 'None' },
    { type: 'FactSet', facts: [
      { title: 'Output', value: '1 240 units (target 1 200)' },
      { title: 'Downtime', value: '18 min, filler jam at 10:42' },
      { title: 'Next service', value: 'Thursday 06:00' },
    ] },
    ...(chosen ? [{ type: 'TextBlock', text: `✔ ${chosen}`, color: 'Good', weight: 'Bolder', wrap: true }] : [
      { type: 'Input.ChoiceSet', id: 'action', style: 'expanded', value: 'ack', choices: [
        { title: 'Acknowledge', value: 'ack' },
        { title: 'Ask maintenance to look at the filler', value: 'maintenance' },
      ] },
    ]),
  ],
  actions: chosen ? [] : [
    { type: 'Action.Submit', title: 'Send (Action.Submit)', data: { kind: 'status' } },
    { type: 'Action.Execute', title: 'Update card (Action.Execute)', verb: 'refresh', data: { kind: 'status' } },
  ],
});

const help = name => `Hi ${name.split(' ')[0]} 👋 I'm **Tangkraft Helper**, the sample bot of the Teams emulator.

- Write anything and I answer in **streamed** Markdown.
- \`card\` sends an **Adaptive Card**.
- \`notify me\` sends a **proactive** message a few seconds later.`;

async function onMessage(activity) {
  const name = activity.from?.name || 'there';
  if (activity.value) {
    const choice = activity.value.action === 'maintenance' ? 'Maintenance has been asked to look at the filler.' : 'Acknowledged.';
    return reply(activity, { text: `Got the card back from you: **${choice}** (\`${JSON.stringify(activity.value)}\`)`, textFormat: 'markdown' });
  }
  const text = (activity.text || '').trim();
  const lower = text.toLowerCase();
  if (lower === 'help') return reply(activity, { text: help(name), textFormat: 'markdown' });
  if (lower === 'card') {
    await connector(activity.serviceUrl, 'POST', `v3/conversations/${encodeURIComponent(activity.conversation.id)}/activities`,
      { type: 'typing', from: activity.recipient, conversation: activity.conversation });
    await sleep(600);
    return reply(activity, { attachments: [{ contentType: 'application/vnd.microsoft.card.adaptive', content: statusCard(name) }] });
  }
  if (lower === 'notify me') {
    await reply(activity, { text: 'OK — I will write to you on my own in a few seconds.' });
    setTimeout(() => proactive(activity).catch(e => log('proactive failed:', e.message)), 3000);
    return;
  }
  const answer = `## You wrote\n\n> ${text.replace(/\n/g, '\n> ')}\n\nThis answer was **streamed**: one informative update, then the accumulated text every few words, then a final message — the same requests Teams accepts.\n\n| | |\n|---|---|\n| Characters | ${text.length} |\n| Words | ${text.split(/\s+/).filter(Boolean).length} |\n\nTry \`card\` or \`notify me\` next.`;
  await streamAnswer(activity, 'Reading your message…', answer);
}

/** POST /v3/conversations — what a notification sender does: no inbound activity to reply to. */
async function proactive(activity) {
  const serviceUrl = process.env.TEAMS_SERVICE_URL || activity.serviceUrl;
  const created = await connector(serviceUrl, 'POST', 'v3/conversations', {
    bot: { id: `28:${appId}` },
    members: [{ id: activity.from.id, aadObjectId: activity.from.aadObjectId }],
    channelData: { tenant: { id: activity.conversation.tenantId } },
    isGroup: false,
  });
  await connector(serviceUrl, 'POST', `v3/conversations/${encodeURIComponent(created.id)}/activities`, {
    type: 'message', textFormat: 'markdown',
    text: `🔔 **Notification** — this message was sent proactively (\`POST /v3/conversations\`), not as a reply.`,
  });
}

async function onInvoke(activity) {
  if (activity.name === 'adaptiveCard/action') {
    const data = activity.value?.action?.data || {};
    const chosen = data.action === 'maintenance' ? 'Maintenance asked (card updated by Action.Execute)' : 'Acknowledged (card updated by Action.Execute)';
    return { statusCode: 200, type: 'application/vnd.microsoft.card.adaptive', value: statusCard(activity.from?.name || '', chosen) };
  }
  return { statusCode: 200 };
}

async function handle(activity) {
  if (activity.type === 'message') return onMessage(activity);
  if (activity.type === 'conversationUpdate' && (activity.membersAdded || []).some(m => m.id === activity.recipient.id))
    return reply(activity, { text: help(activity.from?.name || 'there'), textFormat: 'markdown' });
}

http.createServer(async (req, res) => {
  if (req.method === 'GET' && req.url === '/healthz') { res.end('ok'); return; }
  if (req.method !== 'POST' || !req.url.startsWith('/api/messages')) { res.writeHead(404).end(); return; }
  let raw = '';
  for await (const chunk of req) raw += chunk;
  let activity;
  try { activity = JSON.parse(raw); } catch { res.writeHead(400).end(); return; }
  try {
    if (!(await verify(req, activity))) { log('rejected an activity with a bad token'); res.writeHead(401).end(); return; }
  } catch (e) { log('token check failed:', e.message); res.writeHead(401).end(); return; }
  log(`${activity.type}${activity.name ? '/' + activity.name : ''} from ${activity.from?.name ?? '?'}: ${activity.text ?? ''}`);
  if (activity.type === 'invoke') {
    const body = await onInvoke(activity);
    res.writeHead(200, { 'content-type': 'application/json' }).end(JSON.stringify(body));
    return;
  }
  // Answer the POST at once and do the work after; a streamed answer may take a while.
  res.writeHead(200).end();
  handle(activity).catch(e => log('turn failed:', e.message));
}).listen(port, () => log(`Tangkraft Helper listening on :${port}/api/messages (bot ${appId ?? 'without app id'})`));
