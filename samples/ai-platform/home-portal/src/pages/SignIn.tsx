import { useEffect, useMemo, type CSSProperties } from 'react';
import type { Boot, Hero } from '../config';
import { startSignIn } from '../auth';
import { FictionalMarker } from '../ui';

// The signed-out front page: a full-bleed background (the theme's image, or a generated line field
// in the theme's colours), the wordmark, one headline and one button. Everything on it comes from
// the theme file's "hero" block; this file only decides the layout.

const HERO_COLORS: Record<string, string> = {
  background: '--hero-bg',
  text: '--hero-text',
  muted: '--hero-muted',
  eyebrow: '--hero-eyebrow',
  button: '--hero-button',
  onButton: '--hero-on-button',
  buttonHover: '--hero-button-hover',
  line: '--hero-line',
  lineAccent: '--hero-line-accent',
};

function fill(text: string | undefined, vars: Record<string, string>): string {
  return (text ?? '').replace(/\{(\w+)\}/g, (all, key: string) => vars[key] ?? all);
}

export function SignIn({ boot, note, marker }: { boot: Boot; note?: string; marker: string }) {
  const theme = boot.config.theme;
  const hero: Hero = theme.hero ?? {};
  const platform = boot.discovery.platform;
  const product = theme.product ?? 'Home';
  const vars = { product, platform: platform.name, wordmark: theme.wordmark ?? platform.name };

  const style = {} as Record<string, string>;
  for (const [key, value] of Object.entries(hero.colors ?? {})) if (HERO_COLORS[key] && typeof value === 'string') style[HERO_COLORS[key]] = value;

  useEffect(() => {
    document.title = `${vars.wordmark} ${product}`;
  }, [vars.wordmark, product]);

  const headline = fill(hero.headline || `${product}: your AI workspace`, vars).split('\n');
  const wordmarkImage = hero.wordmarkSvg ?? theme.wordmarkSvg;

  return (
    <div className="signin" style={style as CSSProperties}>
      {hero.background ? (
        <img className="signin-bg" src={hero.background} alt="" aria-hidden="true" />
      ) : hero.pattern !== 'none' ? (
        <Currents className="signin-bg" />
      ) : null}
      <div className="signin-panel">
        <div className="signin-brand">
          {wordmarkImage ? (
            <img className="signin-wordmark" src={wordmarkImage} alt={vars.wordmark} />
          ) : (
            <span className="signin-wordmark-text">{vars.wordmark}</span>
          )}
          <span className="signin-product">{product}</span>
        </div>

        <div className="signin-body">
          <p className="signin-eyebrow">{fill(hero.eyebrow || '{platform}', vars)}</p>
          <h1 className="signin-display">
            {headline.map((line, i) => (
              <span key={i}>
                {i > 0 && <br />}
                {line}
              </span>
            ))}
          </h1>
          <p className="signin-lead">
            {fill(hero.lead || `Your access on {platform}, your projects and your token usage, in one place.`, vars)}
          </p>
          {note && (
            <p className="signin-problem" role="alert">
              {note}
            </p>
          )}
          <button type="button" className="signin-button" data-action="sign-in" onClick={() => void startSignIn(boot)}>
            {fill(hero.button || 'Sign in', vars)}
          </button>
          {hero.note && <p className="signin-note">{fill(hero.note, vars)}</p>}
        </div>

        <div className="signin-foot">
          <FictionalMarker text={marker} />
          <span>
            {platform.name}
            {platform.operator ? ` · run by ${platform.operator}` : ''}
          </span>
        </div>
      </div>
    </div>
  );
}

// ---- The generated background: slow currents ------------------------------------------------------
// Horizontal lines that bend like water over a weed bed, calm on the left and livelier towards the
// right, faded in from the right. Drawn in --hero-line, with a few lines in --hero-line-accent.

const VIEW_W = 1400;
const VIEW_H = 900;
const STEP = 28;
const GAP = 24;
const ACCENT = new Set([9, 17, 22]);
const r = (v: number) => Math.round(v * 10) / 10;

function currentPath(i: number): string {
  const base = GAP / 2 + i * GAP;
  let d = '';
  for (let x = -STEP; x <= VIEW_W + STEP; x += STEP) {
    const t = x / VIEW_W;
    const lively = 0.15 + 0.85 * t * t;
    const y = base + lively * (26 * Math.sin(x / 190 + i * 0.33) + 9 * Math.sin(x / 61 + i * 0.91)) + 14 * Math.sin(i * 0.5 + t * 2.4) * t;
    d += `${x < 0 ? 'M' : 'L'}${r(x)} ${r(y)}`;
  }
  return d;
}

export function Currents({ className }: { className?: string }) {
  const lines = useMemo(() => Array.from({ length: Math.ceil(VIEW_H / GAP) + 1 }, (_, i) => ({ i, d: currentPath(i) })), []);
  return (
    <svg className={`currents ${className ?? ''}`} viewBox={`0 0 ${VIEW_W} ${VIEW_H}`} preserveAspectRatio="xMaxYMid slice" aria-hidden="true">
      <defs>
        <radialGradient id="currents-fade" cx="82%" cy="45%" r="72%">
          <stop offset="0" stopColor="#fff" stopOpacity="1" />
          <stop offset="0.5" stopColor="#fff" stopOpacity="0.5" />
          <stop offset="1" stopColor="#fff" stopOpacity="0" />
        </radialGradient>
        <mask id="currents-mask">
          <rect width={VIEW_W} height={VIEW_H} fill="url(#currents-fade)" />
        </mask>
      </defs>
      <g mask="url(#currents-mask)">
        {lines.map(({ i, d }) => (
          <path key={i} d={d} className={ACCENT.has(i) ? 'currents-line currents-accent' : 'currents-line'} style={{ animationDelay: `${i * 35}ms` }} />
        ))}
      </g>
    </svg>
  );
}
