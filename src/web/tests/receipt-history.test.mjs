import test from "node:test";
import assert from "node:assert/strict";
import { exactStart, fetchSites, localStart, readReply, readSites, searchReceipt, validLookup } from "../lib/receipt-history.ts";

const booking = "aaaaaaaa-0000-0000-0000-000000000001";
const start = "2044-01-15T09:05:00.000001+01:00";
const site = { key: "bb000000-0000-0000-0000-000000000001", context: "cc000000-0000-0000-0000-000000000001",
  name: "Берлин", zone: "Europe/Berlin", courts: 2 };
const receipt = {
  booking, court: 1, withCoach: true, start, end: "2044-01-15T09:50:00.000001+01:00",
  zone: "Europe/Berlin", currency: "XXX", minorUnits: "9223372036854775807",
};

test("D5 directory and lookup send the current view, only lookup supplies a site", async t => {
  const controller = new AbortController();
  const request = t.mock.method(globalThis, "fetch", async (_url, init) =>
    Response.json(init.body === "[]" ? { sites: [site] } : { receipt }));
  assert.deepEqual(await fetchSites("first", controller.signal), [site]);
  assert.deepEqual(await searchReceipt([booking], "second", site, controller.signal), { state: "found", receipt });
  controller.abort();
  for (const [index, call] of request.mock.calls.entries()) {
    const [url, init] = call.arguments;
    assert.equal(url, "/club/staff/receipts/read");
    assert.equal(init.method, "POST");
    assert.equal(init.cache, "no-store");
    assert.equal(init.redirect, "error");
    assert.equal(init.signal.aborted, true);
    assert.equal(init.headers["X-Club-View"], index ? "second" : "first");
    assert.equal(init.headers["X-MiGO-Site"], index ? site.key : undefined);
    assert.deepEqual(JSON.parse(init.body), index ? [booking] : []);
  }
});

test("D5 checks the current directory after a miss without retrying a previous court number", async t => {
  const updated = { ...site, key: "bb000000-0000-0000-0000-000000000002" };
  const calls = [];
  t.mock.method(globalThis, "fetch", async (_url, init) => {
    calls.push([init.headers["X-Club-View"], init.headers["X-MiGO-Site"], JSON.parse(init.body)]);
    return Response.json(init.body === "[]" ? { sites: [updated] } : { receipt: null });
  });
  const result = await searchReceipt([1, start], "device", site, new AbortController().signal);
  assert.deepEqual(calls, [["device", site.key, [1, start]], ["device", undefined, []]]);
  assert.deepEqual(result, { state: "courts", sites: [updated] });
});

test("D5 distinguishes a closed directory from empty, invalid and unavailable replies", async t => {
  const signal = new AbortController().signal;
  const request = t.mock.method(globalThis, "fetch", async () => Response.json({}, { status: 404 }));
  assert.equal(await fetchSites("view", signal), "closed");
  request.mock.mockImplementation(async () => Response.json({ sites: [] }));
  assert.deepEqual(await fetchSites("view", signal), []);
  request.mock.mockImplementation(async () => Response.json({}));
  await assert.rejects(fetchSites("view", signal), /Invalid directory/);
  request.mock.mockImplementation(async () => Response.json({ sites: [] }, { status: 503 }));
  await assert.rejects(fetchSites("view", signal), /Directory unavailable/);
});

test("D5 refresh recognizes removal, never substitutes a matching name, and handles loss of access", async t => {
  const signal = new AbortController().signal;
  let list;
  t.mock.method(globalThis, "fetch", async (_url, init) => init.body === "[]" ? list : Response.json({ receipt: null }));
  const query = () => searchReceipt([booking], "device", site, signal);
  const replacement = { ...site, key: booking, context: "cc000000-0000-0000-0000-000000000022" };
  for (const sites of [[replacement], []]) {
    list = Response.json({ sites });
    assert.deepEqual(await query(), { state: "removed", sites });
  }
  list = Response.json({ sites: [site] });
  assert.deepEqual(await query(), { state: "missing", sites: [site] });
  for (const changed of [{ name: "Другая площадка" }, { zone: "UTC" }, { courts: 3 }]) {
    list = Response.json({ sites: [{ ...site, ...changed }] });
    await assert.rejects(query(), /Inconsistent directory/);
  }
  list = Response.json({}, { status: 503 });
  await assert.rejects(query(), /unavailable/);
  list = Response.json({}, { status: 404 });
  assert.deepEqual(await query(), { state: "closed" });
});

test("D5 drops delayed replies before and during reloading, even when the transport ignored cancellation", async t => {
  for (const stopAt of [1, 2]) {
    const stop = new AbortController();
    let calls = 0;
    const request = t.mock.method(globalThis, "fetch", async (_url, init) => {
      if (++calls === stopAt) stop.abort();
      return Response.json(init.body === "[]" ? { sites: [site] } : { receipt: null });
    });
    await assert.rejects(searchReceipt([1, start], "device", site, stop.signal), { name: "AbortError" });
    assert.equal(calls, stopAt);
    request.mock.restore();
  }
});

test("D5 only accepts a stand court and exact start, or a booking", () => {
  for (const q of [[booking], [1, start], [2, start.replace("+01", "+02")]]) assert.equal(validLookup(q, site), true);
  for (const q of [null, [], [booking, start], [1, start, booking], { booking }, [booking.toUpperCase()],
    ["00000000-0000-0000-0000-000000000000"], [3, start], ["1", start], [1, start.slice(0, -6)],
    [1, start.replace("01-15", "02-31")], [1, start.replace("09:", "24:")]]) assert.equal(validLookup(q, site), false);
});

