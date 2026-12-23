import { cookies } from "next/headers";

// The disposable runner binds both processes to 127.0.0.1. No browser-supplied URL,
// forwarding headers, or query parameters reach the private API.
export async function forwardLocal(request: Request, path: "/local/club" | "/local/club/report" | "/local/club/play" | "/local/club/lines" | "/local/club/options" | "/local/club/people" | "/local/club/channels" | "/local/club/tariffs") {
  const { CLUB_KEY: key, CLUB_WEB_PORT: web, CLUB_API_PORT: api } = process.env;
  const host = "127.0.0.1:" + web;
  const headers = request.headers;
  if (!key || !web || !api || !/^\d{1,5}$/.test(api) ||
      headers.get("host") !== host || headers.get("origin") !== "http://" + host ||
      headers.get("content-type")?.split(";")[0] !== "application/json") {
    return Response.json({ error: "denied" }, { status: 404 });
  }

  const size = Number(headers.get("content-length"));
  if (!(size > 0 && size <= 4096)) return Response.json({ error: "invalid" }, { status: 400 });
  try {
    const jar = await cookies();
    const name = "migo-club-" + web;
    const token = jar.get(name)?.value ?? "";
    const upstream = await fetch("http://127.0.0.1:" + api + path, {
      method: "POST",
      body: await request.text(),
      headers: { "Content-Type": "application/json", "X-Club-Key": key,
        ...(/^[A-F0-9]{64}$/.test(token) ? { "X-Club-Session": token } : {}) },
      cache: "no-store",
      redirect: "error",
      signal: AbortSignal.timeout(8500),
    });
    if (upstream.status >= 500) throw new Error("unavailable");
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
