import { cookies } from "next/headers";

// The disposable runner binds both processes to 127.0.0.1. No browser-supplied URL,
// forwarding headers, or query parameters reach the private API.
type PairPath = "/local/club/staff/channel/settings" | "/local/club/staff/channel/request" | "/local/club/staff/channel/start" | "/local/club/staff/channel";
type ReviewPath = "/local/club/staff/history" | "/local/club/staff/dispute" | "/local/club/staff/notice" | "/local/club/staff/receipt" | "/local/club/receipt";
export async function forwardLocal(request: Request, path: PairPath | ReviewPath | "/local/club/coach-pay" | "/local/club/staff/recovery" | "/local/club/staff/reissue" | "/local/club/staff/devices" | "/local/club/staff/links" | "/local/club/staff" | "/local/club" | "/local/club/report" | "/local/club/play" | "/local/club/lines" | "/local/club/options" | "/local/club/people" | "/local/club/channels" | "/local/club/tariffs") {
  const { CLUB_KEY: key, CLUB_WEB_PORT: web, CLUB_API_PORT: api } = process.env;
  const host = "127.0.0.1:" + web;
  const headers = request.headers;
  if (!key || !web || !api || !/^\d{1,5}$/.test(api) ||
      headers.get("host") !== host || headers.get("origin") !== "http://" + host ||
      headers.get("content-type")?.split(";")[0] !== "application/json") {
    return Response.json({ error: "denied" }, { status: 404, headers: { "Cache-Control": "no-store" } });
  }

  const size = Number(headers.get("content-length"));
  if (!(size > 0 && size <= 4096)) return Response.json({ error: "invalid" }, { status: 400 });
  try {
    const jar = await cookies();
    const name = "migo-club-" + web;
    const token = jar.get(name)?.value ?? "";
    const staffName = "migo-staff-" + web;
    const staff = jar.get(staffName)?.value ?? "";
    const view = headers.get("x-club-view") ?? "";
    const opening = path === "/local/club/staff/channel/request";
    const loggingIn = path === "/local/club/staff/channel";
    const approving = path === "/local/club/staff/channel/start";
    const pair = headers.get("x-club-pair");
    const cookie = "migo-request-" + web;
    const asking = jar.get(cookie)?.value ?? "";
    if ((approving || loggingIn || (opening && pair !== null)) && !/^[1-9]\d{7}$/.test(pair ?? ""))
      return Response.json({ error: "invalid" }, { status: 400 });
    const upstream = await fetch("http://127.0.0.1:" + api + path, {
      method: "POST",
      body: await request.text(),
      headers: { "Content-Type": "application/json", "X-Club-Key": key,
        ...((loggingIn || opening || approving) && pair ? { "X-Club-Pair": pair } : {}),
        ...((loggingIn || opening) && /^[a-f0-9]{32}$/.test(asking) ? { "X-Club-Channel": asking } : {}),
        ...(/^[a-f0-9]{32}$/.test(staff) ? { "X-Club-Staff": staff } : {}),
        ...(/^[a-f0-9]{32}$/.test(view) ? { "X-Club-View": view } : {}),
        ...(/^[A-F0-9]{64}$/.test(token) ? { "X-Club-Session": token } : {}) },
      cache: "no-store",
      redirect: "error",
      signal: AbortSignal.timeout(8500),
    });
    if (upstream.status >= 500) throw new Error("unavailable");
    const device = upstream.headers.get("X-Club-Staff");
    if (opening && !pair && upstream.ok) {
      const handle = upstream.headers.get("X-Club-Channel");
      if (!handle || !/^[a-f0-9]{32}$/.test(handle)) throw new Error("unavailable");
      jar.set(cookie,handle,{ httpOnly:true, sameSite:"strict", path:"/club/staff/channel", maxAge:120 });
    }
    if ((loggingIn || path === "/local/club/staff") && upstream.ok && device && (device === "clear" || /^[a-f0-9]{32}$/.test(device))) {
      jar.set(staffName, device === "clear" ? "" : device, {
        httpOnly: true, sameSite: "strict", path: "/club", maxAge: device === "clear" ? 0 : 1800,
      });
    }
    const session = upstream.headers.get("X-Club-Session");
    if (path === "/local/club/options" && upstream.ok && session && (session === "clear" || /^[A-F0-9]{64}$/.test(session))) {
      jar.set(name, session === "clear" ? "" : session, {
        httpOnly: true, sameSite: "strict", path: "/club", maxAge: session === "clear" ? 0 : 1800,
      });
    }
    return Response.json(await upstream.json(), {
      status: upstream.status,
      headers: { "Cache-Control": "no-store" },
    });
  } catch {
    return Response.json({ error: "unavailable" }, { status: 503 });
  }
}
