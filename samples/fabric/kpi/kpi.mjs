// A small KPI page over the sales model, in plain Node (no packages). It does what any app does against
// Power BI: get a token for https://analysis.windows.net/powerbi/api, then POST DAX to executeQueries.
// Under `aspire start` the AppHost points it at the Fabric emulator and the tenant emulator; published,
// the same code runs against api.powerbi.com.
import { createServer } from "node:http";

const api = process.env.POWERBI_API_URL;
const workspace = process.env.POWERBI_WORKSPACE_ID;
const dataset = process.env.POWERBI_DATASET_ID;
const scope = process.env.POWERBI_SCOPE ?? "https://analysis.windows.net/powerbi/api/.default";
const port = Number(process.env.PORT ?? 7482);

// Managed identity the App Service / Container Apps way, as ManagedIdentityCredential does it.
let cached;
async function token() {
  if (!process.env.IDENTITY_ENDPOINT) return null; // the emulator without a tenant needs none
  if (cached && cached.expires > Date.now() + 60_000) return cached.value;
  const resource = scope.replace(/\/\.default$/, "");
  const url = `${process.env.IDENTITY_ENDPOINT}?resource=${encodeURIComponent(resource)}&api-version=2019-08-01`
    + (process.env.AZURE_CLIENT_ID ? `&client_id=${process.env.AZURE_CLIENT_ID}` : "");
  const res = await fetch(url, { headers: { "X-IDENTITY-HEADER": process.env.IDENTITY_HEADER } });
  if (!res.ok) throw new Error(`token: ${res.status} ${await res.text()}`);
  const body = await res.json();
  cached = { value: body.access_token, expires: Number(body.expires_on) * 1000 };
  return cached.value;
}

async function dax(query) {
  const bearer = await token();
  const res = await fetch(`${api}/groups/${workspace}/datasets/${dataset}/executeQueries`, {
    method: "POST",
    headers: { "content-type": "application/json", ...(bearer ? { authorization: `Bearer ${bearer}` } : {}) },
    body: JSON.stringify({ queries: [{ query }], serializerSettings: { includeNulls: true } }),
  });
  const body = await res.json();
  if (!res.ok) throw new Error(body?.error?.pbi?.error?.details?.[0]?.detail?.value ?? body?.error?.message ?? JSON.stringify(body));
  return body.results[0].tables[0].rows;
}

const totals = `
EVALUATE
ROW("Revenue", [Revenue], "Margin %", [Margin %], "Orders", [Orders], "Avg order value", [Avg order value])`;

const byCompany = `
EVALUATE
SUMMARIZECOLUMNS(
    Company[Company], 'Date'[Year],
    "Revenue", [Revenue], "Margin %", [Margin %], "Orders", [Orders], "Avg order value", [Avg order value])
ORDER BY Company[Company], 'Date'[Year]`;

const topCustomers = `
EVALUATE
TOPN(5, SUMMARIZECOLUMNS(Customer[Customer], Customer[Country], "Revenue", [Revenue]), [Revenue], DESC)
ORDER BY [Revenue] DESC`;

const n0 = new Intl.NumberFormat("en-GB", { maximumFractionDigits: 0 });
const pct = new Intl.NumberFormat("en-GB", { style: "percent", maximumFractionDigits: 1 });
const esc = (s) => String(s ?? "").replace(/[&<>"]/g, (c) => ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;" })[c]);
const cell = (k, v) => k.includes("%") ? pct.format(v ?? 0) : /Year/.test(k) ? esc(v) : typeof v === "number" ? n0.format(v) : esc(v);
const strip = (k) => k.replace(/^.*\[(.*)\]$/, "$1");

function table(rows) {
  if (!rows.length) return "<p>No rows.</p>";
  const keys = Object.keys(rows[0]);
  return `<table><thead><tr>${keys.map((k) => `<th>${esc(strip(k))}</th>`).join("")}</tr></thead><tbody>${
    rows.map((r) => `<tr>${keys.map((k) => `<td class="${typeof r[k] === "number" ? "n" : ""}">${cell(k, r[k])}</td>`).join("")}</tr>`).join("")
  }</tbody></table>`;
}

async function page() {
  try {
    const [t] = await dax(totals);
    const tiles = Object.entries(t).map(([k, v]) => `<div class="tile"><span>${esc(strip(k))}</span><b>${cell(k, v)}</b></div>`).join("");
    return `<div class="tiles">${tiles}</div>
      <h2>By company and year</h2>${table(await dax(byCompany))}
      <h2>Top customers</h2>${table(await dax(topCustomers))}`;
  } catch (e) {
    return `<p class="error">${esc(e.message)}</p>`;
  }
}

createServer(async (req, res) => {
  if (req.url === "/healthz") { res.end("ok"); return; }
  if (req.url === "/api/kpis") {
    try {
      const [t] = await dax(totals);
      res.writeHead(200, { "content-type": "application/json" }).end(JSON.stringify(t));
    } catch (e) {
      res.writeHead(502, { "content-type": "application/json" }).end(JSON.stringify({ error: e.message }));
    }
    return;
  }
  res.writeHead(200, { "content-type": "text/html; charset=utf-8" }).end(`<!doctype html>
<html lang="en"><head><meta charset="utf-8"><title>Tangkraft KPIs</title>
<style>
  body { font: 15px/1.45 system-ui, sans-serif; margin: 2rem auto; max-width: 960px; color: #1d2433; padding: 0 1rem; }
  h1 { font-size: 1.4rem; margin: 0 0 .2rem } .sub { color: #667; margin: 0 0 1.5rem; font-size: .85rem }
  h2 { font-size: 1rem; margin: 2rem 0 .6rem }
  .tiles { display: grid; grid-template-columns: repeat(4, 1fr); gap: .8rem }
  .tile { border: 1px solid #dde1ea; border-radius: 8px; padding: .8rem 1rem } .tile span { color: #667; font-size: .8rem; display: block }
  .tile b { font-size: 1.5rem; font-weight: 600 }
  table { border-collapse: collapse; width: 100% } th, td { padding: .35rem .6rem; border-bottom: 1px solid #eef0f4; text-align: left }
  th { font-size: .8rem; color: #667; font-weight: 600 } td.n { text-align: right; font-variant-numeric: tabular-nums }
  .error { color: #a3271f; background: #fdf0ef; padding: .8rem 1rem; border-radius: 6px }
</style></head><body>
<h1>Tangkraft group KPIs</h1>
<p class="sub">DAX against ${esc(api)} · dataset ${esc(dataset)}</p>
${await page()}
</body></html>`);
}).listen(port, () => console.log(`KPI app on http://localhost:${port}`));
