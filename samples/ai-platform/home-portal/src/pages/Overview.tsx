import { useState } from 'react';
import { api, loadUsage, useLoad, type Me } from '../api';
import type { Boot } from '../config';
import { compact, firstName, greeting, monthName, n, tokens } from '../format';
import { Card, Empty, Loaded, PageHead, Stat, Tag } from '../ui';

export function Overview({ boot, me }: { boot: Boot; me: Me }) {
  const projects = useLoad('projects', () => api.projects());
  const usage = useLoad('usage-overview', async () => {
    const list = (await api.projects()).projects.map((p) => p.id);
    return loadUsage(list, 'project');
  });
  const platform = boot.discovery.platform;

  return (
    <>
      <PageHead
        eyebrow={platform.name}
        title={`${greeting()}, ${firstName(me.name ?? me.username ?? 'there')}`}
        lead={
          <>
            You are signed in as <strong>{me.username}</strong> with {me.scopes.map((s) => <Tag key={s}>{s}</Tag>)}. Everything below comes from
            the platform's own API, with your own sign-in.
          </>
        }
        actions={
          <a className="button primary" href="#/projects/new">
            Start a project
          </a>
        }
      />

      <div className="stats">
        <Loaded load={projects} lines={1}>
          {(p) => <Stat label="My projects" value={n(p.projects.length)} note={`${me.projects.filter((x) => x.membership === 'owner').length} owned by me`} />}
        </Loaded>
        <Loaded load={usage} lines={1}>
          {(u) => {
            const rows = u.flatMap((x) => x.rows);
            return (
              <>
                <Stat label={`Tokens in ${monthName()}`} value={compact(rows.reduce((s, r) => s + tokens(r), 0))} note="All my projects, every app" />
                <Stat label="Requests" value={n(rows.reduce((s, r) => s + r.requests, 0))} note="Through the platform's inference API" />
              </>
            );
          }}
        </Loaded>
      </div>

      <div className="grid-2">
        <Card title="My projects" meta={<a href="#/projects">All projects</a>}>
          <Loaded load={projects}>
            {(p) =>
              p.projects.length === 0 ? (
                <Empty title="No projects yet">
                  <a href="#/projects/new">Start your first project</a>, or run <code>pks ai project create "Home"</code>.
                </Empty>
              ) : (
                <ul className="list">
                  {p.projects.map((x) => (
                    <li key={x.id} data-project-id={x.id}>
                      <a href={`#/projects/${encodeURIComponent(x.id)}`}>
                        <strong>{x.displayName}</strong>
                      </a>
                      <span className="muted">
                        <code>{x.id}</code> · tier {x.tier}
                      </span>
                      <Tag>{me.projects.find((m) => m.id === x.id)?.membership ?? 'member'}</Tag>
                    </li>
                  ))}
                </ul>
              )
            }
          </Loaded>
        </Card>
        <Ask />
      </div>
    </>
  );
}

const SUGGESTED = 'What can I build on this platform?';

/** The portal's own AI: its registration's key stays on the portal's server, behind /ai. An empty box
 * asks the suggested question shown as its placeholder. */
function Ask() {
  const [question, setQuestion] = useState('');
  const [answer, setAnswer] = useState<{ text: string; model?: string } | null>(null);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);

  const ask = async () => {
    const q = question.trim() || SUGGESTED;
    setBusy(true);
    setError(null);
    setAnswer(null);
    try {
      const res = await fetch('/ai/chat/completions', {
        method: 'POST',
        headers: { 'content-type': 'application/json' },
        body: JSON.stringify({ model: 'chat', messages: [{ role: 'user', content: q }] }),
      });
      const body = await res.json();
      if (!res.ok) throw new Error(body?.error?.message ?? `HTTP ${res.status}`);
      setAnswer({ text: body.choices?.[0]?.message?.content ?? '', model: body.model });
    } catch (e) {
      setError(e instanceof Error ? e.message : String(e));
    } finally {
      setBusy(false);
    }
  };

  return (
    <Card title="Ask" meta={<span className="muted">Home's own registration, role chat</span>}>
      <form
        className="ask"
        onSubmit={(e) => {
          e.preventDefault();
          void ask();
        }}
      >
        <input value={question} onChange={(e) => setQuestion(e.target.value)} placeholder={SUGGESTED} aria-label="Question" />
        <button type="submit" className="button" disabled={busy}>
          {busy ? 'Asking…' : 'Ask'}
        </button>
      </form>
      {error && <p className="problem">{error}</p>}
      {answer && (
        <div className="answer">
          <p>{answer.text}</p>
          <span className="muted">{answer.model && answer.model !== 'chat' ? `Answered through role chat → ${answer.model}` : 'Answered through role chat'}</span>
        </div>
      )}
    </Card>
  );
}
