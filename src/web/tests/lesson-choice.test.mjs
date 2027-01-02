import test from "node:test";
import assert from "node:assert/strict";
import { readLessons, validLessonClaim, lessonClaim, readLessonReceipt, sendLesson } from "../lib/receipt-history.ts";

const early = { quote: "01111111-1111-1111-1111-111111111111", minutes: 45, minorUnits: "1100",
  start: "2044-01-15T09:05:00.000000+01:00", end: "2044-01-15T09:50:00.000000+01:00" };
const long = { ...early, quote: "02222222-2222-2222-2222-222222222222", minutes: 90,
  end: "2044-01-15T10:35:00.000000+01:00", minorUnits: "9223372036854775807" };
const site = { venue: "Берлин", court: 1, withCoach: true, zone: "Europe/Berlin", currency: "XXX" };
const page = (...options) => ({ ...site, options });
const part = (minutes, rate) => ({ durationTicks: String(minutes * 600000000), hourlyRate: String(rate) });
const verified = (row, parts, basePrice = row.minorUnits, discount = "0") =>
  ({ ...page(row), calculation: { basePrice, discount, parts } });

test("staff confirmation exposes only an exact receipt for the displayed selection", () => {
  const found = { booking: "43000000-0000-0000-0000-000000000001", choice: long,
    venue: site.venue, zone: site.zone, court: site.court, withCoach: site.withCoach,
    calculation: verified(long, [part(60, long.minorUnits), part(30, 0)]).calculation };
  const claim = lessonClaim(long);
  assert.deepEqual(readLessonReceipt(found, claim), found);
  assert.throws(() => readLessonReceipt({ ...found, court: 2 }, claim, page(long)));
  assert.throws(() => readLessonReceipt({ ...found, zone: "UTC" }, claim));
  for (const bad of [null, {}, { ...found, booking: "" }, { ...found, key: "unexpected" },
    ...[early, { ...long, quote: early.quote }, { ...long, minutes: 45 }, { ...long, minorUnits: "1" },
      { ...long, start: early.end }, { ...long, extra: true }].map(choice => ({ ...found, choice }))])
    assert.throws(() => readLessonReceipt(bad, claim));
});

test("booking receipt matches the reviewed split, including equal totals and ordered slices", () => {
  const claim = lessonClaim(early);
  const review = verified(early, [part(15, 1200), part(30, 1800)], "1200", "100");
  const found = { booking: "43000000-0000-0000-0000-000000000001", choice: early, venue: site.venue,
    zone: site.zone, court: site.court, withCoach: site.withCoach, calculation: structuredClone(review.calculation) };
  assert.deepEqual(readLessonReceipt(found, claim, review), found);
  for (const calculation of [null, undefined, { ...found.calculation, discount: "0" },
    { ...found.calculation, plan: "private" }, { ...found.calculation, parts: [part(30, 2400)] }])
    assert.throws(() => readLessonReceipt({ ...found, calculation }, claim));
  for (const calculation of [verified(early, [part(45, 1600)], "1200", "100").calculation,
    verified(early, [part(45, 2000)], "1500", "400").calculation,
    { ...found.calculation, parts: found.calculation.parts.toReversed() }])
    assert.throws(() => readLessonReceipt({ ...found, calculation }, claim, review));
});

test("the saved proof is only sent with a read and never replaces the current login", async t => {
  const view = "a".repeat(32);
  const proof = "b".repeat(32);
  const signal = new AbortController().signal;
  const fetch = t.mock.method(globalThis, "fetch", async (_, init) => {
    assert.equal(init.headers["X-Club-View"], view);
    assert.equal(init.headers["X-MiGO-Recovery"], proof);
    assert.deepEqual(JSON.parse(init.body), ["lookup", ...lessonClaim(early)]);
    return Response.json({}, { status: 202 });
  });
  await assert.rejects(sendLesson(view, signal, "confirm", early, undefined, proof));
  for (const invalid of ["", "0".repeat(32), proof.toUpperCase(), proof + "1", [proof]])
    await assert.rejects(sendLesson(view, signal, "lookup", early, undefined, invalid));
  assert.equal(await sendLesson(view, signal, "lookup", early, undefined, proof), "unknown");
  assert.equal(fetch.mock.callCount(), 1);
});

