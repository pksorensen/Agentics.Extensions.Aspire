import { useState, type ReactNode } from 'react';
import type { Grant, Load } from './api';
import { initials } from './format';

export function PageHead({ eyebrow, title, lead, actions }: { eyebrow: string; title: string; lead?: ReactNode; actions?: ReactNode }) {
  return (
    <header className="page-head">
      <div>
        <p className="eyebrow">{eyebrow}</p>
        <h1 className="display">{title}</h1>
        {lead && <p className="lead">{lead}</p>}
      </div>
      {actions && <div className="page-actions">{actions}</div>}
    </header>
  );
}

export function Card({ title, meta, children, className = '', ...rest }: { title?: ReactNode; meta?: ReactNode; children: ReactNode; className?: string; [data: `data-${string}`]: string }) {
  return (
    <section className={`card ${className}`} {...rest}>
      {(title || meta) && (
        <div className="card-head">
          {title && <h2 className="card-title">{title}</h2>}
          {meta && <div className="card-meta">{meta}</div>}
        </div>
      )}
      {children}
    </section>
  );
}

/** One load's three states. A problem from the platform shows its title, detail and login hint. */
export function Loaded<T>({ load, children, lines = 3 }: { load: Load<T>; children: (data: T) => ReactNode; lines?: number }) {
  if (load.state === 'loading')
    return (
      <div className="skeleton" aria-busy="true" aria-label="Loading">
        {Array.from({ length: lines }, (_, i) => (
          <span key={i} style={{ width: `${92 - i * 17}%` }} />
        ))}
      </div>
    );
  if (load.state === 'error') return <Problem message={load.error} login={load.problem?.login} onRetry={load.reload} />;
  return <>{children(load.data)}</>;
}

export function Problem({ message, login, onRetry }: { message: string; login?: string; onRetry?: () => void }) {
  return (
    <div className="problem" role="status">
      <p>{message}</p>
      {login && <CopyBlock label="Sign in from a terminal" text={login} />}
      {onRetry && (
        <button type="button" className="link-button" onClick={onRetry}>
          Try again
        </button>
      )}
    </div>
  );
}

export function Empty({ title, children }: { title: string; children?: ReactNode }) {
  return (
    <div className="empty">
      <p className="empty-title">{title}</p>
      {children && <div className="empty-body">{children}</div>}
    </div>
  );
}

const TONE: Record<string, string> = {
  active: 'ok',
  live: 'ok',
  owner: 'primary',
  member: 'plain',
  pending: 'warn',
  denied: 'alert',
  suspended: 'alert',
  revoked: 'plain',
  expired: 'plain',
  develop: 'primary',
  admin: 'warn',
  deploy: 'plain',
};

export function Tag({ children, tone }: { children: string; tone?: string }) {
  return <span className={`tag tag-${tone ?? TONE[children] ?? 'plain'}`}>{children}</span>;
}

/** A grant's status, with "suspended" winning over "active" (the kill switch). */
export function GrantStatus({ grant }: { grant: Grant }) {
  const status = grant.suspended ? 'suspended' : grant.status;
  return (
    <span data-grant-status={status}>
      <Tag>{status}</Tag>
    </span>
  );
}

export function Avatar({ name }: { name: string }) {
  return (
    <span className="avatar" aria-hidden="true">
      {initials(name)}
    </span>
  );
}

export function Stat({ label, value, note }: { label: string; value: ReactNode; note?: ReactNode }) {
  return (
    <div className="stat">
      <span className="stat-label">{label}</span>
      <span className="stat-value">{value}</span>
      {note && <span className="stat-note">{note}</span>}
    </div>
  );
}

/** A horizontal bar for a share of a total; the number is always printed beside it. */
export function Bar({ value, max }: { value: number; max: number }) {
  const w = max > 0 ? Math.max(2, Math.round((value / max) * 100)) : 0;
  return (
    <span className="bar" aria-hidden="true">
      <span style={{ width: `${w}%` }} />
    </span>
  );
}

function copyText(text: string): Promise<void> {
  if (navigator.clipboard && window.isSecureContext) return navigator.clipboard.writeText(text);
  const area = document.createElement('textarea');
  area.value = text;
  area.style.position = 'fixed';
  area.style.opacity = '0';
  document.body.appendChild(area);
  area.select();
  document.execCommand('copy');
  area.remove();
  return Promise.resolve();
}

/** A command with a copy button. */
export function CopyBlock({ label, text }: { label?: ReactNode; text: string }) {
  const [copied, setCopied] = useState(false);
  const copy = () =>
    copyText(text).then(() => {
      setCopied(true);
      window.setTimeout(() => setCopied(false), 1600);
    });
  return (
    <div className="copy">
      {label && <span className="copy-label">{label}</span>}
      <div className="copy-row">
        <code className="copy-text">{text}</code>
        <button type="button" className="copy-btn" onClick={copy}>
          {copied ? 'Copied' : 'Copy'}
        </button>
      </div>
    </div>
  );
}

export function FictionalMarker({ text }: { text: string }) {
  return (
    <span className="fictional" title="Every person, project, key and token figure here is invented for the demo.">
      <span className="fictional-dot" aria-hidden="true" />
      {text}
    </span>
  );
}

export function Geo({ list }: { list: string[] }) {
  return <span className="geo">{list.join(', ')}</span>;
}
