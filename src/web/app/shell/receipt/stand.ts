import "server-only";

// This private launcher uses the SAME staff gateway, port, cookie and D2 issuer
// for the cabinet and its receipts. Never project a LocalClub profile into a second database.
export function receiptStand(headers: Pick<Headers, "get">) {
  const { CLUB_MODE, CLUB_KEY: key, CLUB_WEB_PORT: web, CLUB_API_PORT: api } = process.env;
  const port = (s?: string) => !!s && /^[1-9]\d{0,4}$/.test(s) && Number(s) <= 65535;
  const host = "127.0.0.1:" + web;
  if (CLUB_MODE !== "staff" || !port(web) || !port(api) || web === api ||
      process.env.MIGO_D5_WEB !== web || process.env.MIGO_D5_API !== api ||
      !key || !/^[0-9a-f]{64}$/.test(key) || headers.get("host") !== host) return null;
  const lessons = process.env.MIGO_D5_LESSONS === web;
  return { api, web, key, origin: "http://" + host, lessons,
    confirm: lessons && process.env.MIGO_D5_CONFIRM === web };
}

export function readResponse(status: number, body: object = {}) {
  return Response.json(body, { status, headers: { "Cache-Control": "private, no-store" } });
}

export function readAccess(request: Request, lessons: boolean) {
  const h = request.headers;
  const run = receiptStand(h);
  const view = h.get("x-club-view");
  if (!run || run.lessons !== lessons || h.get("origin") !== run.origin || new URL(request.url).search ||
      h.get("content-type") !== "application/json" || !view || !/^[0-9a-f]{32}$/.test(view)) return readResponse(404);
  const name = "migo-staff-" + run.web + "=";
  const matches = (h.get("cookie") ?? "").split(";").map(s => s.trim()).filter(s => s.startsWith(name));
  const device = matches[0]?.slice(name.length);
  if (matches.length !== 1 || !device || !/^[0-9a-f]{32}$/.test(device)) return readResponse(404);
  const length = Number(h.get("content-length"));
  if (!(length > 0 && length <= 192)) return readResponse(400);
  return { run, view, device };
}
