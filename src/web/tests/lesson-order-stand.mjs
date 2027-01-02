// One West operation on the disposable source. A second start is available only in memory.
import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import { withReceiptStand } from "./receipt-host.mjs";

// A numeric checkpoint is safe to report even when an assertion contains a private reply.
let step = 0;
let expectedStatus = false;
let actual = 0;

async function run({ api, key, code, multiple = false, restart = null }) {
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
    const proofs = new Map();
    let partition;
    const login = async () => {
      const reply = await post(home + "/data", { action: "login", code });
      const cookie = reply.headers.get("set-cookie").split(";")[0];
      const staff = await reply.json();
      assert.equal(staff.actor, "admin");
      assert.match(staff.lessonPartition, /^[a-f0-9]{32}$/);
      assert.match(staff.lessonRecovery, /^[a-f0-9]{32}$/);
      partition ??= staff.lessonPartition;
      assert.equal(partition, staff.lessonPartition);
      assert.notEqual(staff.view, staff.lessonRecovery);
      assert.ok(![...proofs.values()].includes(staff.lessonRecovery));
      proofs.set(staff.view, staff.lessonRecovery);
      assert.ok(cookie.startsWith(cookieName + "="));
      return { cookie, "x-club-view": staff.view };
    };
    const device = await login();
    if (restart !== null) {
      assert.equal(restart.length, multiple ? 2 : 1);
      const url = path + "/booking";
      for (const saved of restart.toReversed()) {
        assert.equal(partition, saved.partition);
        const [quote, start, end, minutes, minorUnits] = saved.claim;
        const lookup = ["lookup", ...saved.claim];
        const proof = { ...device, "x-migo-recovery": saved.proof };
        assert.notEqual(saved.proof, proofs.get(device["x-club-view"]));
        await post(url, ["confirm", ...saved.claim], device, 404);
        await post(url, lookup, device, 404);
        await post(url, lookup, { ...device, "x-migo-recovery": proofs.get(device["x-club-view"]) }, 404);
        await post(url, [...lookup.slice(0, -1), "1"], proof, 404);
        const found = await (await post(url, lookup, proof)).json();
        assert.deepEqual(found, { booking: saved.booking, choice: { quote, start, end, minutes, minorUnits },
          venue: "Запад", zone: "UTC", court: 1, withCoach: true,
          calculation: { basePrice: minutes === 45 ? "1950" : "1300", discount: "150",
            parts: [{ durationTicks: String(minutes * 600000000), hourlyRate: "2600" }] } });
      }
      await post(home + "/data", { action: "logout" }, device);
      await post(url, ["lookup", ...restart[0].claim], { ...device, "x-migo-recovery": restart[0].proof }, 404);
      return;
    }
    const second = await login();
    const list = await (await post(path + "/read", [], device)).json();
    assert.equal(list.zone, "UTC");
    assert.equal(list.withCoach, true);
    assert.equal(list.currency, "XXX");
    const durations = [[30, "1150"], [45, "1800"]];
    assert.deepEqual(list.options.map(o => [o.minutes, o.minorUnits]), multiple ? durations.concat(durations) : durations);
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
      zone: "UTC", court: 1, withCoach: true, calculation: checked.calculation });
    assert.deepEqual(await (await post(url, confirm, device)).json(), found);
    const after = await (await post(path + "/read", [], device)).json();
    assert.deepEqual(after.options.map(o => [o.minutes, o.minorUnits]), multiple ? durations : []);
    const recovery = proofs.get(device["x-club-view"]);
    const recover = headers => ({ ...headers, "x-migo-recovery": recovery });
    await post(url, lookup, recover(second), 404);
    await post(url, confirm, recover(device), 400);
    await post(url, lookup, { ...device, "x-migo-recovery": "invalid" }, 400);
    let other;
    if (multiple) {
      const next = after.options[0];
      assert.equal(next.start, "2044-01-15T15:35:00.000000+00:00");
      const claim2 = [next.quote, next.start, next.end, next.minutes, next.minorUnits];
      const confirm2 = ["confirm", ...claim2];
      await post(url, confirm2, device, 409);
      const secondReview = await (await post(path + "/read", claim2, device)).json();
      assert.deepEqual(secondReview.options, [next]);
      const saved = await (await post(url, confirm2, device)).json();
      assert.deepEqual(saved.calculation, secondReview.calculation);
      assert.notEqual(saved.booking, found.booking);
      assert.deepEqual(saved.choice, next);
      other = { saved, lookup: ["lookup", ...claim2] };
      assert.deepEqual(await (await post(url, lookup, device)).json(), found);
      assert.deepEqual((await (await post(path + "/read", [], device)).json()).options, []);
    }
    for (const login of [device, second]) {
      await post(home + "/data", { action: "logout" }, login);
      await post(url, lookup, login, 404);
    }
    const fresh = await login();
    assert.notEqual(fresh["x-club-view"], device["x-club-view"]);
    await post(url, lookup, fresh, 404);
    await post(url, confirm, fresh, 404);
    await post(url, lookup, { ...fresh, "x-migo-recovery": proofs.get(second["x-club-view"]) }, 404);
    await post(url, [...lookup.slice(0, -1), "1950"], recover(fresh), 404);
    assert.deepEqual(await (await post(url, lookup, recover(fresh))).json(), found);
    if (other) assert.deepEqual(await (await post(url, other.lookup, recover(fresh))).json(), other.saved);
    await post(home + "/data", { action: "logout" }, fresh);
    await post(url, lookup, recover(fresh), 404);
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
