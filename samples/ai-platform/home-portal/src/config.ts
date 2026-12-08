// Boot: the runtime configuration from the dev server, the theme, and the platform's discovery
// document (spec §6), checked the way every client of the protocol checks it.

export type Theme = {
  name?: string;
  wordmark?: string;
  product?: string;
  marker?: string;
  colors?: Record<string, string>;
  font?: { ui?: string; code?: string };
  shape?: { radius?: string };
  /** The wordmark as an image for the sidebar, on colors.primaryDark (a path in the theme file, a data URI here). */
  wordmarkSvg?: string;
  /** Example name shown in "Start a project" (the id placeholder is made from it). */
  newProject?: { placeholder?: string };
  /** The signed-out front page. */
  hero?: Hero;
};

/**
 * The signed-out front page. Text may use {product}, {platform} and {wordmark}; a line break in
 * the headline is kept. The background is an image when one is set, else the generated pattern.
 */
export type Hero = {
  eyebrow?: string;
  headline?: string;
  lead?: string;
  button?: string;
  note?: string;
  /** An image covering the page, anchored right (a path in the theme file, a data URI here). */
  background?: string;
  /** The generated background when there is no image: "currents" or "none". */
  pattern?: string;
  /** The wordmark on the hero, when it needs another colour than the sidebar's. */
  wordmarkSvg?: string;
  /** background, text, muted, eyebrow, button, onButton, buttonHover, line, lineAccent. */
  colors?: Record<string, string>;
};

export type RuntimeConfig = { platformUrl: string; project: string; app: string; clientId: string; theme: Theme };

export type Discovery = {
  contract: string;
  conformance?: string;
  platform: { id: string; name: string; operator?: string; instance?: string; portal?: string };
  auth: { issuer: string; brokered: boolean; clientId: string; audience: string; resource?: string; scopes: Record<string, string>; cli?: { name?: string; login?: string } };
  controlPlane: { url: string; selfServiceProjects?: boolean; stages?: Record<string, { developerKeys?: boolean; developerKeyTtl?: string; approval?: string }> };
  inference: { openai?: { baseUrl: string } | null; anthropic?: { baseUrl: string } | null };
  models?: { catalog?: string; wellKnownRoles?: string[]; protocols?: string[] };
  dataBoundary?: { max?: string[]; dataPlane?: string[] };
};

export type IssuerMetadata = { issuer: string; authorization_endpoint: string; token_endpoint: string };

export type Boot = { config: RuntimeConfig; discovery: Discovery; issuer: IssuerMetadata };

/** Lower-case scheme and host, default port dropped, no path. */
export function canonicalOrigin(url: string): string {
  const u = new URL(url);
  return u.origin.toLowerCase();
}

const kebab = (s: string) => s.replace(/[A-Z]/g, (c) => `-${c.toLowerCase()}`);

/** Every colour becomes --color-<name>; the font stacks and the radius have their own variables. */
export function applyTheme(theme: Theme): void {
  const root = document.documentElement.style;
  for (const [k, v] of Object.entries(theme.colors ?? {})) if (typeof v === 'string') root.setProperty(`--color-${kebab(k)}`, v);
  if (theme.font?.ui) root.setProperty('--font-ui', theme.font.ui);
  if (theme.font?.code) root.setProperty('--font-code', theme.font.code);
  if (theme.shape?.radius) root.setProperty('--radius', theme.shape.radius);
}

async function json<T>(url: string, what: string): Promise<T> {
  let res: Response;
  try {
    res = await fetch(url, { headers: { accept: 'application/json' } });
  } catch {
    throw new Error(`${what} did not answer (${url}).`);
  }
  if (!res.ok) throw new Error(`${what} answered HTTP ${res.status} (${url}).`);
  return (await res.json()) as T;
}

export function checkDiscovery(d: Discovery, fetchedFrom: string): void {
  const origin = canonicalOrigin(fetchedFrom);
  const major = /^ai-platform\/(\d+)/.exec(d.contract ?? '')?.[1];
  if (major !== '1') throw new Error(`The platform speaks ${d.contract ?? 'an unknown contract'}; Home understands ai-platform/1.`);
  if (d.platform?.id !== origin) throw new Error(`The platform calls itself ${d.platform?.id}, but it was fetched from ${origin}.`);
  for (const [name, url] of [['controlPlane.url', d.controlPlane?.url], ['inference.openai', d.inference?.openai?.baseUrl]] as const)
    if (url && canonicalOrigin(url) !== origin) throw new Error(`${name} (${url}) is not on the platform's own origin.`);
}

export async function boot(): Promise<Boot> {
  const config = await json<RuntimeConfig>('/config.json', 'The portal\'s own server');
  applyTheme(config.theme ?? {});
  const base = config.platformUrl.replace(/\/+$/, '');
  const discovery = await json<Discovery>(`${base}/.well-known/ai-platform`, 'The AI platform');
  checkDiscovery(discovery, base);
  if (discovery.auth.brokered) throw new Error('This platform brokers sign-in. Home signs people in directly with the issuer only.');
  // spec §6.4 rule 4: with brokered false, the endpoints come from the issuer's own metadata.
  const issuerUrl = `${discovery.auth.issuer.replace(/\/+$/, '')}/.well-known/openid-configuration`;
  let issuer: IssuerMetadata;
  try {
    issuer = await json<IssuerMetadata>(issuerUrl, 'The identity provider');
  } catch {
    // Not every issuer allows a cross-origin read of its metadata; the portal's server can.
    issuer = await json<IssuerMetadata>('/issuer-metadata.json', 'The identity provider (through the portal)');
  }
  if (issuer.issuer !== discovery.auth.issuer) throw new Error(`The identity provider calls itself ${issuer.issuer}, not ${discovery.auth.issuer}.`);
  return { config, discovery, issuer };
}
