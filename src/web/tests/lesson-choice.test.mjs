import test from "node:test";
import assert from "node:assert/strict";
import { readLessons, validLessonClaim, lessonClaim } from "../lib/receipt-history.ts";

const early = { quote: "01111111-1111-1111-1111-111111111111", minutes: 45, minorUnits: "1100",
  start: "2044-01-15T09:05:00.000000+01:00", end: "2044-01-15T09:50:00.000000+01:00" };
const long = { ...early, quote: "02222222-2222-2222-2222-222222222222", minutes: 90,
  end: "2044-01-15T10:35:00.000000+01:00", minorUnits: "9223372036854775807" };
const site = { venue: "Берлин", court: 1, withCoach: true, zone: "Europe/Berlin", currency: "XXX" };
const page = (...options) => ({ ...site, options });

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
  assert.deepEqual(readLessons(page(long), claim, prior), page(long));
  for (const reply of [page(), prior, page(early), page({ ...long, minorUnits: "1" }),
    { ...page(long), court: 2 }, { ...page(long), venue: "Запад" }, { ...page(long), withCoach: false }])
    assert.throws(() => readLessons(reply, claim, prior));
  for (const invalid of [[], {}, [...claim, 1], claim.slice(1), lessonClaim({ ...long, minutes: 45 }),
    lessonClaim({ ...long, end: long.end.replace("000000", "000001") }),
    ...[1, "01", "-1", "9223372036854775808", "1.0"].map(minorUnits => lessonClaim({ ...long, minorUnits }))])
    assert.equal(validLessonClaim(invalid), false);
});

test("lesson times validate both Berlin offsets across the repeated hour", () => {
  const fall = { ...early, start: "2026-10-25T02:45:00.000000+02:00", end: "2026-10-25T02:30:00.000000+01:00" };
  assert.deepEqual(readLessons(page(fall)), page(fall));
  const winter = { ...fall, start: fall.start.replace("10-25", "12-25"), end: fall.end.replace("10-25", "12-25") };
  assert.throws(() => readLessons(page(winter)));
});
