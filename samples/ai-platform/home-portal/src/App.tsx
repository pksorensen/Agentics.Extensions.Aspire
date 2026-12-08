import { useCallback, useEffect, useState, type ReactNode } from 'react';
import { api, SIGNED_OUT, setBoot, type Me } from './api';
import { completeSignIn, isSignedIn, signOut, startSignIn } from './auth';
import { boot as runBoot, type Boot } from './config';
import { useRoute, type Route } from './router';
import { Avatar, FictionalMarker, Problem } from './ui';
import { Overview } from './pages/Overview';
import { Access } from './pages/Access';
import { Projects, ProjectPage } from './pages/Projects';
import { UsagePage } from './pages/Usage';
import { NewProject } from './pages/NewProject';

type State =
  | { s: 'loading' }
  | { s: 'error'; message: string; login?: string }
  | { s: 'signed-out'; boot: Boot; note?: string }
  | { s: 'ready'; boot: Boot; me: Me };

export function App() {
  const [state, setState] = useState<State>({ s: 'loading' });

  const start = useCallback(async () => {
    setState({ s: 'loading' });
    let b: Boot;
    try {
      b = await runBoot();
      setBoot(b);
    } catch (e) {
      setState({ s: 'error', message: e instanceof Error ? e.message : String(e) });
      return;
    }
    if (window.location.pathname === '/callback') {
      try {
        await completeSignIn(b);
      } catch (e) {
        window.history.replaceState(null, '', '/');
        setState({ s: 'signed-out', boot: b, note: e instanceof Error ? e.message : String(e) });
        return;
      }
    }
    if (!isSignedIn()) {
      setState({ s: 'signed-out', boot: b });
      return;
    }
    try {
      setState({ s: 'ready', boot: b, me: await api.me() });
    } catch (e) {
      if (!isSignedIn()) setState({ s: 'signed-out', boot: b, note: 'Your session has ended. Sign in again.' });
      else setState({ s: 'error', message: e instanceof Error ? e.message : String(e) });
    }
  }, []);

  useEffect(() => {
    void start();
  }, [start]);

  useEffect(() => {
    const onOut = () => setState((st) => (st.s === 'ready' ? { s: 'signed-out', boot: st.boot, note: 'Your session has ended. Sign in again.' } : st));
    window.addEventListener(SIGNED_OUT, onOut);
    return () => window.removeEventListener(SIGNED_OUT, onOut);
  }, []);

  if (state.s === 'loading') return <div className="splash" aria-busy="true" />;
  if (state.s === 'error')
    return (
      <Gate title="Home cannot reach the platform" marker="Fictional demo">
        <Problem message={state.message} login={state.login} onRetry={() => void start()} />
      </Gate>
    );
  const theme = state.boot.config.theme;
  const marker = markerText(theme.marker);
  if (state.s === 'signed-out')
    return (
      <Gate title={`Sign in to ${theme.product ?? 'Home'}`} marker={marker} wordmark={theme.wordmark}>
        <p className="lead">
          {theme.product ?? 'Home'} shows your access on <strong>{state.boot.discovery.platform.name}</strong>, your projects and your token
          usage, and lets you start a project.
        </p>
        {state.note && <p className="note">{state.note}</p>}
        <button type="button" className="button primary" data-action="sign-in" onClick={() => void startSignIn(state.boot)}>
          Sign in
        </button>
      </Gate>
    );
  return (
    <Shell
      boot={state.boot}
      me={state.me}
      marker={marker}
      onSignOut={() => {
        signOut();
        setState({ s: 'signed-out', boot: state.boot });
      }}
    />
  );
}

function markerText(text: string | undefined): string {
  if (!text) return 'Fictional demo';
  return /fictional demo/i.test(text) ? text : `Fictional demo · ${text}`;
}

function Gate({ title, marker, wordmark, children }: { title: string; marker: string; wordmark?: string; children: ReactNode }) {
  return (
    <div className="gate">
      <div className="gate-card">
        {wordmark && <span className="wordmark-name">{wordmark}</span>}
        <h1 className="display">{title}</h1>
        {children}
      </div>
      <footer className="footer">
        <FictionalMarker text={marker} />
      </footer>
    </div>
  );
}