test("uncertain staff replies never dispatch another confirmation", async t => {
  const statuses = [503, 202, 409, 404, 409];
  const requests = [];
  t.mock.method(globalThis, "fetch", async (url, init) => {
    assert.equal(url, "/club/staff/lessons/booking");
    assert.equal(init.redirect, "error");
    assert.equal(init.cache, "no-store");
    requests.push(JSON.parse(init.body));
    return Response.json({}, { status: statuses.shift() });
  });
  for (const [action, expected] of [["confirm", "unknown"], ["lookup", "unknown"],
    ["lookup", "unknown"], ["lookup", "closed"], ["confirm", "expired"]]) {
    assert.equal(await sendLesson("a".repeat(32), new AbortController().signal, action, early), expected);
    assert.deepEqual(requests.at(-1), [action, ...lessonClaim(early)]);
  }
  assert.equal(requests.length, 5);
});

test("lesson search keeps exact money, start order and distinct lengths", () => {
  for (const data of [page(), page(early), page(early, long)]) assert.deepEqual(readLessons(data), data);
  for (const data of [page(early, early), page(long, early), page(early, { ...long, quote: early.quote }),
    page(early, { ...early, quote: long.quote }), { ...page(early), zone: "UTC" },
    { ...page(), currency: "RUB" }, { ...page(), internal: true }, page({ ...early, extra: true })])
    assert.throws(() => readLessons(data));
});

test("lesson claim and reply must agree on every field and the site", () => {
  const prior = page(early, long);
  const claim = lessonClaim(long);
  assert.ok(validLessonClaim(claim));
  const result = verified(long, [part(60, long.minorUnits), part(30, 0)]);
  assert.deepEqual(readLessons(result, claim, prior), result);
  for (const reply of [page(), prior, page(long), resultWith(early), resultWith({ ...long, minorUnits: "1" }),
    { ...result, court: 2 }, { ...result, venue: "Запад" }, { ...result, withCoach: false }])
    assert.throws(() => readLessons(reply, claim, prior));
  function resultWith(row) { return { ...result, options: [row] }; }
  for (const invalid of [[], {}, [...claim, 1], claim.slice(1), lessonClaim({ ...long, minutes: 45 }),
    lessonClaim({ ...long, end: long.end.replace("000000", "000001") }),
    ...[1, "01", "-1", "9223372036854775808", "1.0"].map(minorUnits => lessonClaim({ ...long, minorUnits }))])
    assert.equal(validLessonClaim(invalid), false);
});

test("a checked quote has exact coverage, one rounding and a server deduction", () => {
  const rates = [part(25, 1200), part(20, 1800)];
  const normal = verified(early, rates);
  const reduced = verified(early, [part(45, 1600)], "1200", "100");
  const zero = { ...early, minorUnits: "0" };
  const free = verified(zero, rates, "1100", "1100");
  for (const data of [normal, reduced, free]) {
    assert.deepEqual(readLessons(data, lessonClaim(data.options[0])), data);
    assert.throws(() => readLessons(data));
  }
  const fractional = { ...early, minorUnits: "1", minutes: 30, end: early.end.replace("09:50", "09:35") };
  const half = verified(fractional, [
    { hourlyRate: "1", durationTicks: "9000000001" }, { hourlyRate: "1", durationTicks: "8999999999" },
  ]);
  assert.deepEqual(readLessons(half, lessonClaim(fractional)), half);
  const rate = rates[0];
  for (const parts of [[], null, Array(257).fill(part(1, 0)), [rate], [...rates, part(0, 0)],
    [part(25, 1201), part(20, 1801)], [part(25, 1200), part(21, 1800)],
    ...[{ durationTicks: "0" }, { durationTicks: "15000000001" }, { durationTicks: 15000000000 },
      { hourlyRate: "01200" }, { hourlyRate: "9223372036854775808" }, { private: 2 }]
      .map(change => [{ ...rate, ...change }, rates[1]])])
    assert.throws(() => readLessons(verified(early, parts), lessonClaim(early)));
  for (const change of [{ basePrice: "1101" }, { discount: "-1" }, { discount: 0 }, { discount: "1" },
    { basePrice: "0", discount: "0" }, { plan: "private" }])
    assert.throws(() => readLessons({ ...normal, calculation: { ...normal.calculation, ...change } }, lessonClaim(early)));
});

test("lesson times validate both Berlin offsets across the repeated hour", () => {
  const fall = { ...early, start: "2026-10-25T02:45:00.000000+02:00", end: "2026-10-25T02:30:00.000000+01:00" };
  assert.deepEqual(readLessons(page(fall)), page(fall));
  const winter = { ...fall, start: fall.start.replace("10-25", "12-25"), end: fall.end.replace("10-25", "12-25") };
  assert.throws(() => readLessons(page(winter)));
});
