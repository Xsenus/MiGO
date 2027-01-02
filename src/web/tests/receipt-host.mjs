// Run from the production build in src/web, in a disposable process only.
import assert from "node:assert/strict";
import { createServer } from "node:http";
import next from "next";

export async function withReceiptStand(api, key, check, lessons = false, confirm = false) {
  const host = "127.0.0.1";
  assert.ok(Number.isInteger(api) && api > 0 && api < 65536 && /^[a-f0-9]{64}$/.test(key));
  let handler;
  const server = createServer((req, res) => {
    if (!handler) return res.writeHead(404).end();
    handler(req, res);
  });
  let app;
  try {
    await new Promise((ok, fail) => server.once("error", fail).listen(0, host, ok));
    const { port } = server.address();
    process.env.MIGO_D5_WEB = String(port);
    if (lessons) process.env.MIGO_D5_LESSONS = String(port);
    else delete process.env.MIGO_D5_LESSONS;
    if (lessons && confirm) process.env.MIGO_D5_CONFIRM = String(port);
    else delete process.env.MIGO_D5_CONFIRM;
    process.env.MIGO_D5_API = String(api);
    process.env.CLUB_MODE = "staff";
    process.env.CLUB_KEY = key;
    process.env.CLUB_WEB_PORT = String(port);
    process.env.CLUB_API_PORT = String(api);
    app = next({ dev: false, hostname: host, port });
    await app.prepare();
    handler = app.getRequestHandler();

    const origin = "http://" + host + ":" + port;
    const home = origin + "/club/staff";
    await check({ origin, home, url: home + "/receipts", cookieName: "migo-staff-" + port });
  } finally {
    server.closeAllConnections();
    server.close();
    if (app) await app.close();
  }
}
