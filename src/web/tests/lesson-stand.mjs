// Launched by the D5 pre-booking probe with disposable D2 accounts on stdin.
import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import { withReceiptStand } from "./receipt-host.mjs";

async function run({ api, key, codes }) {
  await withReceiptStand(api, key, async ({ origin, home, url, cookieName }) => {
    const post = async (target, payload, headers, status = 200) => {
      const result = await fetch(target, {
        method: "POST", redirect: "error", body: JSON.stringify(payload),
        headers: { origin, "content-type": "application/json", ...headers },
      });
      assert.equal(result.status, status);
      assert.match(result.headers.get("cache-control"), /no-store/);
      return result;
    };
    const devices = [];
    // The third device signs in as the same staff member as the first one.
    for (const code of [...codes, codes[0]]) {
      const reply = await post(home + "/data", { action: "login", code });
      const cookie = reply.headers.get("set-cookie").split(";")[0];
      assert.ok(cookie.startsWith(cookieName + "="));
      const account = await reply.json();
      assert.equal(account.actor, "admin");
      assert.match(account.view, /^[a-f0-9]{32}$/);
      devices.push({ cookie, "x-club-view": account.view });
    }
    const [a, b, second] = devices;
    assert.notEqual(a["x-club-view"], second["x-club-view"]);
    const path = home + "/lessons";
    const html = await fetch(path, { headers: a, redirect: "error" });
    assert.equal(html.status, 200);
    assert.match(html.headers.get("cache-control"), /no-store/);
    const markup = await html.text();
    for (const value of [key, ...codes, ...devices.flatMap(d => [d.cookie.split("=")[1], d["x-club-view"]]),
      "Берлин", "Запад"]) assert.ok(!markup.includes(value));

    const read = async (headers, body = [], status = 200) => {
      const reply = await post(path + "/read", body, headers, status);
      const data = await reply.json();
      if (status !== 200) assert.deepEqual(data, {});
      return data;
    };
    await post(url + "/read", [], a, 404);
    await read({}, [], 404);
    await read({ ...a, "x-club-view": b["x-club-view"] }, [], 404);
    await read({ ...a, "x-migo-site": "1" }, [], 400);
    await read(a, { minutes: 45 }, 400);
    const berlin = await read(a);
    const west = await read(b);
    const expected = (venue, zone, options) => ({ venue, zone, court: 1, withCoach: true, currency: "XXX", options });
    assert.deepEqual(berlin, expected("Берлин", "Europe/Berlin", berlin.options));
    assert.deepEqual(west, expected("Запад", "UTC", west.options));
    assert.equal(berlin.options.length, 2);
    assert.equal(west.options.length, 8);
    assert.equal(new Set([...berlin.options, ...west.options].map(row => row.quote)).size, 10);
    for (const [i, row] of berlin.options.entries()) {
      assert.equal(row.start, "2044-01-15T09:" + (i ? "35" : "05") + ":00.000000+01:00");
      assert.equal(row.minutes, 45);
      assert.equal(row.minorUnits, i ? "1350" : "1100");
    }
    for (const [i, row] of west.options.entries()) {
      assert.equal(row.start, "2044-01-15T08:" + (i >= 4 ? "35" : "05") + ":00.000000+00:00");
      assert.equal(row.minutes, [30, 45, 60, 90][i % 4]);
      assert.equal(row.minorUnits, String(40 * row.minutes));
    }
    const claim = row => [row.quote, row.start, row.end, row.minutes, row.minorUnits];
    const left = claim(berlin.options[0]);
    await post(path + "/booking", ["confirm", ...left], a, 404);
    await post(path + "/booking", ["lookup", ...left], a, 404);
    const right = claim(west.options[7]);
    const other = await read(second);
    const own = claim(other.options[0]);
    assert.deepEqual(own.slice(1), left.slice(1));
    assert.notEqual(own[0], left[0]);
    await read(second, left, 409);
    await read(a, own, 409);
    assert.deepEqual((await read(second, own)).options, [other.options[0]]);
    await read(b, left, 409);
    await read(a, right, 409);
    await read(a, [...left.slice(0, 4), "1101"], 409);
    await read(b, [...right.slice(0, 3), 60, "3600"], 400);
    const portion = (minutes, hourlyRate) => ({ durationTicks: String(minutes * 600000000), hourlyRate });
    assert.deepEqual(await read(a, left), { ...berlin, options: [berlin.options[0]],
      calculation: { basePrice: "1100", discount: "0", parts: [portion(25, "1200"), portion(20, "1800")] } });
    assert.deepEqual(await read(b, right), { ...west, options: [west.options[7]],
      calculation: { basePrice: "3600", discount: "0", parts: [portion(90, "2400")] } });
    await read(a, [...left, "150"], 400);
    const later = berlin.options[1];
    assert.deepEqual(await read(a, claim(later)), { ...berlin, options: [later],
      calculation: { basePrice: "1350", discount: "0", parts: [portion(45, "1800")] } });
    for (const device of devices) {
      await post(home + "/data", { action: "logout" }, device);
      await read(device, [], 404);
    }
  }, true);
}

try {
  await run(JSON.parse(readFileSync(0, "utf8")));
  process.stdout.write("\nD5_WEB_LESSONS_OK\n");
} catch {
  // Never emit HTML, response bodies, bindings or assertion diffs to CI.
  process.exitCode = 1;
}
