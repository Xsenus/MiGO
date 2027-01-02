// Called only by the disposable D5 probe, from src/web after the production build.
// No database access, application passwords, browser storage or external services.
import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import { withReceiptStand } from "./receipt-host.mjs";

async function run({ api, key, codes, booking, westBooking, keys, contexts, reorderedKey }) {
  await withReceiptStand(api, key, async ({ origin, home, url, cookieName }) => {
    const devices = [];
    let selection = keys[0];
    const hidden = () => [key, ...codes, booking, westBooking, ...keys, ...contexts, reorderedKey,
      ...devices.flatMap(d => [d.cookie.split("=")[1], d.view])];
    const request = async (target, payload, headers, status) => {
      const result = await fetch(target, {
        method: "POST", redirect: "error", body: JSON.stringify(payload),
        headers: { origin, "content-type": "application/json", ...headers },
      });
      assert.equal(result.status, status);
      assert.match(result.headers.get("cache-control"), /no-store/);
      return result;
    };
    const staff = (payload, headers = {}, status = 200) => request(home + "/data", payload, headers, status);
    const login = async (i, status = 200) => {
      const reply = await staff({ action: "login", code: codes[i] }, {}, status);
      const value = reply.headers.get("set-cookie");
      if (status !== 200) return assert.equal(value, null);
      assert.ok(value.startsWith(cookieName + "="));
      for (const pattern of [/; HttpOnly/i, /; SameSite=Strict/i, /; Path=\/club;/i, /; Max-Age=1800/i])
        assert.match(value, pattern);
      const cookie = value.split(";")[0];
      const account = await reply.json();
      assert.equal(account.signedIn, true);
      assert.equal(account.actor, "admin");
      assert.match(account.view, /^[a-f0-9]{32}$/);
      for (const privateValue of [key, ...codes, cookie.split("=")[1], ...keys, ...contexts, reorderedKey])
        assert.ok(!JSON.stringify(account).includes(privateValue));
      assert.ok(devices.every(d => d.cookie !== cookie && d.view !== account.view));
      devices.push({ cookie, view: account.view });
    };
    const auth = i => ({ cookie: devices[i].cookie, "x-club-view": devices[i].view });
    const read = async (i, query, status = 200, changes = {}) => {
      const reply = await request(url + "/read", query,
        { ...auth(i), "x-migo-site": selection, ...changes }, status);
      const body = await reply.json();
      if (status !== 200) assert.deepEqual(body, {});
      return body;
    };
    const directory = async (i, status = 200) =>
      (await request(url + "/read", [], auth(i), status)).json();
    await staff({ action: "current" }, {}, 403);
    await staff({ action: "login", code: codes[0], actor: "admin" }, {}, 400);
    await staff({ action: "login", code: codes[0] }, { origin: "http://localhost" }, 404);
    await login(2, 403);
    await login(0);
    await login(1);
    await login(0);
    for (const i of [0, 1, 2]) {
      const current = await (await staff({ action: "current" }, { cookie: devices[i].cookie })).json();
      assert.equal(current.view, devices[i].view);
    }
    for (const headers of [{}, auth(0), auth(1)]) {
      const page = await fetch(url, { headers, redirect: "error" });
      assert.equal(page.status, 200);
      assert.match(page.headers.get("cache-control"), /no-store/);
      const html = await page.text();
      for (const value of [...hidden(), "Берлин", "Новосибирск", "Запад"]) assert.ok(!html.includes(value));
    }
    const a = { sites: [
      { key: keys[0], context: contexts[0], name: "Берлин", zone: "Europe/Berlin", courts: 2 },
      { key: keys[1], context: contexts[1], name: "Новосибирск", zone: "Asia/Novosibirsk", courts: 1 },
    ] };
    const west = { sites: [{ key: keys[2], context: contexts[2], name: "Запад", zone: "UTC", courts: 1 }] };
    const westSite = { "x-migo-site": keys[2] };
    const westStart = "2044-01-15T14:05:00.000000+00:00";
    const westCard = { receipt: {
      booking: westBooking, court: 1, start: westStart, end: "2044-01-15T14:50:00.000000+00:00",
      withCoach: true, zone: "UTC", currency: "XXX", minorUnits: "1800",
    } };
    const checkWest = async () => {
      const byTime = await read(1, [1, westStart], 200, westSite);
      assert.deepEqual(byTime, westCard);
      assert.deepEqual(await read(1, [byTime.receipt.booking], 200, westSite), westCard);
    };
    assert.notEqual(westBooking, booking);
    assert.deepEqual(await directory(1), west);
    await checkWest();
    assert.deepEqual(await read(1, [1, westStart.replace("14:05", "08:05")], 200, westSite), { receipt: null });
    assert.deepEqual(await read(1, [1, westStart.replace("+00", "+01")], 200, westSite), { receipt: null });
    // The order changes twice during the last D2 check. No stale list, even if its keys
    // match again. Both existing devices can retry and the other club is unaffected.
    assert.deepEqual(await directory(0, 503), {});
    assert.deepEqual(await directory(1), west);
    assert.deepEqual(await directory(0), a);
    assert.deepEqual(await directory(2), a);
    await request(url + "/read", [], { ...auth(0), cookie: devices[1].cookie }, 404);
    await request(url + "/read", [], { cookie: devices[0].cookie }, 404);
    await request(url + "/read", [], {}, 404);
    const start = "2044-01-15T09:05:00.000000+01:00";
    const original = { receipt: {
      booking, court: 1, start, end: "2044-01-15T09:50:00.000000+01:00", withCoach: true,
      zone: "Europe/Berlin", currency: "XXX", minorUnits: "1100",
    } };
    const first = [1, start];
    // A transient read failure has no receipt body. The other club and the original device still work.
    await read(0, first, 503);
    await checkWest();
    const found = await read(0, first);
    assert.deepEqual(found, original);
    assert.deepEqual(await read(0, first, 200, { "x-migo-site": contexts[0] }), { receipt: null });
    // The test server changes the order after finding this receipt, while checking D2.
    // Neither this in-flight result nor another device's previous key may reveal it.
    assert.deepEqual(await read(0, [booking]), { receipt: null });
    assert.deepEqual(await read(2, first), { receipt: null });
    assert.deepEqual(await read(0, [booking]), { receipt: null });
    assert.notEqual(reorderedKey, keys[0]);
    const fresh = { sites: [{ ...a.sites[0], key: reorderedKey }, a.sites[1]] };
    assert.deepEqual(await directory(0), fresh);
    assert.deepEqual(await directory(2), fresh);
    assert.deepEqual(await directory(1), west);
    selection = reorderedKey;
    await checkWest();
    assert.deepEqual(await read(0, [westBooking]), { receipt: null });
    assert.deepEqual(await read(0, [westBooking], 200, westSite), { receipt: null });
    assert.deepEqual(await read(1, [westBooking]), { receipt: null });
    const time = [2, start];
    const expected = { receipt: { ...original.receipt, court: 2 } };
    assert.deepEqual(await read(0, first), { receipt: null });
    assert.deepEqual(await read(0, time), expected);
    assert.deepEqual(await read(2, time), expected);
    assert.deepEqual(await read(0, [found.receipt.booking]), expected);
    assert.deepEqual(await read(0, [2, start.replace("+01", "+02")]), { receipt: null });
    await read(0, [3, start], 400);
    await read(0, [], 400);
    await read(0, time, 400, { "x-migo-site": "" });
    assert.deepEqual(await read(0, [booking], 200, { "x-migo-site": keys[1] }), { receipt: null });
    assert.deepEqual(await read(0, [1, start.replace("+01", "+07")], 200, { "x-migo-site": keys[1] }),
      { receipt: null });
    assert.deepEqual(await read(0, [booking], 200, { "x-migo-site": keys[2] }), { receipt: null });
    assert.deepEqual(await read(1, [booking], 200, { "x-migo-site": keys[2] }), { receipt: null });
    assert.deepEqual(await read(1, [booking]), { receipt: null });
    assert.deepEqual(await read(1, time), { receipt: null });
    await read(0, { booking, actor: "fixture-a" }, 400);
    await read(0, time, 404, { origin: "http://localhost" });
    await read(0, time, 404, { cookie: "" });
    await read(0, time, 404, { cookie: devices[1].cookie });
    assert.deepEqual(await read(0, time), expected);
    await staff({ action: "logout" }, { ...auth(0), "x-club-view": devices[2].view }, 403);
    assert.deepEqual(await read(0, [booking]), expected);
    const closed = await staff({ action: "logout" }, auth(0));
    assert.match(closed.headers.get("set-cookie"), /; Max-Age=0/i);
    await staff({ action: "current" }, auth(0), 403);
    await directory(0, 404);
    await read(0, [booking], 404);
    assert.deepEqual(await read(2, [booking]), expected);
    await login(0);
    await read(3, [booking], 404, { "x-club-view": devices[0].view });
    assert.deepEqual(await read(3, time), expected);
    await checkWest();
    for (const i of [1, 2, 3]) await staff({ action: "logout" }, auth(i));
  });
}

try {
  await run(JSON.parse(readFileSync(0, "utf8")));
  process.stdout.write("\nD5_WEB_READ_OK\n");
} catch {
  // Never emit HTML, response bodies, bindings or assertion diffs to CI.
  process.exitCode = 1;
}
