// The disposable runner binds both processes to 127.0.0.1. No browser-supplied URL,
// forwarding headers, credentials, or query parameters reach the private API.
export async function forwardLocal(request: Request, path: "/local/club" | "/local/club/report" | "/local/club/play" | "/local/club/lines") {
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
    const upstream = await fetch("http://127.0.0.1:" + api + path, {
      method: "POST",
      body: await request.text(),
      headers: { "Content-Type": "application/json", "X-Club-Key": key },
      cache: "no-store",
      redirect: "error",
      signal: AbortSignal.timeout(8500),
    });
    if (upstream.status >= 500) throw new Error("unavailable");
    return Response.json(await upstream.json(), {
      status: upstream.status,
      headers: { "Cache-Control": "no-store" },
    });
  } catch {
    return Response.json({ error: "unavailable" }, { status: 503 });
  }
}
