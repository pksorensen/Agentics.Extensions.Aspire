// The Fabric emulator's portal: workspaces, their semantic models, the model diagram, a data preview, a DAX
// query view, and the controls to upload a model or fill it with data. Plain modules, no build step.
// It calls the same Power BI REST API apps use (executeQueries) plus the emulator's own /_emulator routes.

const $ = (sel, root = document) => root.querySelector(sel);
const main = $("#main");
const state = { me: null, workspaces: [], schemas: new Map() };

// ---------------------------------------------------------------- helpers

const esc = (s) => String(s ?? "").replace(/[&<>"']/g, (c) => ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#39;" })[c]);
const html = (strings, ...values) => strings.reduce((out, s, i) => out + s + (i < values.length ? values[i] : ""), "");
const n0 = new Intl.NumberFormat("en-GB", { maximumFractionDigits: 0 });
const n2 = new Intl.NumberFormat("en-GB", { maximumFractionDigits: 2 });
const pct = new Intl.NumberFormat("en-GB", { style: "percent", maximumFractionDigits: 1 });
const COLORS = ["#2f6f9f", "#7a4fb5", "#b5562f", "#2f8f6b", "#a3366b", "#5b6b2f"];

function hash(s) { let h = 0; for (const c of s) h = (h * 31 + c.charCodeAt(0)) | 0; return Math.abs(h); }
function initials(s) { return (s || "?").split(/[\s@.]+/).filter(Boolean).slice(0, 2).map((p) => p[0].toUpperCase()).join(""); }
function ago(iso) {
  if (!iso) return "—";
  const s = (Date.now() - new Date(iso).getTime()) / 1000;
  if (s < 60) return "just now";
  if (s < 3600) return `${Math.floor(s / 60)} min ago`;
  if (s < 86400) return `${Math.floor(s / 3600)} h ago`;
  return new Date(iso).toLocaleDateString("en-GB");
}

function format(value, hint = "") {
  if (value === null || value === undefined) return { text: "(blank)", cls: "blank" };
  if (typeof value === "number") {
    if (/%/.test(hint)) return { text: pct.format(value), cls: "n" };
    if (/year/i.test(hint) || /Key$/.test(hint)) return { text: String(value), cls: "n" };
    return { text: Number.isInteger(value) ? n0.format(value) : n2.format(value), cls: "n" };
  }
  if (typeof value === "boolean") return { text: value ? "TRUE" : "FALSE", cls: "" };
  if (typeof value === "string" && /^\d{4}-\d{2}-\d{2}T00:00:00$/.test(value)) return { text: value.slice(0, 10), cls: "" };
  return { text: String(value), cls: "" };
}

function toast(message, bad = false) {
  const t = $("#toast");
  t.textContent = message;
  t.className = `show${bad ? " bad" : ""}`;
  clearTimeout(toast.timer);
  toast.timer = setTimeout(() => (t.className = ""), bad ? 6000 : 2600);
}

class ApiError extends Error {
  constructor(status, message, body) { super(message); this.status = status; this.body = body; }
}

function errorMessage(body, status) {
  const pbi = body?.error?.["pbi.error"]?.details?.find((d) => d.code === "DetailsMessage")?.detail?.value;
  return pbi ?? body?.message ?? body?.error?.message ?? body?.error?.code ?? body?.errorCode ?? `HTTP ${status}`;
}

async function api(path, options = {}) {
  const res = await fetch(path, { credentials: "same-origin", ...options });
  if (res.status === 401) { location.href = `/signin?returnTo=${encodeURIComponent(location.pathname + location.search)}`; throw new ApiError(401, "Signed out"); }
  if (res.status === 204) return null;
  const type = res.headers.get("content-type") ?? "";
  const body = type.includes("json") ? await res.json() : await res.text();
  if (!res.ok) throw new ApiError(res.status, errorMessage(body, res.status), body);
  return body;
}

const json = (body) => ({ method: "POST", headers: { "content-type": "application/json" }, body: JSON.stringify(body) });

// ---------------------------------------------------------------- routing

function navigate(path) { history.pushState(null, "", path); render(); }

document.addEventListener("click", (e) => {
  const a = e.target.closest("a[data-link]");
  if (!a || e.metaKey || e.ctrlKey || e.shiftKey || a.target) return;
  e.preventDefault();
  navigate(a.getAttribute("href"));
});
window.addEventListener("popstate", render);

function route() {
  const p = location.pathname.split("/").filter(Boolean);
  const tab = new URLSearchParams(location.search).get("tab") ?? "model";
  if (p[0] === "groups" && p[1] && p[2] === "datasets" && p[3]) return { view: "model", workspaceId: p[1], datasetId: p[3], tab };
  if (p[0] === "groups" && p[1]) return { view: "workspace", workspaceId: p[1] };
  return { view: "home" };
}

async function loadWorkspaces() { state.workspaces = await api("/_emulator/workspaces"); }

