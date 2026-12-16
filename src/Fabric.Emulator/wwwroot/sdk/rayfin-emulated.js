// rayfin-emulated.js: an EMULATED stand-in for a Fabric app's connectors client, served by the Fabric emulator.
// It is not Microsoft's Rayfin SDK and calls no Microsoft service. It mirrors the one call a data app makes to a
// semantic model, with the result shape @microsoft/rayfin-connector-fabric-semanticmodel normalises to:
//
//   import { createClient } from "/apps/_sdk/rayfin-emulated.js";
//   const client = createClient();
//   const result = await client.connectors.salesModel.executeQuery({ query: "EVALUATE TOPN(10, Sales)" });
//   if (result.status === "success") { result.table.columns; result.table.rows; }   // rows are arrays aligned with columns
//   else { result.error.category; result.error.message; }                          // "api" | "query" | "overflow" | "network" | "unknown"
//
// The query runs as the person signed in to the emulator (the portal's cookie, same origin): they need Read and Build
// on the model. createClient({ appId, baseUrl, getToken }) overrides the app (default: from /apps/{appId}/ in the
// page's path), the origin, or sends a bearer token instead of the cookie.

export const emulated = true;

function appIdFromPath() {
  const m = location.pathname.match(/\/apps\/([^/]+)\//);
  return m ? decodeURIComponent(m[1]) : null;
}

function failure(category, message, extra = {}) {
  return { status: "error", error: { category, message, ...extra }, requestId: "" };
}

export function createClient(options = {}) {
  const appId = options.appId ?? appIdFromPath();
  const baseUrl = (options.baseUrl ?? "").replace(/\/$/, "");

  async function executeQuery(name, input) {
    if (!appId) return failure("unknown", "Could not tell which app this is: open it at /apps/{id}/ or pass createClient({ appId }).");
    if (!input || typeof input.query !== "string") return failure("query", "executeQuery needs { query: \"EVALUATE …\" }.");
    const headers = { "Content-Type": "application/json" };
    if (options.getToken) {
      const token = await options.getToken();
      if (token) headers.Authorization = token.startsWith("Bearer ") ? token : `Bearer ${token}`;
    }
    let res;
    try {
      res = await fetch(`${baseUrl}/apps/${encodeURIComponent(appId)}/connectors/${encodeURIComponent(name)}/executeQuery`, {
        method: "POST", credentials: "same-origin", headers, body: JSON.stringify(input),
      });
    } catch (e) {
      return failure("network", String(e?.message ?? e));
    }
    let body = null;
    try { body = await res.json(); } catch { /* not JSON */ }
    if (body && (body.status === "success" || body.status === "error")) return body;
    if (res.status === 401) return failure("api", "Not signed in.", { code: "Unauthorized", recoveryHint: "Sign in again." });
    return failure("unknown", `The emulator answered ${res.status} without a result.`);
  }

  const connectors = new Proxy({}, {
    get(_, name) {
      if (typeof name !== "string" || name === "then") return undefined;
      return { executeQuery: (input) => executeQuery(name, input) };
    },
  });
  return { connectors, emulated: true };
}

export default { createClient, emulated };
