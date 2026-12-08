import { api, loadUsage, monthStart, useLoad, type Me, type UsageRow } from '../api';
import { compact, monthName, n, pct, tokens } from '../format';
import { Bar, Card, Empty, Loaded, PageHead, Stat } from '../ui';

type Slice = { key: string; label: string; requests: number; tokens: number };

function sum(rows: UsageRow[], keyOf: (r: UsageRow) => string, labelOf: (k: string) => string = (k) => k): Slice[] {
  const map = new Map<string, Slice>();
  for (const r of rows) {
    const key = keyOf(r);
    const s = map.get(key) ?? { key, label: labelOf(key), requests: 0, tokens: 0 };
    s.requests += r.requests;
    s.tokens += tokens(r);
    map.set(key, s);
  }
  return [...map.values()].sort((a, b) => b.tokens - a.tokens);
}

export function UsagePage({ me }: { me: Me }) {
  const data = useLoad('usage-page', async () => {
    const projects = (await api.projects()).projects;
    const ids = projects.map((p) => p.id);
    const [byAppModel, byDeveloper] = await Promise.all([loadUsage(ids, 'app,platformModel'), loadUsage(ids, 'developer')]);
    return { projects, byAppModel, byDeveloper };
  });

  return (
    <>
      <PageHead
        eyebrow="Usage"
        title={`Tokens in ${monthName()}`}
        lead={`From the platform's own ledger (GET /api/v1/usage, from ${monthStart()}). You see each project's totals and your own share; other people's calls are folded together.`}
      />
      <Loaded load={data} lines={5}>
        {({ projects, byAppModel, byDeveloper }) => {
          const name = (id: string) => projects.find((p) => p.id === id)?.displayName ?? id;
          const rows = byAppModel.flatMap((x) => x.rows.map((r) => ({ ...r, project: x.project })));
          const people = byDeveloper.flatMap((x) => x.rows.map((r) => ({ ...r, project: x.project })));
          const total = rows.reduce((s, r) => s + tokens(r), 0);
          const mine = people.filter((r) => r.developer && r.developer === me.username).reduce((s, r) => s + tokens(r), 0);
          const byProject = sum(rows, (r) => r.project ?? '', name);
          const byModel = sum(rows, (r) => r.platformModel ?? 'unknown');
          const byApp = sum(rows, (r) => `${r.project}/${r.app}`);
          const byPerson = sum(people, (r) => r.developer ?? '', (k) => (k === me.username ? `${k} (you)` : k || 'Others and apps without a developer'));
          const errors = [...byAppModel, ...byDeveloper].filter((x) => x.error);
          return (
            <>
              <div className="stats">
                <Stat label="Tokens, all my projects" value={compact(total)} note={`${n(rows.reduce((s, r) => s + r.requests, 0))} requests`} />
                <Stat label="Mine" value={compact(mine)} note={`${pct(mine, total)} of the total`} />
                <Stat label="Projects with calls" value={n(byProject.filter((p) => p.tokens > 0).length)} note={`of ${projects.length}`} />
              </div>
              {errors.length > 0 && <p className="problem">Some usage could not be read: {errors.map((e) => `${e.project}: ${e.error}`).join('; ')}</p>}
              {total === 0 ? (
                <Empty title="No calls this month yet">Usage appears here a few seconds after an app or Codex calls the platform.</Empty>
              ) : (
                <div className="grid-2">
                  <Breakdown title="By project" slices={byProject} total={total} attr="data-usage-project" />
                  <Breakdown title="By platform model" slices={byModel} total={total} attr="data-usage-model" />
                  <Breakdown title="By app" slices={byApp} total={total} attr="data-usage-app" />
                  <Breakdown title="By person" slices={byPerson} total={people.reduce((s, r) => s + tokens(r), 0)} attr="data-usage-person" />
                </div>
              )}
            </>
          );
        }}
      </Loaded>
    </>
  );
}

function Breakdown({ title, slices, total, attr }: { title: string; slices: Slice[]; total: number; attr: string }) {
  const max = Math.max(0, ...slices.map((s) => s.tokens));
  return (
    <Card title={title}>
      <table className="table">
        <thead>
          <tr>
            <th>{title.replace(/^By /, '')}</th>
            <th className="num">Requests</th>
            <th className="num">Tokens</th>
            <th className="num">Share</th>
          </tr>
        </thead>
        <tbody>
          {slices.map((s) => (
            <tr key={s.key} {...{ [attr]: s.key }}>
              <td>
                <span className="bar-label">{s.label}</span>
                <Bar value={s.tokens} max={max} />
              </td>
              <td className="num">{n(s.requests)}</td>
              <td className="num">{n(s.tokens)}</td>
              <td className="num">{pct(s.tokens, total)}</td>
            </tr>
          ))}
        </tbody>
      </table>
    </Card>
  );
}