async function render() {
  const r = route();
  try {
    if (!state.me) {
      state.me = await api("/_emulator/me");
      renderMe();
    }
    await loadWorkspaces();
    renderRail(r);
    if (r.view === "home") { state.shared = await api("/_emulator/shared"); return renderHome(); }
    let ws = state.workspaces.find((w) => w.id.toLowerCase() === r.workspaceId.toLowerCase());
    // A model shared with you, in a workspace where you have no role: open the model, not the workspace.
    if (!ws && r.view === "model") ws = { id: r.workspaceId, displayName: "", items: [], apps: [], shared: true };
    if (!ws) return renderMissing("You have no role in this workspace, or it does not exist.");
    if (r.view === "workspace") return renderWorkspace(ws);
    return await renderModel(ws, r.datasetId, r.tab);
  } catch (e) {
    if (e.status === 401) return;
    main.innerHTML = html`<div class="page"><div class="notice bad">${esc(e.message)}</div></div>`;
  }
}

function crumbs(parts) {
  $("#crumbs").innerHTML = parts.map((p) => (p.href ? `<a href="${esc(p.href)}" data-link>${esc(p.text)}</a>` : `<span>${esc(p.text)}</span>`)).join('<span class="sep">/</span>');
}

// ---------------------------------------------------------------- chrome

function renderMe() {
  const me = state.me;
  // A host may label the emulator (FABRIC_EMULATOR_BANNER), e.g. "Fictional demo — not affiliated with Microsoft".
  if (me.banner) { const b = $(".local-badge"); if (b) { b.textContent = me.banner; b.classList.add("banner"); } }
  const el = $("#me");
  const who = me.anonymous ? "Open emulator" : me.name;
  el.innerHTML = html`
    <button class="avatar" title="${esc(who)}">${esc(me.anonymous ? "∗" : initials(me.name))}</button>
    <div class="menu">
      <b>${esc(who)}</b>
      <div class="muted">${me.anonymous ? "No tenant attached: everyone is Admin everywhere." : esc(me.upn ?? me.objectId ?? "")}</div>
      ${me.anonymous ? "" : `<a href="/signout">Sign out</a>`}
    </div>`;
  el.querySelector("button").onclick = (e) => { e.stopPropagation(); el.classList.toggle("open"); };
  document.addEventListener("click", () => el.classList.remove("open"));
}

function wsIcon(ws) {
  return `<span class="ws-icon" style="background:${COLORS[hash(ws.id) % COLORS.length]}">${esc(initials(ws.displayName))}</span>`;
}

function renderRail(r) {
  $("#rail").innerHTML = html`
    <a href="/home" data-link class="${r.view === "home" ? "active" : ""}"><span class="ws-icon" style="background:#475467">⌂</span>Home</a>
    <h3>Workspaces</h3>
    ${state.workspaces.map((w) => html`
      <a href="/groups/${w.id}" data-link class="${r.workspaceId?.toLowerCase() === w.id.toLowerCase() ? "active" : ""}">
        ${wsIcon(w)}<span>${esc(w.displayName)}</span><span class="role">${esc(w.role ?? "")}</span>
      </a>`).join("")}
    ${state.workspaces.length ? "" : `<p class="muted pad">You have no role in any workspace.</p>`}`;
}

function renderMissing(message) {
  crumbs([{ text: "Home", href: "/home" }]);
  main.innerHTML = html`<div class="page"><div class="notice warn">${esc(message)}</div><a class="btn" href="/home" data-link>Back to Home</a></div>`;
}

// ---------------------------------------------------------------- home

function renderHome() {
  crumbs([{ text: "Home" }]);
  const me = state.me;
  main.innerHTML = html`
    <div class="page">
      <div class="page-head"><div>
        <h1>${me.anonymous ? "Welcome" : `Welcome, ${esc(me.name.split(" ")[0])}`}</h1>
        <p class="muted">Workspaces you can open. The models answer DAX through the Power BI REST API, exactly as apps call it.</p>
      </div></div>
      <div class="tiles">
        ${state.workspaces.map((w) => html`
          <a class="card ws-tile" href="/groups/${w.id}" data-link>
            ${wsIcon(w)}
            <h3>${esc(w.displayName)}</h3>
            <p class="muted">${esc(w.description || "No description")}</p>
            <p class="muted" style="margin-top:.6rem">${w.items.length} semantic model${w.items.length === 1 ? "" : "s"}${w.apps.length ? ` · ${w.apps.length} app${w.apps.length === 1 ? "" : "s"}` : ""} · you are ${esc(w.role)}</p>
          </a>`).join("")}
      </div>
      ${state.shared?.length ? html`
        <div class="section"><h2>Shared with you</h2>
          <p class="muted">Models you have a permission on, in workspaces where you have no role. You can query them; the owner keeps the model.</p>
          <div class="card"><table class="grid items"><thead><tr><th>Name</th><th>Workspace</th><th>Permission</th></tr></thead><tbody>
            ${state.shared.map((s) => html`<tr><td><span class="type-icon">▦</span><a href="/groups/${s.workspaceId}/datasets/${s.id}" data-link>${esc(s.displayName)}</a></td><td>${esc(s.workspaceName)}</td><td>${esc(right(s.permission))}</td></tr>`).join("")}
          </tbody></table></div>
        </div>` : ""}
    </div>`;
}

// ---------------------------------------------------------------- workspace

