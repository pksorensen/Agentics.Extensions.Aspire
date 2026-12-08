import { api, useLoad, type Me } from '../api';
import { Card, Empty, Geo, Loaded, PageHead, Tag } from '../ui';

const SCOPE_TEXT: Record<string, string> = {
  develop: 'Register apps in your projects, get developer keys, read your usage.',
  deploy: 'Register apps from a pipeline.',
  admin: 'Approve, suspend and resume registrations on the whole platform.',
};

export function Access({ me }: { me: Me }) {
  const models = useLoad('models', () => api.models());
  return (
    <>
      <PageHead
        eyebrow="My access"
        title="What you can do on the platform"
        lead="Your sign-in, the projects you belong to, and the models the platform offers. A project's grants decide which of them an app may use."
      />
      <div className="grid-2">
        <Card title="Signed in as">
          <dl className="facts">
            <dt>Name</dt>
            <dd>{me.name ?? '—'}</dd>
            <dt>Username</dt>
            <dd>{me.username ?? '—'}</dd>
            <dt>Kind</dt>
            <dd>{me.kind}</dd>
            <dt>Issuer</dt>
            <dd>
              <code>{me.issuer}</code>
            </dd>
            <dt>Subject</dt>
            <dd>
              <code>{me.subject}</code>
            </dd>
          </dl>
        </Card>
        <Card title="Scopes on this sign-in">
          <ul className="list">
            {me.scopes.map((s) => (
              <li key={s} data-scope={s}>
                <Tag>{s}</Tag>
                <span className="muted">{SCOPE_TEXT[s] ?? ''}</span>
              </li>
            ))}
          </ul>
        </Card>
      </div>

      <Card title="Project memberships" meta={<a href="#/projects">Projects</a>}>
        {me.projects.length === 0 ? (
          <Empty title="You are not in any project yet">
            <a href="#/projects/new">Start one</a>.
          </Empty>
        ) : (
          <table className="table">
            <thead>
              <tr>
                <th>Project</th>
                <th>Id</th>
                <th>Membership</th>
              </tr>
            </thead>
            <tbody>
              {me.projects.map((p) => (
                <tr key={p.id} data-project-id={p.id}>
                  <td>
                    <a href={`#/projects/${encodeURIComponent(p.id)}`}>{p.displayName}</a>
                  </td>
                  <td>
                    <code>{p.id}</code>
                  </td>
                  <td>
                    <Tag>{p.membership}</Tag>
                  </td>
                </tr>
              ))}
            </tbody>
          </table>
        )}
      </Card>

      <Card title="Platform models" meta={<span className="muted">GET /api/v1/models</span>}>
        <Loaded load={models}>
          {(m) => (
            <table className="table">
              <thead>
                <tr>
                  <th>Model</th>
                  <th>Family</th>
                  <th>Protocols</th>
                  <th>Served in</th>
                  <th>Attestation</th>
                </tr>
              </thead>
              <tbody>
                {m.models.map((x) => (
                  <tr key={x.id} data-model-id={x.id}>
                    <td>
                      <code>{x.id}</code>
                    </td>
                    <td>{x.family}</td>
                    <td>{x.protocols.join(', ')}</td>
                    <td>
                      <Geo list={x.geography} />
                    </td>
                    <td>{x.attestation}</td>
                  </tr>
                ))}
              </tbody>
            </table>
          )}
        </Loaded>
      </Card>
    </>
  );
}
