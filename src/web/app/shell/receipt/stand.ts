import "server-only";
import { readSites } from "../../../lib/receipt-history";

// Only the short-lived loopback runner supplies bindings. The cookie, public view
// and private proof are independent. Never accept a D2 identity or URL from a browser.
export function stand(headers: Pick<Headers, "get">) {
  const { MIGO_D5_WEB: web, MIGO_D5_API: api, MIGO_D5_BINDINGS: bindings } = process.env;
  const port = (s?: string) => !!s && /^[1-9]\d{0,4}$/.test(s) && Number(s) <= 65535;
  const host = "127.0.0.1:" + web;
  if (!port(web) || !port(api) || web === api || headers.get("host") !== host || !bindings) return null;
  const name = "migo-d5-" + web + "=";
  const cookies = (headers.get("cookie") ?? "").split(";").map(c => c.trim()).filter(c => c.startsWith(name));
  if (cookies.length !== 1) return null;
  const cookie = cookies[0].slice(name.length);
  const rows = bindings.split(",").map(row => row.split(":"));
  if (rows.some(row => row.length !== 3 || row.some(s => !/^[0-9a-f]{64}$/.test(s))) ||
      new Set(rows.flat()).size !== rows.length * 3) return null;
  const row = rows.find(([key]) => key === cookie);
  return row ? { api, origin: "http://" + host, view: row[1], proof: row[2] } : null;
}

// Only the server can request the complete list. A client search cannot supply an empty tuple.
export async function directory(run: NonNullable<ReturnType<typeof stand>>) {
  try {
    const response = await fetch("http://127.0.0.1:" + run.api + "/_proof/history", {
      method: "POST", cache: "no-store", redirect: "error", signal: AbortSignal.timeout(7000),
      headers: { "Content-Type": "application/json", "X-MiGO-Proof": run.proof },
      body: "[]",
    });
    if (response.status !== 200) return null;
    return readSites(await response.json());
  } catch {
    return null;
  }
}
