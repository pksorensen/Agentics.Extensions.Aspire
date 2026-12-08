// The control-plane client (spec §8, §14). Every call carries the person's own bearer token and
// goes straight to the platform; errors are RFC 9457 problem+json (spec §5.5).
import { useCallback, useEffect, useState } from 'react';
import { accessToken, signOut } from './auth';
import type { Boot } from './config';

export type Me = {
  subject: string;
  issuer: string;
  name?: string;
  username?: string;
  kind: 'person' | 'pipeline';
  scopes: string[];
  projects: { id: string; displayName: string; membership: 'owner' | 'member' }[];
};

export type PlatformModel = {
  id: string;
  family: string;
  kinds: string[];
  protocols: string[];
  geography: string[];
  attestation: string;
  pins?: string[];
  deprecatedAfter?: string | null;
};

export type ProjectSummary = { id: string; displayName: string; tier: string };

export type Limits = { tokensPerMinute?: number; tokensPerMonth?: number };

export type Project = ProjectSummary & {
  policy: { limits: Limits; dataBoundary: string[]; attestationFloor?: string; approval?: Record<string, string> };
  roleMapping: Record<string, unknown>;
  members: { username: string; membership: string }[];
  apps: string[];
};

export type GrantRole = { model: string; geography: string[]; attestation: string; protocols: string[] };

export type Grant = {
  project: string;
  app: string;
  stage: string;
  status: 'active' | 'pending' | 'denied';
  approvalUrl: string | null;
  reasons: { code: string; message: string }[];
  roles: Record<string, GrantRole>;
  limits: Limits;
  suspended: boolean;
  inference?: Record<string, string>;
};

export type Credential = {
  id: string;
  holder: string;
  developer: string | null;
  label?: string;
  state: string;
  masked: string;
  createdAt: string;
  expiresAt: string | null;
  lastUsedAt?: string | null;
};

export type UsageRow = {
  project?: string;
  app?: string;
  stage?: string;
  developer?: string | null;
  platformModel?: string;
  day?: string;
  requests: number;
  inputTokens: number;
  outputTokens: number;
  cachedInputTokens?: number;
};

export type Usage = { from: string; to: string; groupBy: string[]; rows: UsageRow[]; next: string | null };

export class ApiError extends Error {
  constructor(
    readonly status: number,
    readonly title: string,
    readonly detail?: string,
    readonly code?: string,
    readonly login?: string,
  ) {
    super(detail ? `${title}: ${detail}` : title);
  }
}

/** Fired when the platform says the person must sign in again. App listens and shows sign-in. */
export const SIGNED_OUT = 'home:signed-out';

let boot: Boot | null = null;
export function setBoot(b: Boot): void {
  boot = b;
}

export async function l2<T>(path: string, init: { method?: string; body?: unknown } = {}): Promise<T> {
  if (!boot) throw new Error('Not booted.');
  const token = await accessToken(boot);
  if (!token) {
    window.dispatchEvent(new Event(SIGNED_OUT));
    throw new ApiError(401, 'Sign-in required', 'Your session has ended.');
  }
  const res = await fetch(`${boot.discovery.controlPlane.url}${path}`, {
    method: init.method ?? 'GET',
    headers: {
      authorization: `Bearer ${token}`,
      accept: 'application/json, application/problem+json',
      ...(init.body !== undefined ? { 'content-type': 'application/json' } : {}),
    },
    body: init.body !== undefined ? JSON.stringify(init.body) : undefined,
  });
  if (res.status === 204) return undefined as T;
  const body = (await res.json().catch(() => null)) as Record<string, unknown> | null;
  if (!res.ok) {
    const problem = body ?? {};
    const error = new ApiError(
      res.status,
      String(problem.title ?? `HTTP ${res.status}`),
      problem.detail ? String(problem.detail) : undefined,
      problem.code ? String(problem.code) : undefined,
      problem.login ? String(problem.login) : undefined,
    );
    if (res.status === 401) {
      signOut();
      window.dispatchEvent(new Event(SIGNED_OUT));
    }
    throw error;
  }
  return body as T;
}

