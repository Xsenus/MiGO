import test from "node:test";
import assert from "node:assert/strict";
import { readReply, readSites, validLookup } from "../lib/receipt-history.ts";

const booking = "aaaaaaaa-0000-0000-0000-000000000001";
const start = "2044-01-15T09:05:00.000001+01:00";
const site = { key: "bb000000-0000-0000-0000-000000000001", name: "Берлин", zone: "Europe/Berlin", courts: 2 };
const receipt = {
  booking, court: 1, withCoach: true, start, end: "2044-01-15T09:50:00.000001+01:00",
  zone: "Europe/Berlin", currency: "XXX", minorUnits: "9223372036854775807",
};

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
  const second = { key: booking, name: "Новосибирск", zone: "Asia/Novosibirsk", courts: 1 };
  assert.deepEqual(readSites({ sites: [site, second] }), [site, second]);
  assert.deepEqual(readSites({ sites: [] }), []);
  for (const data of [null, { sites: [site, site] }, { sites: [site, { ...second, name: site.name }] },
    { sites: [site], extra: true }, { sites: Array(33).fill(site) },
    ...[{ key: "" }, { courts: 0 }, { courts: 65 }, { zone: "unknown" }, { actor: "admin" }]
      .map(change => ({ sites: [{ ...site, ...change }] }))]) assert.throws(() => readSites(data));
  assert.equal(validLookup([1, start], second), false);
  assert.equal(validLookup([1, start.replace("+01", "+07")], second), true);
  assert.equal(validLookup([2, start.replace("+01", "+07")], second), false);
  assert.throws(() => readReply({ receipt }, [booking], second));
  assert.throws(() => readReply({ receipt }, [booking], { ...site, zone: "UTC" }));
});
