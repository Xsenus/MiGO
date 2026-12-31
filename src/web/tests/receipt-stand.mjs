// Called only by the disposable D5 probe, from src/web after the production build.
// No database access, application passwords, browser storage or external services.
import assert from "node:assert/strict";
import { randomBytes } from "node:crypto";
import { readFileSync } from "node:fs";
import { createServer } from "node:http";
import next from "next";

const fresh = () => randomBytes(32).toString("hex");
async function run({ api, proofs, booking }) {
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
    const page = await fetch(url, { headers: { cookie: cookie(0) }, redirect: "error" });
    assert.equal(page.status, 200);
    const html = await page.text();
    assert.ok(html.includes("Мои квитанции") && html.includes(bindings[0][1]));
    for (const hidden of [booking, bindings[0][0], bindings[0][2], ...bindings[1], ...bindings[2]])
      assert.ok(!html.includes(hidden));
    const anonymous = await (await fetch(url)).text();
    assert.ok(!anonymous.includes("Поиск брони") && !anonymous.includes(bindings[0][1]));

    async function read(i, request, status = 200, changes = {}) {
      const response = await fetch(url + "/read", {
        method: "POST", redirect: "error", body: JSON.stringify(request),
        headers: { origin, cookie: cookie(i), "content-type": "application/json",
          "x-migo-view": bindings[i][1], ...changes },
      });
      assert.equal(response.status, status);
      assert.match(response.headers.get("cache-control"), /no-store/);
      const body = await response.json();
      if (status !== 200) assert.deepEqual(body, {});
      return body;
    }
    const start = "2044-01-15T09:05:00.000000+01:00";
    const expected = { receipt: {
      booking, court: 1, start, end: "2044-01-15T09:50:00.000000+01:00", withCoach: true,
      zone: "Europe/Berlin", currency: "XXX", minorUnits: "1100",
    } };
    const time = [1, start];
    const found = await read(0, time);
    assert.deepEqual(found, expected);
    assert.deepEqual(await read(0, [found.receipt.booking]), expected);
    for (const input of [[1, start.replace("+01", "+02")], [2, start]])
      assert.deepEqual(await read(0, input), { receipt: null });
    for (const i of [1, 2]) {
      assert.deepEqual(await read(i, [booking]), { receipt: null });
      assert.deepEqual(await read(i, time), { receipt: null });
    }
    await read(0, { booking, actor: "fixture-a" }, 400);
    await read(0, time, 404, { origin: "http://localhost" });
    await read(0, time, 404, { cookie: "" });
    await read(0, time, 404, { cookie: cookie(1) });
    assert.deepEqual(await read(0, time), expected);
  } finally {
    server.closeAllConnections();
    server.close();
    if (app) await app.close();
  }
}

try {
  await run(JSON.parse(readFileSync(0, "utf8")));
  process.stdout.write("\nD5_WEB_READ_OK\n");
} catch {
  // Never emit HTML, response bodies, bindings or assertion diffs to CI.
  process.exitCode = 1;
}
