import { readReply, readSites, validId, validLookup } from "../../../../../lib/receipt-history";
import { readAccess, readResponse as reply } from "../../../../shell/receipt/stand";

export async function POST(request: Request) {
  const access = readAccess(request, false);
  if (access instanceof Response) return access;
  const { run, view, device } = access;
  const site = request.headers.get("x-migo-site");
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