const NAV: { href: string; label: string; match: Route['name'][]; icon: string }[] = [
  { href: '#/', label: 'Overview', match: ['overview'], icon: 'M3 11.5 12 4l9 7.5M5.5 9.5V20h13V9.5' },
  { href: '#/access', label: 'My access', match: ['access'], icon: 'M8 16a4 4 0 1 1 0-8 4 4 0 0 1 0 8ZM12 12h9M17 12v3.5M20 12v2.5' },
  { href: '#/projects', label: 'Projects', match: ['projects', 'project', 'new'], icon: 'M4 6.5h6l2 2h8V19H4ZM4 10.5h16' },
  { href: '#/usage', label: 'Usage', match: ['usage'], icon: 'M4 20V10M10 20V4M16 20v-7M22 20H2' },
];

function titleOf(route: Route): string {
  switch (route.name) {
    case 'overview':
      return 'Overview';
    case 'access':
      return 'My access';
    case 'projects':
      return 'Projects';
    case 'project':
      return route.id;
    case 'new':
      return 'Start a project';
    case 'usage':
      return 'Usage';
    default:
      return 'Not found';
  }
}

function Shell({ boot, me, marker, onSignOut }: { boot: Boot; me: Me; marker: string; onSignOut: () => void }) {
  const route = useRoute();
  const theme = boot.config.theme;
  const product = theme.product ?? 'Home';
  const platform = boot.discovery.platform;
  useEffect(() => {
    document.title = `${titleOf(route)} · ${product}`;
  }, [route, product]);

  return (
    <div className="shell">
      <aside className="sidebar" aria-label="Main">
        <a href="#/" className="wordmark" aria-label={product}>
          <span className="wordmark-name">{theme.wordmark ?? platform.name}</span>
          <span className="wordmark-sub">{product}</span>
        </a>
        <nav className="sidebar-nav">
          {NAV.map((item) => {
            const active = item.match.includes(route.name);
            return (
              <a key={item.href} href={item.href} className={active ? 'nav-item active' : 'nav-item'} aria-current={active ? 'page' : undefined}>
                <svg viewBox="0 0 24 24" width="18" height="18" aria-hidden="true">
                  <path d={item.icon} fill="none" stroke="currentColor" strokeWidth="1.5" strokeLinecap="round" strokeLinejoin="round" />
                </svg>
                {item.label}
              </a>
            );
          })}
        </nav>
        <a href="#/projects/new" className="sidebar-cta" data-action="new-project">
          <span aria-hidden="true">+</span> Start a project
        </a>
        <div className="sidebar-foot">
          <span className="sidebar-platform">{platform.name}</span>
          {platform.operator && <span>Run by {platform.operator}</span>}
          {boot.discovery.dataBoundary?.dataPlane && <span>Models served in {boot.discovery.dataBoundary.dataPlane.join(', ')}</span>}
        </div>
      </aside>

      <div className="main">
        <header className="topbar">
          <div className="crumbs">
            <a href="#/">{product}</a>
            {(route.name === 'project' || route.name === 'new') && (
              <>
                <span aria-hidden="true">/</span>
                <a href="#/projects">Projects</a>
              </>
            )}
            <span aria-hidden="true">/</span>
            <strong>{titleOf(route)}</strong>
          </div>
          <div className="topbar-right">
            <FictionalMarker text="Fictional demo" />
            <div className="user" data-username={me.username}>
              <Avatar name={me.name ?? me.username ?? '?'} />
              <span className="user-text">
                <strong>{me.name ?? me.username}</strong>
                <span>{me.username}</span>
              </span>
            </div>
            <button type="button" className="ghost-button" onClick={onSignOut}>
              Sign out
            </button>
          </div>
        </header>

        <main className="content" id="content">
          <Page boot={boot} me={me} route={route} />
        </main>

        <footer className="footer">
          <span>
            {product} · {platform.name}
          </span>
          <FictionalMarker text={marker} />
          <span>Usage is shown in tokens only.</span>
        </footer>
      </div>
    </div>
  );
}

function Page({ boot, me, route }: { boot: Boot; me: Me; route: Route }) {
  switch (route.name) {
    case 'overview':
      return <Overview boot={boot} me={me} />;
    case 'access':
      return <Access me={me} />;
    case 'projects':
      return <Projects me={me} />;
    case 'project':
      return <ProjectPage id={route.id} me={me} />;
    case 'new':
      return <NewProject boot={boot} />;
    case 'usage':
      return <UsagePage me={me} />;
    default:
      return (
        <div className="notfound">
          <p className="eyebrow">Not found</p>
          <h1 className="display">There is no page at {route.path}</h1>
          <p className="lead">
            Go back to the <a href="#/">overview</a> or open your <a href="#/projects">projects</a>.
          </p>
        </div>
      );
  }
}
