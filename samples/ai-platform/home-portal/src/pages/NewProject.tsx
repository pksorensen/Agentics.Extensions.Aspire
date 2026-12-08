import { useState } from 'react';
import { api, ApiError, type Grant } from '../api';
import type { Boot } from '../config';
import { compact } from '../format';
import { isId, slug } from '../slug';
import { Card, CopyBlock, Geo, GrantStatus, PageHead, Problem } from '../ui';
import { RoleList } from './Projects';

type Step = { label: string; state: 'waiting' | 'running' | 'done' | 'failed'; note?: string };

const ROLES = ['chat', 'chat-small', 'code'];

/**
 * Start a project with the protocol's own calls (spec §8.5–§8.7): create it, register its first
 * app (same id as the project), and ask for a dev grant. No key is minted in the browser: keys go
 * to the tool that will use them (`pks ai`, or an AppHost through WithAIPlatform).
 */
export function NewProject({ boot }: { boot: Boot }) {
  const [name, setName] = useState('');
  const [idEdited, setIdEdited] = useState<string | null>(null);
  const [roles, setRoles] = useState<string[]>(['chat']);
  const [steps, setSteps] = useState<Step[] | null>(null);
  const [grant, setGrant] = useState<Grant | null>(null);
  const [problem, setProblem] = useState<ApiError | Error | null>(null);
  const id = idEdited ?? slug(name) ?? '';
  const selfService = boot.discovery.controlPlane.selfServiceProjects !== false;
  const stages = Object.keys(boot.discovery.controlPlane.stages ?? { dev: {} });
  const stage = stages.includes('dev') ? 'dev' : stages[0];
  const busy = steps?.some((s) => s.state === 'running') ?? false;
  const example = boot.config.theme?.newProject?.placeholder ?? 'Kundeservice';

  const run = async () => {
    const plan: Step[] = [
      { label: `Create project ${id}`, state: 'waiting' },
      { label: `Register app ${id}`, state: 'waiting' },
      { label: `Ask for a ${stage} grant (${roles.join(', ')})`, state: 'waiting' },
    ];
    setSteps(plan);
    setGrant(null);
    setProblem(null);
    const mark = (i: number, state: Step['state'], note?: string) => {
      plan[i] = { ...plan[i], state, note };
      setSteps([...plan]);
    };
    let i = 0;
    try {
      mark(0, 'running');
      try {
        await api.createProject(id, name.trim(), 'experiment');
        mark(0, 'done', 'created');
      } catch (e) {
        // A project that already exists is fine when you are a member of it (pks does the same).
        if (!(e instanceof ApiError && e.status === 409)) throw e;
        await api.project(id);
        mark(0, 'done', 'already there, reused');
      }
      i = 1;
      mark(1, 'running');
      await api.putApp(id, id, name.trim());
      mark(1, 'done', 'registered');
      i = 2;
      mark(2, 'running');
      const g = await api.putStage(id, id, stage, {
        roles: roles.map((r) => ({ name: r, kind: 'chat' })),
        dataBoundary: ['EU'],
        recording: false,
        context: { projectName: name.trim() },
        source: { component: id },
      });
      mark(2, g.status === 'denied' ? 'failed' : 'done', g.status);
      setGrant(g);
    } catch (e) {
      mark(i, 'failed');
      setProblem(e instanceof Error ? e : new Error(String(e)));
    }
  };

  const valid = name.trim().length > 0 && isId(id) && roles.length > 0;

  return (
    <>
      <PageHead
        eyebrow="Projects"
        title="Start a project"
        lead="A project is where an idea's apps, grants and usage live. Home creates it on the platform, registers its first app and asks for a dev grant."
      />
      {!selfService && <Problem message="This platform does not let people create projects themselves. Ask a platform admin." />}
      <div className="grid-2">
        <Card title="The project">
          <form
            className="form"
            data-form="new-project"
            onSubmit={(e) => {
              e.preventDefault();
              if (valid && !busy) void run();
            }}
          >
            <label>
              <span>Name</span>
              <input name="displayName" value={name} onChange={(e) => setName(e.target.value)} placeholder={example} autoFocus required />
            </label>
            <label>
              <span>Id</span>
              <input
                name="id"
                value={id}
                onChange={(e) => setIdEdited(e.target.value)}
                aria-invalid={id !== '' && !isId(id)}
                placeholder={slug(example) ?? ''}
              />
              <small className="muted">Lower-case letters, digits and dashes. Made from the name; change it if you like.</small>
            </label>
            <fieldset>
              <legend>Roles the first app needs</legend>
              {ROLES.map((r) => (
                <label key={r} className="check">
                  <input
                    type="checkbox"
                    checked={roles.includes(r)}
                    onChange={(e) => setRoles((rs) => (e.target.checked ? [...rs, r] : rs.filter((x) => x !== r)))}
                  />
                  <code>{r}</code>
                </label>
              ))}
            </fieldset>
            <p className="muted">
              Tier <strong>experiment</strong>, data boundary <strong>EU</strong>, stage <strong>{stage}</strong>.
            </p>
            <button type="submit" className="button primary" disabled={!valid || busy || !selfService} data-action="create-project">
              {busy ? 'Starting…' : 'Start the project'}
            </button>
          </form>
        </Card>

        <Card title="What happens">
          {!steps ? (
            <ol className="steps">
              <li>
                <code>POST /api/v1/projects</code> creates the project. You become its owner.
              </li>
              <li>
                <code>PUT …/apps/{id || '{id}'}</code> registers its first app.
              </li>
              <li>
                <code>PUT …/stages/{stage}</code> asks for a grant: the platform picks a model for each role, inside the EU.
              </li>
            </ol>
          ) : (
            <ol className="steps" data-steps>
              {steps.map((s) => (
                <li key={s.label} className={`step step-${s.state}`}>
                  {s.label}
                  {s.note && <span className="muted"> · {s.note}</span>}
                </li>
              ))}
            </ol>
          )}
          {problem && (
            <Problem
              message={problem.message}
              login={problem instanceof ApiError ? problem.login : undefined}
            />
          )}
          {grant && (
            <div className="grant" data-grant-project={grant.project}>
              <p>
                Grant for <code>{grant.project}/{grant.app}</code> ({grant.stage}): <GrantStatus grant={grant} />
              </p>
              <RoleList grant={grant} />
              {grant.status !== 'denied' && (
                <p className="muted">
                  Served in <Geo list={[...new Set(Object.values(grant.roles).flatMap((r) => r.geography))]} /> · {compact(grant.limits.tokensPerMinute)} tokens/min ·{' '}
                  {compact(grant.limits.tokensPerMonth)} tokens/month
                </p>
              )}
              {grant.status === 'pending' && grant.approvalUrl && (
                <p>
                  Waiting for approval: <a href={grant.approvalUrl}>{grant.approvalUrl}</a>
                </p>
              )}
              {grant.status === 'active' && (
                <>
                  <p>Next, from a terminal:</p>
                  <CopyBlock label="Join it with Codex (registers the app codex in this project)" text={`pks ai codex config --project ${grant.project}`} />
                  <CopyBlock label="Load its key and start Codex with its profile" text={`source "\${PKS_AI_HOME:-$HOME/.pks-cli/ai}/env.sh" && codex -p aip-${grant.project}`} />
                  <p>
                    <a href={`#/projects/${encodeURIComponent(grant.project)}`}>Open the project</a>
                  </p>
                </>
              )}
            </div>
          )}
        </Card>
      </div>
    </>
  );
}
