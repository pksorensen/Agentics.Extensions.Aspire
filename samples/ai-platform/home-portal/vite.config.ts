import { defineConfig, type Connect, type Plugin } from 'vite';
import react from '@vitejs/plugin-react';
import { readFileSync } from 'node:fs';
import { dirname, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';

// Home is an ordinary consumer app on the platform. The AppHost's WithAIPlatform hands it the
// platform through plain environment variables (spec §15):
//   AI_PLATFORMURL, AI_PROJECT, AI_APP   where the platform is and which registration this is
//   AI_URI, AI_KEY                       the portal's own inference endpoint and developer key
// AI_KEY stays in this process. The browser gets /config.json (no key) and calls /ai/*, which this
// server forwards to AI_URI with the key added. People sign in themselves, in the browser.
const here = dirname(fileURLToPath(import.meta.url));
const env = process.env;
const trim = (s: string) => s.replace(/\/+$/, '');
const platformUrl = trim(env.AI_PLATFORMURL || 'http://localhost:7300');
const aiUri = trim(env.AI_URI || `${platformUrl}/openai/v1`);
const port = Number(env.PORT || 7373);

type Json = { [key: string]: unknown };

function merge(base: Json, over: Json): Json {
  const out: Json = { ...base };
  for (const [k, v] of Object.entries(over)) {
    const b = out[k];
    out[k] = v && typeof v === 'object' && !Array.isArray(v) && b && typeof b === 'object' && !Array.isArray(b)
      ? merge(b as Json, v as Json)
      : v;
  }
  return out;
}

// Images a theme may name, by path relative to its own file. The browser cannot read those paths,
// so they travel inlined in /config.json as data URIs. Only these keys are ever read from disk.
const IMAGE_TYPES: Record<string, string> = { svg: 'image/svg+xml', png: 'image/png', jpg: 'image/jpeg', jpeg: 'image/jpeg', webp: 'image/webp' };
const MAX_IMAGE_BYTES = 512 * 1024;

function inline(path: unknown, dir: string, what: string): string | undefined {
  if (typeof path !== 'string' || !path) return undefined;
  if (path.startsWith('data:image/')) return path;
  const type = IMAGE_TYPES[path.split('.').pop()?.toLowerCase() ?? ''];
  if (!type) {
    console.warn(`Theme ${what} ${path}: use .svg, .png, .jpg or .webp.`);
    return undefined;
  }
  try {
    const bytes = readFileSync(resolve(dir, path));
    if (bytes.length > MAX_IMAGE_BYTES) throw new Error(`${bytes.length} bytes, more than ${MAX_IMAGE_BYTES}`);
    return `data:${type};base64,${bytes.toString('base64')}`;
  } catch (error) {
    console.warn(`Theme ${what} ${path} could not be read: ${(error as Error).message}`);
    return undefined;
  }
}

/** One theme file, its image paths resolved against the file's own folder. */
function readTheme(file: string): Json {
  const t = JSON.parse(readFileSync(file, 'utf8')) as Json;
  const dir = dirname(resolve(file));
  if ('wordmarkSvg' in t) t.wordmarkSvg = inline(t.wordmarkSvg, dir, 'wordmarkSvg');
  const hero = t.hero && typeof t.hero === 'object' ? ({ ...(t.hero as Json) }) : undefined;
  if (hero) {
    for (const key of ['background', 'wordmarkSvg']) if (key in hero) hero[key] = inline(hero[key], dir, `hero.${key}`);
    t.hero = hero;
  }
  return t;
}

// The neutral theme, overlaid with HOME_PORTAL_THEME_FILE when it is set. Read per request, so a
// theme edit shows on the next reload.
function theme(): Json {
  const base = readTheme(resolve(here, 'theme.default.json'));
  const file = env.HOME_PORTAL_THEME_FILE;
  if (!file) return base;
  try {
    const over = readTheme(file);
    // The default's hero colours belong to the default palette. A theme that brings its own
    // palette but no hero colours gets hero colours derived from its tokens (signin.css) instead.
    const overHero = over.hero as Json | undefined;
    if (!overHero?.colors && base.hero) base.hero = { ...(base.hero as Json), colors: undefined };
    return merge(base, over);
  } catch (error) {
    console.warn(`HOME_PORTAL_THEME_FILE ${file} could not be read: ${(error as Error).message}`);
    return base;
  }
}

function send(res: Parameters<Connect.NextHandleFunction>[1], status: number, body: unknown) {
  res.statusCode = status;
  res.setHeader('content-type', 'application/json');
  res.setHeader('cache-control', 'no-store');
  res.end(JSON.stringify(body));
}

function runtime(): Plugin {
  const config: Connect.NextHandleFunction = (_req, res) =>
    send(res, 200, { platformUrl, project: env.AI_PROJECT || 'home', app: env.AI_APP || 'home', clientId: env.AIP_PORTAL_CLIENT_ID || 'aip-portal', theme: theme() });

  // Fallback for the issuer's OpenID metadata when the browser cannot read it cross-origin. The
  // issuer is taken from the platform's own discovery document, never from the request.
  const issuerMetadata: Connect.NextHandleFunction = async (_req, res) => {
    try {
      const discovery = (await (await fetch(`${platformUrl}/.well-known/ai-platform`)).json()) as { auth?: { issuer?: string } };
      const issuer = discovery.auth?.issuer;
      if (!issuer) return send(res, 502, { error: 'The platform discovery document names no issuer.' });
      const meta = await fetch(`${trim(issuer)}/.well-known/openid-configuration`);
      send(res, meta.status, await meta.json());
    } catch (error) {
      send(res, 502, { error: `The platform did not answer: ${(error as Error).message}` });
    }
  };

  const noKey: Connect.NextHandleFunction = (req, res, next) => {
    if (env.AI_KEY) return next();
    send(res, 503, { error: { message: 'Home has no key for its own registration yet (AI_KEY is not set).', type: 'server_error', code: 'not_registered' } });
    void req;
  };

  return {
    name: 'home-portal-runtime',
    configureServer(server) {
      server.middlewares.use('/config.json', config);
      server.middlewares.use('/issuer-metadata.json', issuerMetadata);
      server.middlewares.use('/ai', noKey);
    },
    configurePreviewServer(server) {
      server.middlewares.use('/config.json', config);
      server.middlewares.use('/issuer-metadata.json', issuerMetadata);
      server.middlewares.use('/ai', noKey);
    },
  };
}

const aiProxy = {
  '/ai': {
    target: aiUri,
    changeOrigin: true,
    rewrite: (path: string) => path.replace(/^\/ai/, ''),
    configure: (proxy: { on: (event: 'proxyReq', fn: (req: { setHeader: (k: string, v: string) => void; removeHeader: (k: string) => void }) => void) => void }) => {
      proxy.on('proxyReq', (req) => {
        // Whatever the browser sent, the platform sees only the portal's own key.
        for (const h of ['cookie', 'x-api-key', 'api-key']) req.removeHeader(h);
        req.setHeader('authorization', `Bearer ${env.AI_KEY ?? ''}`);
      });
    },
  },
};

export default defineConfig({
  plugins: [react(), runtime()],
  server: { port, strictPort: true, host: 'localhost', proxy: aiProxy },
  preview: { port, strictPort: true, host: 'localhost', proxy: aiProxy },
});