const RIGHTS = { Read: "Read", ReadExplore: "Build", ReadReshare: "Read, reshare", ReadReshareExplore: "Build, reshare", ReadWrite: "Write", ReadWriteExplore: "Write, build", ReadWriteReshare: "Write, reshare", ReadWriteReshareExplore: "All" };
function right(r) { return RIGHTS[r] ?? r ?? ""; }
const TYPES = { AppBackend: "Fabric app" };
// An app's own url wins; otherwise a Fabric app is served by the emulator at /apps/{id}/.
function appUrl(a) { return a.properties?.url || (a.type === "AppBackend" ? `/apps/${encodeURIComponent(a.id)}/` : "#"); }
function connectorsOf(a) {
  const list = Array.isArray(a.properties?.connectors) ? a.properties.connectors : [];
  return list.map((c) => `<span class="chip" title="${esc(c.type ?? "")}">${esc(c.name ?? "")}</span>`).join(" ");
}

function canWrite(role) { return ["Admin", "Member", "Contributor"].includes(role); }

function renderWorkspace(ws) {
  crumbs([{ text: "Home", href: "/home" }, { text: ws.displayName }]);
  const write = canWrite(ws.role);
  main.innerHTML = html`
    <div class="page">
      <div class="page-head">
        ${wsIcon(ws)}
        <div><h1>${esc(ws.displayName)}</h1><p class="muted">${esc(ws.description || "")}</p></div>
        <span class="spacer"></span>
        <div class="actions">
          <button class="btn primary" id="upload" ${write ? "" : "disabled title=\"Viewers cannot add models\""}>Upload model</button>
        </div>
      </div>
      <div class="card">
        <table class="grid items">
          <thead><tr><th>Name</th><th>Type</th><th>Owner</th><th>Tables</th><th>Rows</th><th>Refreshed</th></tr></thead>
          <tbody>
            ${ws.items.map((i) => html`
              <tr>
                <td><span class="type-icon">▦</span><a href="/groups/${ws.id}/datasets/${i.id}" data-link>${esc(i.displayName)}</a></td>
                <td>Semantic model${i.origin === "upload" ? ` <span class="chip">uploaded</span>` : ""}</td>
                <td>${esc(i.configuredBy)}</td>
                <td class="n">${i.tables}</td>
                <td class="n">${n0.format(i.rows)}</td>
                <td>${ago(i.lastRefresh)}</td>
              </tr>`).join("")}
            ${ws.apps.map((a) => html`
              <tr>
                <td><span class="type-icon app">◆</span><a href="${esc(appUrl(a))}" target="_blank" rel="noopener">${esc(a.displayName)}</a>
                  ${a.type === "AppBackend" ? `<a class="btn small" href="${esc(appUrl(a))}" target="_blank" rel="noopener">Open app</a>` : ""}</td>
                <td>${esc(TYPES[a.type] ?? a.type)}${a.properties?.stage ? ` <span class="chip">${esc(a.properties.stage)}</span>` : ""}</td>
                <td>${esc(a.createdBy)}</td>
                <td class="n" colspan="2">${connectorsOf(a)}</td>
                <td>${a.properties?.deployedAt
                  ? `deployed ${ago(a.properties.deployedAt)}${a.properties.deployedBy ? ` by ${esc(a.properties.deployedBy)}` : ""}${a.properties.commit ? ` <code>${esc(String(a.properties.commit).slice(0, 7))}</code>` : ""}`
                  : a.type === "AppBackend" ? `<span class="muted">not deployed</span>` : ago(a.createdDate)}</td>
              </tr>`).join("")}
            ${ws.items.length || ws.apps.length ? "" : `<tr><td colspan="6" class="muted">No semantic models yet. Upload a .pbit, a zipped .pbip project or a model.bim.</td></tr>`}
          </tbody>
        </table>
      </div>
      <div class="section">
        <h2>Access</h2>
        <div class="chips">
          ${ws.members.map((m) => html`<span class="chip"><b>${esc(m.displayName || m.principal)}</b><span class="k">${esc(m.kind === "App" ? "app" : "")} ${esc(m.role)}</span></span>`).join("")}
          ${ws.members.length ? "" : `<span class="muted">No members: without a tenant everyone is Admin.</span>`}
        </div>
      </div>
    </div>`;
  $("#upload").onclick = () => uploadDialog(ws);
}

