// Sign-in: OAuth 2.0 authorization code with PKCE (RFC 7636) against the issuer the platform's
// discovery names. The token is the person's own and stays in this tab (sessionStorage). Every
// token request names the platform as the resource (RFC 8707), as spec §7 asks.
import type { Boot } from './config';

const TOKENS = 'home.tokens';
const PENDING = 'home.signin';

type Tokens = { accessToken: string; refreshToken?: string; expiresAt: number; scope?: string };
type Pending = { state: string; verifier: string; returnTo: string };

const redirectUri = () => `${window.location.origin}/callback`;

function b64url(bytes: Uint8Array): string {
  let s = '';
  for (const b of bytes) s += String.fromCharCode(b);
  return btoa(s).replace(/\+/g, '-').replace(/\//g, '_').replace(/=+$/, '');
}

function random(n = 32): string {
  return b64url(crypto.getRandomValues(new Uint8Array(n)));
}

async function challenge(verifier: string): Promise<string> {
  const digest = await crypto.subtle.digest('SHA-256', new TextEncoder().encode(verifier));
  return b64url(new Uint8Array(digest));
}

function read<T>(key: string): T | null {
  try {
    const raw = sessionStorage.getItem(key);
    return raw ? (JSON.parse(raw) as T) : null;
  } catch {
    return null;
  }
}

export function isSignedIn(): boolean {
  return read<Tokens>(TOKENS) !== null;
}

export function signOut(): void {
  sessionStorage.removeItem(TOKENS);
  sessionStorage.removeItem(PENDING);
}

/** Sends the browser to the issuer's sign-in page. */
export async function startSignIn(b: Boot): Promise<void> {
  const pending: Pending = { state: random(16), verifier: random(32), returnTo: window.location.hash || '#/' };
  sessionStorage.setItem(PENDING, JSON.stringify(pending));
  const q = new URLSearchParams({
    response_type: 'code',
    client_id: b.config.clientId,
    redirect_uri: redirectUri(),
    // A brokered platform's issuer is an Entra-style tenant: it gives a refresh token only for offline_access.
    scope: b.discovery.auth.brokered
      ? `${b.discovery.auth.scopes.develop} openid profile offline_access`
      : b.discovery.auth.scopes.develop ?? 'ai.develop',
    state: pending.state,
    code_challenge: await challenge(pending.verifier),
    code_challenge_method: 'S256',
    resource: b.discovery.platform.id,
  });
  window.location.assign(`${b.issuer.authorization_endpoint}?${q}`);
}

async function tokenRequest(b: Boot, form: Record<string, string>): Promise<Tokens> {
  const res = await fetch(b.issuer.token_endpoint, {
    method: 'POST',
    headers: { 'content-type': 'application/x-www-form-urlencoded', accept: 'application/json' },
    body: new URLSearchParams({ ...form, client_id: b.config.clientId, resource: b.discovery.platform.id }),
  });
  const body = (await res.json().catch(() => ({}))) as Record<string, unknown>;
  if (!res.ok || typeof body.access_token !== 'string') {
    throw new Error(String(body.error_description ?? body.error ?? `The token endpoint answered HTTP ${res.status}.`));
  }
  return {
    accessToken: body.access_token,
    refreshToken: typeof body.refresh_token === 'string' ? body.refresh_token : form.refresh_token,
    expiresAt: Date.now() + Number(body.expires_in ?? 3600) * 1000,
    scope: typeof body.scope === 'string' ? body.scope : undefined,
  };
}

/** On /callback: trades the code for tokens and goes back to where sign-in started. */
export async function completeSignIn(b: Boot): Promise<void> {
  const params = new URLSearchParams(window.location.search);
  const pending = read<Pending>(PENDING);
  sessionStorage.removeItem(PENDING);
  if (params.get('error')) throw new Error(params.get('error_description') ?? params.get('error') ?? 'Sign-in was cancelled.');
  if (!pending || params.get('state') !== pending.state) throw new Error('This sign-in answer does not belong to this tab. Sign in again.');
  const code = params.get('code');
  if (!code) throw new Error('The sign-in answer carried no code.');
  const tokens = await tokenRequest(b, { grant_type: 'authorization_code', code, redirect_uri: redirectUri(), code_verifier: pending.verifier });
  sessionStorage.setItem(TOKENS, JSON.stringify(tokens));
  window.history.replaceState(null, '', `/${pending.returnTo}`);
}

let refreshing: Promise<string | null> | null = null;

/** The access token, refreshed when it has under a minute left. Null means: sign in again. */
export async function accessToken(b: Boot): Promise<string | null> {
  const t = read<Tokens>(TOKENS);
  if (!t) return null;
  if (t.expiresAt - Date.now() > 60_000) return t.accessToken;
  if (!t.refreshToken) {
    signOut();
    return null;
  }
  refreshing ??= tokenRequest(b, { grant_type: 'refresh_token', refresh_token: t.refreshToken })
    .then((fresh) => {
      sessionStorage.setItem(TOKENS, JSON.stringify(fresh));
      return fresh.accessToken;
    })
    .catch(() => {
      // A failed refresh ends the session; the sign-in screen offers a fresh start (no loop).
      signOut();
      return null;
    })
    .finally(() => {
      refreshing = null;
    });
  return refreshing;
}
