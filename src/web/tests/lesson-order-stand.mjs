// Started only for the existing West operation on the disposable source database.
import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import { withReceiptStand } from "./receipt-host.mjs";

// A numeric checkpoint is safe to report even when an assertion contains a private reply.
let step = 0;
let expectedStatus = false;
let actual = 0;

async function run({ api, key, code }) {
  await withReceiptStand(api, key, async ({ origin, home, cookieName }) => {
    const path = home + "/lessons";
    async function post(url, data, headers, status = 200) {
      step++;
      expectedStatus = false;
      actual = 0;
      const result = await fetch(url, {
        method: "POST", redirect: "error", body: JSON.stringify(data),
        headers: { origin, "content-type": "application/json", ...headers },
      });
      actual = result.status;
      assert.equal(result.status, status);
      expectedStatus = true;
      assert.match(result.headers.get("cache-control"), /no-store/);
      if (status !== 200) assert.deepEqual(await result.json(), {});
      return result;
    }
    const login = async () => {
      const reply = await post(home + "/data", { action: "login", code });
      const cookie = reply.headers.get("set-cookie").split(";")[0];
      const staff = await reply.json();
      assert.equal(staff.actor, "admin");
      assert.ok(cookie.startsWith(cookieName + "="));
      return { cookie, "x-club-view": staff.view };
    };
    const device = await login();
    const second = await login();
    const list = await (await post(path + "/read", [], device)).json();
    assert.equal(list.zone, "UTC");
    assert.equal(list.withCoach, true);
    assert.equal(list.currency, "XXX");
    assert.deepEqual(list.options.map(o => [o.minutes, o.minorUnits]), [[30, "1150"], [45, "1800"]]);
    const [short, row] = list.options;
    assert.equal(row.start, "2044-01-15T14:05:00.000000+00:00");
    assert.equal(row.end, "2044-01-15T14:50:00.000000+00:00");
    assert.equal(short.start, row.start);
    assert.notEqual(short.quote, row.quote);
    const claim = [row.quote, row.start, row.end, row.minutes, row.minorUnits];
    const confirm = ["confirm", ...claim];
    const lookup = ["lookup", ...claim];
    const url = path + "/booking";
    await post(url, confirm, device, 409);
    await post(url, lookup, device, 202);
    await post(url, ["other", ...claim], device, 400);
    await post(url, [...confirm, "key"], device, 400);
    await post(url, confirm, { ...device, "x-migo-site": "1" }, 400);
    await post(url, confirm, { ...device, origin: "http://127.0.0.1:1" }, 404);
    const checked = await (await post(path + "/read", claim, device)).json();
    assert.deepEqual(checked.options, [row]);
    assert.deepEqual(checked.calculation, { basePrice: "1950", discount: "150",
      parts: [{ hourlyRate: "2600", durationTicks: "27000000000" }] });
    await post(url, confirm, second, 409);
    await post(url, [...confirm.slice(0, -1), "1950"], device, 409);
    // Discard the first response. Only the exact selection can recover the receipt.
    const committed = await post(url, confirm, device);
    await committed.body.cancel();
    await post(url, lookup, second, 404);
    await post(url, [...lookup.slice(0, -1), "1950"], device, 404);
    const found = await (await post(url, lookup, device)).json();
    assert.match(found.booking, /^[a-f0-9]{8}(?:-[a-f0-9]{4}){3}-[a-f0-9]{12}$/);
    assert.deepEqual(found, { booking: found.booking, choice: row, venue: "Запад",
      zone: "UTC", court: 1, withCoach: true });
    assert.deepEqual(await (await post(url, confirm, device)).json(), found);
    assert.deepEqual((await (await post(path + "/read", [], device)).json()).options, []);
    for (const login of [device, second]) {
      await post(home + "/data", { action: "logout" }, login);
      await post(url, lookup, login, 404);
    }
  }, true, true);
}

try {
  await run(JSON.parse(readFileSync(0, "utf8")));
  process.stdout.write("\nD5_WEB_ORDER_OK\n");
} catch {
  // Do not surface response bodies, login data or any credentials in the workflow.
  process.stdout.write("\nD5_WEB_ORDER_FAIL " + step + " " + actual + " " + Number(expectedStatus) + "\n");
  process.exitCode = 1;
}
