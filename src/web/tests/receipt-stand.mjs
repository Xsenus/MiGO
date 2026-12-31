// Called only by the disposable D5 probe, from src/web after the production build.
// No database access, application passwords, browser storage or external services.
import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import { withReceiptStand } from "./receipt-host.mjs";

async function run({ api, proofs, booking, keys }) {
  await withReceiptStand(api, proofs, async ({ bindings, origin, url, cookie }) => {
    for (const i of [0, 1, 2]) {
      const page = await fetch(url, { headers: { cookie: cookie(i) }, redirect: "error" });
      assert.equal(page.status, 200);
      assert.match(page.headers.get("cache-control"), /no-store/);
      const html = await page.text();
      const visible = i === 0 ? ["Берлин", "Новосибирск", keys[0], keys[1]] :
        i === 1 ? ["Запад", keys[2], "UTC"] : ["Нет доступных площадок"];
      for (const text of ["Мои квитанции", ...visible]) assert.ok(html.includes(text));
      for (const hidden of [booking, ...keys.filter(k => !visible.includes(k)),
        ...bindings.flatMap(([cookie, view, proof], n) => n === i ? [cookie, proof] : [cookie, view, proof])])
        assert.ok(!html.includes(hidden));
      if (i === 2) assert.ok(!html.includes("Поиск брони"));
    }
    const anonymous = await (await fetch(url)).text();
    assert.ok(!anonymous.includes("Поиск брони") && !anonymous.includes(bindings[0][1]));

    async function read(i, request, status = 200, changes = {}) {
      const response = await fetch(url + "/read", {
        method: "POST", redirect: "error", body: JSON.stringify(request),
        headers: { origin, cookie: cookie(i), "content-type": "application/json",
          "x-migo-view": bindings[i][1], "x-migo-site": keys[0], ...changes },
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
    assert.deepEqual(await read(0, [1, start.replace("+01", "+02")]), { receipt: null });
    await read(0, [2, start], 400);
    await read(0, [], 400);
    await read(0, time, 400, { "x-migo-site": "" });
    assert.deepEqual(await read(0, [booking], 200, { "x-migo-site": keys[1] }), { receipt: null });
    assert.deepEqual(await read(0, [1, start.replace("+01", "+07")], 200, { "x-migo-site": keys[1] }),
      { receipt: null });
    assert.deepEqual(await read(0, [booking], 200, { "x-migo-site": keys[2] }), { receipt: null });
    assert.deepEqual(await read(1, [booking], 200, { "x-migo-site": keys[2] }), { receipt: null });
    for (const i of [1, 2]) {
      assert.deepEqual(await read(i, [booking]), { receipt: null });
      assert.deepEqual(await read(i, time), { receipt: null });
    }
    await read(0, { booking, actor: "fixture-a" }, 400);
    await read(0, time, 404, { origin: "http://localhost" });
    await read(0, time, 404, { cookie: "" });
    await read(0, time, 404, { cookie: cookie(1) });
    assert.deepEqual(await read(0, time), expected);
  });
}

try {
  await run(JSON.parse(readFileSync(0, "utf8")));
  process.stdout.write("\nD5_WEB_READ_OK\n");
} catch {
  // Never emit HTML, response bodies, bindings or assertion diffs to CI.
  process.exitCode = 1;
}
