import { readReply, validId, validLookup } from "../../../../lib/receipt-history";
import { stand } from "../stand";

function reply(status: number, body: object = {}) {
  return Response.json(body, { status, headers: { "Cache-Control": "private, no-store" } });
}

export async function POST(request: Request) {
  const h = request.headers;
  const run = stand(h);
  if (!run || h.get("origin") !== run.origin || h.get("x-migo-view") !== run.view ||
      new URL(request.url).search || h.get("content-type") !== "application/json") return reply(404);
  const length = Number(h.get("content-length"));
  const site = h.get("x-migo-site");
  if (!validId(site) || !(length > 0 && length <= 192)) return reply(400);
  const lookup: unknown = await request.json().catch(() => null);
  if (!validLookup(lookup)) return reply(400);
  try {
    const response = await fetch("http://127.0.0.1:" + run.api + "/_proof/history", {
      method: "POST", cache: "no-store", redirect: "error",
      signal: AbortSignal.any([request.signal, AbortSignal.timeout(7000)]),
      headers: { "Content-Type": "application/json", "X-MiGO-Proof": run.proof, "X-MiGO-Site": site },
      body: JSON.stringify(lookup),
    });
    if (response.status === 400) return reply(400);
    if (response.status !== 200) return reply(503);
    return reply(200, { receipt: readReply(await response.json(), lookup) });
  } catch {
    return reply(503);
  }
}