test("D5 mismatches, private fields, rounding and partial receipts fail closed", () => {
  for (const q of [[1, start], [booking]]) {
    assert.equal(readReply({ receipt }, q), receipt);
    assert.equal(readReply({ receipt: null }, q), null);
    for (const r of [{}, { receipt, extra: true }, { receipt: {} }, { receipt: null, count: 2 },
      ...[{ court: 3 }, { key: "unexpected" }, { zone: "UTC" }, { currency: "RUB" }, { end: start },
        { withCoach: 1 }, { minorUnits: 1100 }, { minorUnits: "01" }, { minorUnits: "9223372036854775808" }]
        .map(fields => ({ receipt: { ...receipt, ...fields } }))]) assert.throws(() => readReply(r, q, site));
  }
  for (const q of [[2, start], [1, start.replace("+01", "+02")], [1, start.replace("000001", "000002")],
    [booking.replace("a", "b")]]) assert.throws(() => readReply({ receipt }, q));
});

test("D2 directory rejects partial and duplicate assignments and scopes times to the selected site", () => {
  const second = { key: booking, context: "cc000000-0000-0000-0000-000000000002",
    name: "Новосибирск", zone: "Asia/Novosibirsk", courts: 1 };
  assert.deepEqual(readSites({ sites: [site, second] }), [site, second]);
  assert.deepEqual(readSites({ sites: [] }), []);
  for (const data of [null, { sites: [site, site] }, { sites: [site, { ...second, name: site.name }] },
    { sites: [site], extra: true }, { sites: Array(33).fill(site) },
    { sites: [site, { ...second, context: site.context }] }, { sites: [site, { ...second, context: site.key }] },
    ...[{ key: "" }, { context: "" }, { context: site.key }, { courts: 0 }, { courts: 65 }, { zone: "unknown" }, { actor: "admin" }]
      .map(change => ({ sites: [{ ...site, ...change }] }))]) assert.throws(() => readSites(data));
  assert.equal(validLookup([1, start], second), false);
  assert.equal(validLookup([1, start.replace("+01", "+07")], second), true);
  assert.equal(validLookup([2, start.replace("+01", "+07")], second), false);
  assert.throws(() => readReply({ receipt }, [booking], second));
  assert.throws(() => readReply({ receipt }, [booking], { ...site, zone: "UTC" }));
});

test("D5 derives offsets from venue clocks and retains exact local microseconds", () => {
  for (const [zone, day, offset] of [
    ["Europe/Berlin", "2044-01-15", "+01:00"], ["Europe/Berlin", "2044-07-15", "+02:00"],
    ["Asia/Novosibirsk", "2044-10-30", "+07:00"], ["UTC", "2044-03-27", "+00:00"],
  ]) {
    const start = localStart(day, "02:30:59.000001", zone);
    assert.deepEqual(start, { state: "single", local: day + "T02:30:59.000001", offset });
    assert.equal(exactStart(start, "+07:00"), day + "T02:30:59.000001" + offset);
    assert.equal(exactStart(localStart(day, "00:00", zone), ""), day + "T00:00:00.000000" + offset);
  }
});

test("D5 never normalizes the spring gap and disambiguates the autumn hour chronologically", () => {
  const date = (day, time) => localStart("2044-" + day, time, "Europe/Berlin");
  assert.equal(date("03-27", "01:59:59.999999").offset, "+01:00");
  for (const time of ["02:00", "02:30", "02:59:59.999999"]) {
    const gap = date("03-27", time);
    assert.deepEqual(gap, { state: "gap" });
    assert.equal(exactStart(gap, "+01:00"), "");
    const twice = date("10-30", time);
    assert.equal(twice.state, "fold");
    assert.equal(twice.first, "+02:00");
    assert.equal(twice.second, "+01:00");
    for (const bad of ["", "+00:00", "+07:00"]) assert.equal(exactStart(twice, bad), "");
    assert.equal(Date.parse(exactStart(twice, twice.second)) - Date.parse(exactStart(twice, twice.first)), 3600000);
  }
  assert.equal(date("03-27", "03:00").offset, "+02:00");
  assert.equal(date("10-30", "01:59:59.999999").offset, "+02:00");
  assert.equal(date("10-30", "03:00").offset, "+01:00");
  assert.equal(exactStart(date("10-30", "02:33:07.12"), "+01:00"), "2044-10-30T02:33:07.120000+01:00");
});

test("D5 rejects impossible dates, incomplete input and unsupported zone data without using the device zone", () => {
  for (const day of ["", "0000-01-01", "2043-02-29", "2044-04-31", "2044-3-7"])
    assert.equal(localStart(day, "02:30", "UTC").state, "incomplete");
  for (const time of ["", "2:30", "24:00", "12:60", "00:00:60", "12:34:56.1234567", "12:00Z"])
    assert.equal(localStart("2044-01-15", time, "Europe/Berlin").state, "incomplete");
  assert.equal(localStart("2044-01-15", "09:05", "Unknown").state, "unavailable");
  assert.equal(localStart("2044-02-29", "03:00", "UTC").state, "single");
});