function uploadDialog(ws) {
  const dialog = $("#dialog");
  dialog.innerHTML = html`
    <form method="dialog">
      <h2>Upload a semantic model</h2>
      <p>A Power BI template (.pbit), a zipped Power BI project (.pbip with its .SemanticModel folder) or a model.bim. The model's definition is read; its data is not, so fill it here afterwards.</p>
      <div class="drop" id="drop">Drop a file here, or <label style="display:inline;color:var(--link);cursor:pointer">choose one<input type="file" id="file" accept=".pbit,.zip,.bim,.json,.pbix" hidden></label><div id="picked" class="mono" style="margin-top:.5rem"></div></div>
      <div id="pbix"></div>
      <label for="name">Name</label><input type="text" id="name" placeholder="From the file">
      <label for="rows">Generate rows</label><input type="number" id="rows" value="5000" min="0" max="1000000">
      <div class="foot"><button class="btn" value="cancel">Cancel</button><button class="btn primary" id="go" value="default" disabled>Upload</button></div>
    </form>`;
  let file = null;
  const pick = (f) => {
    file = f;
    $("#picked").textContent = f ? `${f.name} · ${n0.format(f.size / 1024)} KB` : "";
    const pbix = f && /\.pbix$/i.test(f.name);
    $("#pbix").innerHTML = pbix ? `<div class="notice bad" style="margin-top:.8rem">A .pbix keeps its model and data compressed in a format this emulator does not read. In Power BI Desktop use <b>File → Export → Power BI template (.pbit)</b> or <b>Save as → Power BI project (.pbip)</b>, and upload that.</div>` : "";
    $("#go").disabled = !f || pbix;
  };
  $("#file").onchange = (e) => pick(e.target.files[0]);
  const drop = $("#drop");
  drop.ondragover = (e) => { e.preventDefault(); drop.classList.add("over"); };
  drop.ondragleave = () => drop.classList.remove("over");
  drop.ondrop = (e) => { e.preventDefault(); drop.classList.remove("over"); pick(e.dataTransfer.files[0]); };
  $("#go").onclick = async (e) => {
    e.preventDefault();
    const body = new FormData();
    body.append("file", file);
    body.append("name", $("#name").value);
    body.append("rows", $("#rows").value);
    $("#go").disabled = true;
    try {
      const item = await api(`/_emulator/workspaces/${ws.id}/models`, { method: "POST", body });
      dialog.close();
      toast(`${item.displayName} uploaded`);
      navigate(`/groups/${ws.id}/datasets/${item.id}`);
    } catch (err) {
      $("#pbix").innerHTML = `<div class="notice bad" style="margin-top:.8rem">${esc(err.message)}</div>`;
      $("#go").disabled = false;
    }
  };
  dialog.showModal();
}

// ---------------------------------------------------------------- model

async function renderModel(ws, datasetId, tab) {
  const schema = await api(`/_emulator/models/${datasetId}`);
  state.schemas.set(datasetId, schema);
  const item = ws.items.find((i) => i.id === datasetId);
  crumbs(ws.shared ? [{ text: "Home", href: "/home" }, { text: "Shared with you" }, { text: schema.name }] : [{ text: "Home", href: "/home" }, { text: ws.displayName, href: `/groups/${ws.id}` }, { text: schema.name }]);
  const write = canWrite(schema.role);
  const base = `/groups/${ws.id}/datasets/${datasetId}`;
  const tabs = [["model", "Model"], ["data", "Data"], ["dax", "DAX query"], ["measures", "Measures"], ["connect", "Connect"], ["permissions", "Manage permissions"]];
  const rows = schema.tables.reduce((s, t) => s + t.rows, 0);
  main.innerHTML = html`
    <div class="page">
      <div class="page-head">
        <span class="type-icon" style="width:36px;height:36px;font-size:18px">▦</span>
        <div><h1>${esc(schema.name)}</h1>
          <p class="muted">Semantic model · ${schema.tables.length} tables · ${n0.format(rows)} rows · refreshed ${ago(item?.lastRefresh)} · ${schema.role ? `you are ${esc(schema.role)}` : `shared with you (${esc(right(schema.permission))}) from ${esc(schema.workspaceName)}`}</p></div>
        <span class="spacer"></span>
        <div class="actions">
          <button class="btn" id="fill" ${write ? "" : "disabled title=\"Viewers cannot change data\""}>Fill data</button>
          ${write && item?.origin === "upload" ? `<button class="btn danger" id="delete">Delete</button>` : ""}
        </div>
      </div>
      ${schema.limitations.length ? html`<div class="notice warn"><b>What this emulator does not evaluate in this model</b><ul>${schema.limitations.map((l) => `<li>${esc(l)}</li>`).join("")}</ul></div>` : ""}
      <nav class="tabs">${tabs.map(([k, label]) => `<a href="${base}?tab=${k}" data-link class="${tab === k ? "on" : ""}">${label}</a>`).join("")}</nav>
      <div id="tab"></div>
    </div>`;
  $("#fill").onclick = () => fillDialog(ws, schema);
  const del = $("#delete");
  if (del) del.onclick = async () => {
    if (!confirm(`Delete ${schema.name}? Its rows go with it.`)) return;
    await api(`/_emulator/models/${datasetId}`, { method: "DELETE" });
    toast(`${schema.name} deleted`);
    navigate(`/groups/${ws.id}`);
  };
  const target = $("#tab");
  if (tab === "data") return renderData(target, schema, write);
  if (tab === "dax") return renderDax(target, ws, schema);
  if (tab === "measures") return renderMeasures(target, schema);
  if (tab === "connect") return renderConnect(target, ws, schema);
  if (tab === "permissions") return renderPermissions(target, schema);
  return renderDiagram(target, schema);
}

// ---- permissions: the workspace's roles, and who has a permission on this model directly

