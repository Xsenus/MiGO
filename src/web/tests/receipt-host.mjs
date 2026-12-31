// Run from the production build in src/web, in a disposable process only.
import assert from "node:assert/strict";
import { randomBytes } from "node:crypto";
import { createServer } from "node:http";
import next from "next";

const fresh = () => randomBytes(32).toString("hex");
export async function withReceiptStand(api, proofs, check) {
  const host = "127.0.0.1";
  assert.ok(Number.isInteger(api) && api > 0 && api < 65536 && proofs.length === 3);
  const bindings = proofs.map(proof => [fresh(), fresh(), proof]);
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
    process.env.MIGO_D5_API = String(api);
    process.env.MIGO_D5_BINDINGS = bindings.map(row => row.join(":")).join(",");
    app = next({ dev: false, hostname: host, port });
    await app.prepare();
    handler = app.getRequestHandler();

    const origin = "http://" + host + ":" + port;
    const url = origin + "/shell/receipt";
    const cookie = i => "migo-d5-" + port + "=" + bindings[i][0];
    await check({ bindings, origin, url, cookie });
  } finally {
    server.closeAllConnections();
    server.close();
    if (app) await app.close();
  }
}
