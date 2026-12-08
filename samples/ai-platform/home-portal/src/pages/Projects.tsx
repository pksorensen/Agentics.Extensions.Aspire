import { api, ApiError, loadProjectView, monthStart, useLoad, type Grant, type Me, type ProjectView } from '../api';
import { compact, date, n, tokens } from '../format';
import { Card, CopyBlock, Empty, Geo, GrantStatus, Loaded, PageHead, Tag } from '../ui';

export function Projects({ me }: { me: Me }) {
  const list = useLoad('projects', () => api.projects());
  return (
    <>
      <PageHead
        eyebrow="Projects"
        title="My projects"
        lead="Each project holds apps. Each app has a grant per stage: which model every role resolves to, where it runs, and its limits."
        actions={
          <a className="button primary" href="#/projects/new">
            Start a project
          </a>
        }
      />
      <Loaded load={list}>
        {(l) =>
          l.projects.length === 0 ? (
            <Empty title="No projects yet">
              <a href="#/projects/new">Start one here</a>, or run <code>pks ai project create "Home"</code> in a terminal.
            </Empty>
          ) : (
            <div className="stack">
              {l.projects.map((p) => (
                <ProjectCard key={p.id} id={p.id} me={me} />
              ))}
            </div>
          )
        }
      </Loaded>
    </>
  );
}

function ProjectCard({ id, me }: { id: string; me: Me }) {
  const view = useLoad(`project:${id}`, () => loadProjectView(id));
  const membership = me.projects.find((p) => p.id === id)?.membership;
  return (
    <Card
      data-project-id={id}
      title={
        <a href={`#/projects/${encodeURIComponent(id)}`}>
          {view.state === 'ok' ? view.data.project.displayName : id}
        </a>
      }
      meta={
        <>
          <code>{id}</code>
          {membership && <Tag>{membership}</Tag>}
        </>
      }
    >
      <Loaded load={view}>{(v) => <Grants view={v} />}</Loaded>
    </Card>
  );
}

function Grants({ view }: { view: ProjectView }) {
  const { project, grants } = view;
  return (
    <>
      <p className="muted">
        Tier {project.tier} · data boundary <Geo list={project.policy.dataBoundary} /> · {compact(project.policy.limits.tokensPerMinute)} tokens/min ·{' '}
        {compact(project.policy.limits.tokensPerMonth)} tokens/month
      </p>
      {grants.length === 0 ? (
        <Empty title="No apps registered yet" />
      ) : (
        <table className="table">
          <thead>
            <tr>
              <th>App</th>
              <th>Stage</th>
              <th>Status</th>
              <th>Roles → platform model</th>
              <th>Served in</th>
            </tr>
          </thead>
          <tbody>
            {grants.map(({ app, grant, error }) => (
              <tr key={app} data-app-id={app}>
                <td>
                  <code>{app}</code>
                </td>
                <td>dev</td>
                <td>{grant ? <GrantStatus grant={grant} /> : <span className="muted">{error}</span>}</td>
                <td>{grant && <RoleList grant={grant} />}</td>
                <td>{grant && <Geo list={[...new Set(Object.values(grant.roles).flatMap((r) => r.geography))]} />}</td>
              </tr>
            ))}
          </tbody>
        </table>
      )}
    </>
  );
}

export function RoleList({ grant }: { grant: Grant }) {
  const roles = Object.entries(grant.roles);
  if (grant.status === 'denied')
    return (
      <ul className="reasons">
        {grant.reasons.map((r) => (
          <li key={r.code + r.message}>
            <code>{r.code}</code> {r.message}
          </li>
        ))}
      </ul>
    );
  return (
    <ul className="roles">
      {roles.map(([role, r]) => (
        <li key={role} data-role={role} data-model={r.model}>
          <code>{role}</code> → <code>{r.model}</code>
        </li>
      ))}
    </ul>
  );
}