function renderPermissions(target, schema) {
  const people = (schema.users || []);
  target.innerHTML = html`
    <div class="card">
      <h2>Direct access</h2>
      <p class="muted">People and groups with a permission on this model itself. Build lets them make reports and apps on it; the model stays in ${esc(schema.workspaceName)}.</p>
      <table class="grid items"><thead><tr><th>Name</th><th>Type</th><th>Permission</th></tr></thead><tbody>
        ${people.map((u) => html`<tr><td>${esc(u.displayName)}${u.emailAddress && u.emailAddress !== u.displayName ? ` <span class="muted">${esc(u.emailAddress)}</span>` : ""}</td><td>${esc(u.principalType)}</td><td><span class="chip">${esc(right(u.datasetUserAccessRight))}</span></td></tr>`).join("")}
        ${people.length ? "" : `<tr><td colspan="3" class="muted">Nobody outside the workspace has access to this model.</td></tr>`}
      </tbody></table>
    </div>
    <div class="card" style="margin-top:1rem">
      <h2>Workspace access</h2>
      <p class="muted">Everyone with a role in ${esc(schema.workspaceName)} has access through it.</p>
      <div class="chips">${(schema.members || []).map((m) => html`<span class="chip"><b>${esc(m.displayName || m.principal)}</b><span class="k">${esc(m.role)}</span></span>`).join("") || `<span class="muted">No members: without a tenant everyone is Admin.</span>`}</div>
    </div>`;
}

// ---- diagram

function layout(schema) {
  const facts = new Set(schema.relationships.map((r) => r.fromTable));
  const dims = new Set(schema.relationships.map((r) => r.toTable));
  const pureFacts = schema.tables.filter((t) => facts.has(t.name) && !dims.has(t.name));
  const others = schema.tables.filter((t) => !pureFacts.includes(t));
  const pos = new Map();
  const W = 210, gapX = 120, gapY = 36;
  const center = 40 + W + gapX;
  pureFacts.forEach((t, i) => pos.set(t.name, { x: center, y: 40 + i * 320 }));
  const left = others.filter((_, i) => i % 2 === 0), right = others.filter((_, i) => i % 2 === 1);
  const place = (list, x) => { let y = 30; for (const t of list) { pos.set(t.name, { x, y }); y += Math.min(260, 48 + (t.columns.length + t.measures.length) * 20) + gapY; } };
  place(left, 40);
  place(right, center + W + gapX);
  if (!pureFacts.length) others.forEach((t, i) => pos.set(t.name, { x: 40 + (i % 4) * (W + 60), y: 30 + Math.floor(i / 4) * 300 }));
  return pos;
}

function renderDiagram(target, schema) {
  const key = `fabric-layout:${schema.id}`;
  const saved = JSON.parse(localStorage.getItem(key) ?? "{}");
  const pos = layout(schema);
  for (const [k, v] of Object.entries(saved)) if (pos.has(k)) pos.set(k, v);
  const facts = new Set(schema.relationships.map((r) => r.fromTable));
  target.innerHTML = html`
    <p class="muted" style="margin-top:0">Drag tables to arrange them. <span style="color:#8a5a00">Σ</span> measures, ƒ calculated columns, dashed lines inactive relationships, amber lines filter both ways.</p>
    <div class="diagram" id="diagram">
      <svg class="lines" id="lines"></svg>
      ${schema.tables.map((t) => html`
        <div class="tcard ${facts.has(t.name) ? "fact" : "dim"}" data-table="${esc(t.name)}" style="left:${pos.get(t.name).x}px;top:${pos.get(t.name).y}px">
          <header>${esc(t.name)}${t.calculated ? ` <span title="Calculated table">ƒ</span>` : ""}<span class="rows">${n0.format(t.rows)} rows${t.source === "csv" ? " · CSV" : ""}</span></header>
          <ul>
            ${t.measures.map((m) => `<li class="measure" title="${esc(m.expression)}"><span class="ic">Σ</span>${esc(m.name)}</li>`).join("")}
            ${t.columns.map((c) => `<li data-col="${esc(c.name)}" class="${c.isHidden ? "hidden" : ""} ${c.error ? "err" : ""}" title="${esc(c.expression ? `= ${c.expression}${c.error ? `\n${c.error}` : ""}` : c.dataType)}"><span class="ic">${c.calculated ? "ƒ" : ""}</span>${esc(c.name)}</li>`).join("")}
          </ul>
        </div>`).join("")}
    </div>`;
  const diagram = $("#diagram");
  // A line meets a card at the key column's row, kept inside the card when the list is scrolled.
  const rowY = (c, column) => {
    const li = c.querySelector(`li[data-col="${CSS.escape(column)}"]`);
    const ul = c.querySelector("ul");
    if (!li) return c.offsetTop + 18;
    const y = li.offsetTop - ul.scrollTop + li.offsetHeight / 2; // li.offsetParent is the card
    return c.offsetTop + Math.min(Math.max(y, 18), c.offsetHeight - 10);
  };
  const draw = () => {
    const card = (name) => diagram.querySelector(`.tcard[data-table="${CSS.escape(name)}"]`);
    let maxX = 0, maxY = 0;
    for (const c of diagram.querySelectorAll(".tcard")) { maxX = Math.max(maxX, c.offsetLeft + c.offsetWidth); maxY = Math.max(maxY, c.offsetTop + c.offsetHeight); }
    const svg = $("#lines");
    svg.setAttribute("width", maxX + 40); svg.setAttribute("height", maxY + 40);
    svg.innerHTML = schema.relationships.map((r) => {
      const a = card(r.fromTable), b = card(r.toTable);
      if (!a || !b) return "";
      const ac = { x: a.offsetLeft + a.offsetWidth / 2, y: rowY(a, r.fromColumn) }, bc = { x: b.offsetLeft + b.offsetWidth / 2, y: rowY(b, r.toColumn) };
      const ax = ac.x < bc.x ? a.offsetLeft + a.offsetWidth : a.offsetLeft, bx = ac.x < bc.x ? b.offsetLeft : b.offsetLeft + b.offsetWidth;
      const both = r.crossFilteringBehavior === "BothDirections";
      const many = r.cardinality.startsWith("Many") ? "*" : "1", one = r.cardinality.endsWith("One") ? "1" : "*";
      const dir = ax < bx ? 1 : -1;
      return `<line x1="${ax}" y1="${ac.y}" x2="${bx}" y2="${bc.y}" class="${r.isActive ? "" : "inactive"} ${both ? "both" : ""}"><title>${esc(`${r.fromTable}[${r.fromColumn}] → ${r.toTable}[${r.toColumn}]`)}</title></line>
        <text x="${ax + dir * 8}" y="${ac.y - 6}" text-anchor="${dir > 0 ? "start" : "end"}">${many}</text>
        <text x="${bx - dir * 8}" y="${bc.y - 6}" text-anchor="${dir > 0 ? "end" : "start"}">${one}</text>`;
    }).join("");
  };
  draw();
  diagram.querySelectorAll(".tcard ul").forEach((ul) => (ul.onscroll = draw));
  for (const c of diagram.querySelectorAll(".tcard")) {
    c.querySelector("header").onpointerdown = (e) => {
      const sx = e.clientX - c.offsetLeft, sy = e.clientY - c.offsetTop;
      const move = (ev) => { c.style.left = `${Math.max(0, ev.clientX - sx)}px`; c.style.top = `${Math.max(0, ev.clientY - sy)}px`; draw(); };
      const up = () => {
        document.removeEventListener("pointermove", move);
        saved[c.dataset.table] = { x: c.offsetLeft, y: c.offsetTop };
        localStorage.setItem(key, JSON.stringify(saved));
      };
      document.addEventListener("pointermove", move);
      document.addEventListener("pointerup", up, { once: true });
    };
  }
}

