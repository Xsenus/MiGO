import { lessonToken, readLessonReceipt, validLessonClaim } from "../../../../../lib/receipt-history";
import { readAccess, readResponse as reply } from "../../../../shell/receipt/stand";

export async function POST(request: Request) {
  const access = readAccess(request, true);
  if (access instanceof Response) return access;
  const { run, view, device } = access;
  if (!run.confirm) return reply(404);
  const input: unknown = await request.json().catch(() => null);
  if (request.headers.has("x-migo-site") || !Array.isArray(input)) return reply(400);
  const [action, ...claim] = input;
  const recovery = request.headers.get("x-migo-recovery");
  if (recovery !== null && (action !== "lookup" || !lessonToken(recovery))) return reply(400);
  if ((action !== "confirm" && action !== "lookup") || !validLessonClaim(claim)) return reply(400);
  try {
    const response = await fetch("http://127.0.0.1:" + run.api + "/local/club/staff/lessons/" + action, {
      method: "POST", cache: "no-store", redirect: "error",
      signal: AbortSignal.any([request.signal, AbortSignal.timeout(7000)]),
      headers: { "Content-Type": "application/json", "X-Club-Key": run.key, "X-Club-Staff": device, "X-Club-View": view,
        ...(recovery ? { "X-MiGO-Recovery": recovery } : {}) },
      body: JSON.stringify(claim),
    });
    if (response.status === 403) return reply(404);
    if (response.status === 409 && action === "confirm") return reply(409);
    if (response.status === 202) return reply(202);
    if (response.status !== 200) return reply(503);
    return reply(200, readLessonReceipt(await response.json(), claim));
  } catch {
    return reply(503);
  }
}
