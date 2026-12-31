import { readReply, readSites, validId, validLookup } from "../../../../../lib/receipt-history";
import { receiptStand } from "../../../../shell/receipt/stand";

function reply(status: number, body: object = {}) {
  return Response.json(body, { status, headers: { "Cache-Control": "private, no-store" } });
}

export async function POST(request: Request) {
  const h = request.headers;
  const run = receiptStand(h);
  const view = h.get("x-club-view");
  if (!run || h.get("origin") !== run.origin || new URL(request.url).search ||
      h.get("content-type") !== "application/json" || !view || !/^[0-9a-f]{32}$/.test(view)) return reply(404);
  const name = "migo-staff-" + run.web + "=";
  const matches = (h.get("cookie") ?? "").split(";").map(s => s.trim()).filter(s => s.startsWith(name));
  const device = matches[0]?.slice(name.length);
  if (matches.length !== 1 || !device || !/^[0-9a-f]{32}$/.test(device)) return reply(404);
  const length = Number(h.get("content-length"));
  if (!(length > 0 && length <= 192)) return reply(400);
  const site = h.get("x-migo-site");
  const lookup: unknown = await request.json().catch(() => null);
  const listing = site === null && Array.isArray(lookup) && lookup.length === 0;
  if (!listing && (!validId(site) || !validLookup(lookup))) return reply(400);
  try {
    const response = await fetch("http://127.0.0.1:" + run.api + "/local/club/staff/receipts", {
      method: "POST", cache: "no-store", redirect: "error",
      signal: AbortSignal.any([request.signal, AbortSignal.timeout(7000)]),
      headers: { "Content-Type": "application/json", "X-Club-Key": run.key, "X-Club-Staff": device,
        "X-Club-View": view, ...(site && { "X-MiGO-Site": site }) },
      body: JSON.stringify(lookup),
    });
    if (response.status === 403) return reply(404);
    if (response.status === 400) return reply(400);
    if (response.status !== 200) return reply(503);
    const data: unknown = await response.json();
    if (listing) return reply(200, { sites: readSites(data) });
    return validLookup(lookup) ? reply(200, { receipt: readReply(data, lookup) }) : reply(400);
  } catch {
    return reply(503);
  }
}