// ---- data

async function renderData(target, schema, write) {
  const params = new URLSearchParams(location.search);
  const table = schema.tables.find((t) => t.name === params.get("table")) ?? schema.tables.find((t) => t.measures.length && t.rows) ?? schema.tables.find((t) => t.rows) ?? schema.tables[0];
  if (!table) { target.innerHTML = `<p class="muted">The model has no tables.</p>`; return; }
  const skip = Math.max(0, Number(params.get("skip") ?? 0));
  const top = 100;
  const page = await api(`/_emulator/models/${schema.id}/tables/${encodeURIComponent(table.name)}/rows?top=${top}&skip=${skip}`);
  const link = (t, s = 0) => `?tab=data&table=${encodeURIComponent(t)}${s ? `&skip=${s}` : ""}`;
  target.innerHTML = html`
    <div class="actions" style="margin-bottom:.8rem;align-items:center">
      <div class="chips">${schema.tables.map((t) => `<a class="chip ${t.name === table.name ? "on" : ""}" style="${t.name === table.name ? "background:var(--top);color:#fff;border-color:var(--top)" : ""}" href="${link(t.name)}" data-link>${esc(t.name)} <span class="k">${n0.format(t.rows)}</span></a>`).join("")}</div>
      <span class="spacer"></span>
      <a class="btn" href="/_emulator/models/${schema.id}/tables/${encodeURIComponent(table.name)}/csv" download>Download CSV</a>
      ${write ? `<label class="btn">Replace from CSV<input type="file" id="csv" accept=".csv,text/csv" hidden></label>` : ""}
    </div>
    <div class="data-wrap">
      <table class="grid">
        <thead><tr>${page.columns.map((c) => `<th title="${esc(c.dataType)}">${esc(c.name)}</th>`).join("")}</tr></thead>
        <tbody>${page.rows.map((r) => `<tr>${r.map((v, i) => { const f = format(v, page.columns[i].name); return `<td class="${f.cls}">${esc(f.text)}</td>`; }).join("")}</tr>`).join("")}</tbody>
      </table>
    </div>
    <div class="pager">
      <span class="muted">Rows ${page.total ? skip + 1 : 0}–${Math.min(skip + top, page.total)} of ${n0.format(page.total)}</span>
      ${skip > 0 ? `<a class="btn" href="${link(table.name, Math.max(0, skip - top))}" data-link>Previous</a>` : ""}
      ${skip + top < page.total ? `<a class="btn" href="${link(table.name, skip + top)}" data-link>Next</a>` : ""}
    </div>`;
  const csv = $("#csv");
  if (csv) csv.onchange = async (e) => {
    const file = e.target.files[0];
    if (!file) return;
    try {
      const r = await api(`/_emulator/models/${schema.id}/tables/${encodeURIComponent(table.name)}/csv`, { method: "POST", headers: { "content-type": "text/csv" }, body: await file.text() });
      toast(`${r.table}: ${n0.format(r.rows)} rows from ${file.name}`);
      render();
    } catch (err) { toast(err.message, true); }
  };
}

// ---- DAX

const examples = (schema) => {
  const fact = schema.tables.find((t) => t.measures.length) ?? schema.tables[0];
  const measures = schema.tables.flatMap((t) => t.measures.map((m) => m.name));
  const dims = schema.tables.filter((t) => t !== fact && !t.isHidden);
  const groupBy = dims.flatMap((t) => t.columns.filter((c) => !c.isHidden && c.dataType === "String").slice(0, 1).map((c) => `'${t.name}'[${c.name}]`)).slice(0, 1);
  const m = measures.slice(0, 3).map((x) => `"${x}", [${x}]`).join(", ");
  return [
    ["Every measure", `EVALUATE\nROW(${measures.map((x) => `"${x}", [${x}]`).join(", ") || `"Rows", COUNTROWS('${fact?.name}')`})`],
    ["Measures by a column", groupBy.length && m ? `EVALUATE\nSUMMARIZECOLUMNS(\n    ${groupBy[0]},\n    ${m}\n)\nORDER BY ${groupBy[0]}` : null],
    ["Top 10 rows", fact ? `EVALUATE\nTOPN(10, '${fact.name}')` : null],
    ["Define a query measure", measures[0] ? `DEFINE\n    MEASURE '${fact.name}'[Share] = DIVIDE([${measures[0]}], CALCULATE([${measures[0]}], ALL('${fact.name}')))\nEVALUATE\nROW("${measures[0]}", [${measures[0]}], "Share", [Share])` : null],
  ].filter(([, q]) => q);
};

function renderDax(target, ws, schema) {
  const key = `fabric-dax:${schema.id}`;
  const ex = examples(schema);
  target.innerHTML = html`
    <div class="dax">
      <div class="card fields">
        ${schema.tables.map((t) => html`
          <details ${t.measures.length ? "open" : ""}><summary>${esc(t.name)}</summary>
            ${t.measures.map((m) => `<button class="m" data-ins="[${esc(m.name)}]" title="${esc(m.expression)}">Σ ${esc(m.name)}</button>`).join("")}
            ${t.columns.map((c) => `<button data-ins="'${esc(t.name)}'[${esc(c.name)}]" title="${esc(c.dataType)}">${esc(c.name)}</button>`).join("")}
          </details>`).join("")}
      </div>
      <div>
        <textarea class="editor" id="query" spellcheck="false" aria-label="DAX query"></textarea>
        <div class="run-bar">
          <button class="btn primary" id="run">Run <span class="muted" style="color:#c3ccd9">Ctrl+Enter</span></button>
          <select id="examples" class="btn"><option value="">Examples…</option>${ex.map(([label], i) => `<option value="${i}">${esc(label)}</option>`).join("")}</select>
          <span class="result-meta" id="meta"></span>
        </div>
        <div id="result"></div>
      </div>
    </div>`;
  const editor = $("#query");
  editor.value = localStorage.getItem(key) ?? ex[1]?.[1] ?? ex[0]?.[1] ?? "EVALUATE\n";
  editor.onkeydown = (e) => {
    if ((e.ctrlKey || e.metaKey) && e.key === "Enter") { e.preventDefault(); run(); }
    if (e.key === "Tab") { e.preventDefault(); editor.setRangeText("    ", editor.selectionStart, editor.selectionEnd, "end"); }
  };
  target.querySelectorAll("[data-ins]").forEach((b) => (b.onclick = () => { editor.setRangeText(b.dataset.ins, editor.selectionStart, editor.selectionEnd, "end"); editor.focus(); }));
  $("#examples").onchange = (e) => { if (e.target.value !== "") { editor.value = ex[Number(e.target.value)][1]; e.target.value = ""; run(); } };
  $("#run").onclick = run;

  async function run() {
    localStorage.setItem(key, editor.value);
    const meta = $("#meta"), result = $("#result");
    meta.textContent = "Running…";
    const started = performance.now();
    try {
      const body = await api(`/v1.0/myorg/groups/${ws.id}/datasets/${schema.id}/executeQueries`,
        json({ queries: [{ query: editor.value }], serializerSettings: { includeNulls: true } }));
      const ms = Math.round(performance.now() - started);
      const res = body.results[0];
      if (res.error) throw new ApiError(400, res.error.message ?? res.error.code, res);
      const rows = res.tables[0]?.rows ?? [];
      const cols = rows.length ? Object.keys(rows[0]) : [];
      meta.textContent = `${n0.format(rows.length)} row${rows.length === 1 ? "" : "s"} · ${ms} ms`;
      result.innerHTML = rows.length
        ? html`<div class="data-wrap"><table class="grid"><thead><tr>${cols.map((c) => `<th>${esc(c)}</th>`).join("")}</tr></thead>
            <tbody>${rows.slice(0, 2000).map((r) => `<tr>${cols.map((c) => { const f = format(r[c], c); return `<td class="${f.cls}">${esc(f.text)}</td>`; }).join("")}</tr>`).join("")}</tbody></table></div>
            ${rows.length > 2000 ? `<p class="muted">Showing the first 2,000 rows.</p>` : ""}`
        : `<p class="muted">The query returned no rows.</p>`;
    } catch (e) {
      meta.textContent = "";
      result.innerHTML = html`<div class="notice bad"><b>Query failed</b><pre class="err">${esc(e.message)}</pre></div>`;
    }
  }
  run();
}

// ---- measures

async function renderMeasures(target, schema) {
  target.innerHTML = `<p class="muted">Evaluating…</p>`;
  const values = await api(`/_emulator/models/${schema.id}/evaluate`, { method: "POST" });
  const expr = new Map(schema.tables.flatMap((t) => t.measures.map((m) => [m.name, m.expression])));
  target.innerHTML = values.length
    ? html`<p class="muted" style="margin-top:0">Every measure over the whole model, no filters.</p><div class="measures">${values.map((v) => {
        const f = format(v.value, v.measure + (expr.get(v.measure) ?? ""));
        return html`<div class="card measure-tile ${v.error ? "err" : ""}"><span>${esc(v.table)} · ${esc(v.measure)}</span><b>${v.error ? esc(v.error) : esc(f.text)}</b><code>${esc(expr.get(v.measure))}</code></div>`;
      }).join("")}</div>`
    : `<p class="muted">The model has no measures.</p>`;
}

// ---- connect

function renderConnect(target, ws, schema) {
  const origin = location.origin;
  const base = `${origin}/v1.0/myorg`;
  const url = `${base}/groups/${ws.id}/datasets/${schema.id}/executeQueries`;
  target.innerHTML = html`
    <div class="card" style="padding:1.1rem 1.3rem">
      <dl class="kv">
        <dt>Power BI REST</dt><dd>${esc(base)}</dd>
        <dt>Fabric REST</dt><dd>${esc(origin)}/v1</dd>
        <dt>Workspace id</dt><dd>${esc(ws.id)}</dd>
        <dt>Dataset id</dt><dd>${esc(schema.id)}</dd>
        <dt>Token scope</dt><dd>https://analysis.windows.net/powerbi/api/.default</dd>
        <dt>MCP server</dt><dd>${esc(origin)}/mcp</dd>
      </dl>
    </div>
    <div class="section">
      <h2>From an app</h2>
      <p class="muted">An AppHost hands these to an app with <code>.WithReference(model)</code> as <code>POWERBI_API_URL</code>, <code>POWERBI_WORKSPACE_ID</code> and <code>POWERBI_DATASET_ID</code>. Published, the same variables point at api.powerbi.com.</p>
      <pre class="snippet">curl -X POST "${esc(url)}" \\
  -H "Authorization: Bearer $TOKEN" -H "Content-Type: application/json" \\
  -d '{"queries":[{"query":"EVALUATE ROW(\\"Rows\\", COUNTROWS('${esc(schema.tables[0]?.name ?? "Table")}'))"}]}'</pre>
      <p class="muted">${state.me.tenant ? "The token comes from the tenant emulator: a managed identity, client credentials or a person's sign-in, with the Power BI audience. The caller must be a member of this workspace." : "No tenant is attached, so no token is needed."}</p>
    </div>`;
}

// ---- fill data

function fillDialog(ws, schema) {
  const dialog = $("#dialog");
  const csv = schema.tables.filter((t) => t.source === "csv").map((t) => t.name);
  dialog.innerHTML = html`
    <form method="dialog">
      <h2>Fill ${esc(schema.name)} with data</h2>
      <p>Deterministic and fictional: the same seed gives the same rows. Dimensions are sized to the fact rows, keys line up, dates follow the date table.</p>
      <label for="rows">Fact rows</label><input type="number" id="rows" value="5000" min="1" max="1000000">
      <label for="seed">Seed</label><input type="number" id="seed" value="42">
      ${csv.length ? html`<label class="check"><input type="checkbox" id="all"> Also replace the tables loaded from CSV (${esc(csv.join(", "))})</label>` : ""}
      <div id="msg"></div>
      <div class="foot">
        ${schema.resettable ? `<button class="btn" id="reset">Reset to the AppHost's seed</button><span class="spacer"></span>` : ""}
        <button class="btn" value="cancel">Cancel</button>
        <button class="btn primary" id="go">Generate</button>
      </div>
    </form>`;
  $("#go").onclick = async (e) => {
    e.preventDefault();
    $("#go").disabled = true;
    try {
      await api(`/_emulator/models/${schema.id}/generate`, json({ rows: Number($("#rows").value), seed: Number($("#seed").value), all: $("#all")?.checked ?? false }));
      dialog.close();
      toast("Data generated");
      render();
    } catch (err) { $("#msg").innerHTML = `<div class="notice bad" style="margin-top:.8rem">${esc(err.message)}</div>`; $("#go").disabled = false; }
  };
  const reset = $("#reset");
  if (reset) reset.onclick = async (e) => {
    e.preventDefault();
    try {
      await api(`/_emulator/models/${schema.id}/reset`, { method: "POST" });
      dialog.close();
      toast("Back to the AppHost's seed");
      render();
    } catch (err) { $("#msg").innerHTML = `<div class="notice bad" style="margin-top:.8rem">${esc(err.message)}</div>`; }
  };
  dialog.showModal();
}

render();
