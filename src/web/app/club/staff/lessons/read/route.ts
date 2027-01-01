import { readLessons, validLessonClaim } from "../../../../../lib/receipt-history";
import { readAccess, readResponse as reply } from "../../../../shell/receipt/stand";

export async function POST(request: Request) {
  const access = readAccess(request, true);
  if (access instanceof Response) return access;
  const { run, view, device } = access;
  const input: unknown = await request.json().catch(() => null);
  if (request.headers.has("x-migo-site") ||
      !(Array.isArray(input) && input.length === 0) && !validLessonClaim(input)) return reply(400);
  try {
    const response = await fetch("http://127.0.0.1:" + run.api + "/local/club/staff/lessons", {
      method: "POST", cache: "no-store", redirect: "error",
      signal: AbortSignal.any([request.signal, AbortSignal.timeout(7000)]),
      headers: { "Content-Type": "application/json", "X-Club-Key": run.key, "X-Club-Staff": device, "X-Club-View": view },
      body: JSON.stringify(input),
    });
    if (response.status === 403) return reply(404);
    if (response.status === 400 || response.status === 409) return reply(response.status);
    if (response.status !== 200) return reply(503);
    return reply(200, readLessons(await response.json(), validLessonClaim(input) ? input : undefined));
  } catch {
    return reply(503);
  }
}