export const api = {
  me: () => l2<Me>('/me'),
  models: () => l2<{ etag?: string; models: PlatformModel[] }>('/models'),
  projects: () => l2<{ projects: ProjectSummary[] }>('/projects'),
  project: (p: string) => l2<Project>(`/projects/${encodeURIComponent(p)}`),
  grant: (p: string, a: string, s = 'dev') => l2<Grant>(`/projects/${encodeURIComponent(p)}/apps/${encodeURIComponent(a)}/stages/${s}`),
  credentials: (p: string, a: string, s = 'dev') =>
    l2<{ credentials: Credential[] }>(`/projects/${encodeURIComponent(p)}/apps/${encodeURIComponent(a)}/stages/${s}/credentials`),
  usage: (q: Record<string, string>) => l2<Usage>(`/usage?${new URLSearchParams(q)}`),
  createProject: (id: string, displayName: string, tier: string) => l2<Project>('/projects', { method: 'POST', body: { id, displayName, tier } }),
  putApp: (p: string, a: string, displayName: string) =>
    l2<unknown>(`/projects/${encodeURIComponent(p)}/apps/${encodeURIComponent(a)}`, { method: 'PUT', body: { displayName, source: { component: a } } }),
  putStage: (p: string, a: string, s: string, request: unknown) =>
    l2<Grant>(`/projects/${encodeURIComponent(p)}/apps/${encodeURIComponent(a)}/stages/${s}`, { method: 'PUT', body: request }),
};

/** The first day of the current month in UTC, as a date. */
export function monthStart(): string {
  const d = new Date();
  return `${d.getUTCFullYear()}-${String(d.getUTCMonth() + 1).padStart(2, '0')}-01`;
}

export type Load<T> =
  | { state: 'loading'; reload: () => void }
  | { state: 'error'; error: string; problem?: ApiError; reload: () => void }
  | { state: 'ok'; data: T; reload: () => void };

/** Runs one async load and re-runs it when `key` changes or reload() is called. */
export function useLoad<T>(key: string, run: () => Promise<T>): Load<T> {
  const [n, setN] = useState(0);
  const reload = useCallback(() => setN((x) => x + 1), []);
  const [load, setLoad] = useState<Load<T>>({ state: 'loading', reload });
  useEffect(() => {
    let live = true;
    setLoad({ state: 'loading', reload });
    run().then(
      (data) => live && setLoad({ state: 'ok', data, reload }),
      (e: unknown) => live && setLoad({ state: 'error', error: e instanceof Error ? e.message : String(e), problem: e instanceof ApiError ? e : undefined, reload }),
    );
    return () => {
      live = false;
    };
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [key, n]);
  return load;
}

/** A project with its apps' dev grants. One failing grant does not hide the project. */
export type ProjectView = { project: Project; grants: { app: string; grant: Grant | null; error?: string }[] };

export async function loadProjectView(id: string): Promise<ProjectView> {
  const project = await api.project(id);
  const grants = await Promise.all(
    project.apps.map(async (app) => {
      try {
        return { app, grant: await api.grant(id, app) };
      } catch (e) {
        return { app, grant: null, error: e instanceof ApiError && e.status === 404 ? 'No dev registration yet.' : e instanceof Error ? e.message : String(e) };
      }
    }),
  );
  return { project, grants };
}

/** Usage for every project the person belongs to, grouped as asked. */
export async function loadUsage(projects: string[], groupBy: string): Promise<{ project: string; rows: UsageRow[]; error?: string }[]> {
  return Promise.all(
    projects.map(async (project) => {
      try {
        const u = await api.usage({ project, from: monthStart(), groupBy });
        return { project, rows: u.rows };
      } catch (e) {
        return { project, rows: [], error: e instanceof Error ? e.message : String(e) };
      }
    }),
  );
}