export function ProjectPage({ id, me }: { id: string; me: Me }) {
  const view = useLoad(`project:${id}`, () => loadProjectView(id));
  const usage = useLoad(`usage:${id}`, () => api.usage({ project: id, from: monthStart(), groupBy: 'app,platformModel' }));
  return (
    <Loaded load={view} lines={4}>
      {(v) => (
        <>
          <PageHead
            eyebrow="Project"
            title={v.project.displayName}
            lead={
              <>
                <code>{v.project.id}</code> · tier {v.project.tier} · {v.project.members.length} member{v.project.members.length === 1 ? '' : 's'}
              </>
            }
          />
          <Card title="Apps and grants" data-project-id={id}>
            <Grants view={v} />
          </Card>
          <div className="grid-2">
            <Card title="Policy">
              <dl className="facts">
                <dt>Tokens per minute</dt>
                <dd>{n(v.project.policy.limits.tokensPerMinute)}</dd>
                <dt>Tokens per month</dt>
                <dd>{n(v.project.policy.limits.tokensPerMonth)}</dd>
                <dt>Data boundary</dt>
                <dd>
                  <Geo list={v.project.policy.dataBoundary} />
                </dd>
                <dt>Attestation floor</dt>
                <dd>{v.project.policy.attestationFloor ?? '—'}</dd>
              </dl>
            </Card>
            <Card title="Members">
              <ul className="list">
                {v.project.members.map((m) => (
                  <li key={m.username}>
                    <span>{m.username === me.username ? <strong>{m.username} (you)</strong> : m.username}</span>
                    <Tag>{m.membership}</Tag>
                  </li>
                ))}
              </ul>
            </Card>
          </div>
          <Card title={`Usage since ${monthStart()}`} meta={<a href="#/usage">All usage</a>}>
            <Loaded load={usage}>
              {(u) =>
                u.rows.length === 0 ? (
                  <Empty title="No calls this month yet" />
                ) : (
                  <table className="table">
                    <thead>
                      <tr>
                        <th>App</th>
                        <th>Platform model</th>
                        <th className="num">Requests</th>
                        <th className="num">Tokens</th>
                      </tr>
                    </thead>
                    <tbody>
                      {u.rows.map((r) => (
                        <tr key={`${r.app}/${r.platformModel}`}>
                          <td>
                            <code>{r.app}</code>
                          </td>
                          <td>
                            <code>{r.platformModel}</code>
                          </td>
                          <td className="num">{n(r.requests)}</td>
                          <td className="num">{n(tokens(r))}</td>
                        </tr>
                      ))}
                    </tbody>
                  </table>
                )
              }
            </Loaded>
          </Card>
          <Card title="My keys" meta={<span className="muted">masked; keys are only shown once, to the tool that asked</span>}>
            {v.grants.map(({ app }) => (
              <Keys key={app} project={id} app={app} />
            ))}
          </Card>
          <Card title="Use it from a terminal">
            <CopyBlock label="Project, apps, grants and usage" text={`pks ai project show ${id}`} />
            <CopyBlock label="Point Codex at this project" text={`pks ai codex config --project ${id}`} />
          </Card>
        </>
      )}
    </Loaded>
  );
}

function Keys({ project, app }: { project: string; app: string }) {
  const creds = useLoad(`creds:${project}/${app}`, () =>
    api.credentials(project, app).catch((e) => {
      if (e instanceof ApiError && e.status === 404) return { credentials: [] };
      throw e;
    }),
  );
  return (
    <div className="keys">
      <p className="keys-app">
        <code>{app}</code>
      </p>
      <Loaded load={creds} lines={1}>
        {(c) =>
          c.credentials.length === 0 ? (
            <p className="muted">No keys of yours.</p>
          ) : (
            <ul className="list">
              {c.credentials.map((k) => (
                <li key={k.id}>
                  <code>{k.masked}</code>
                  <Tag>{k.state}</Tag>
                  <span className="muted">
                    {k.label ?? k.holder} · expires {date(k.expiresAt)}
                  </span>
                </li>
              ))}
            </ul>
          )
        }
      </Loaded>
    </div>
  );
}
