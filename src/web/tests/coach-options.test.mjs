import test from "node:test";
import assert from "node:assert/strict";
import { coachHours, coachOptions } from "../app/club/coach-options.ts";

const day = "2044-04-04";
const coaches = [5, 6, 9].map(id => ({ id, name: "Тренер " + id, hours: Array(14).fill(0), enabled: id !== 9 }));
const slot = (court, availableCoaches, overrides = {}) => ({ date: day, start: "14:00", court,
  elapsed: false, available: true, withCoach: true, price: 120000, coachedPrice: 200000, availableCoaches, ...overrides });
const moving = { date: day, start: "14:00", coach: true, coachId: 5, payment: "paid", price: 200000 };
const result = (slots, move) => coachOptions(slots, coaches, day, "14:00", move)
  .map(({ trainer, courts }) => [trainer.id, courts.map(s => [s.court, s.coachedPrice])]);

test("one hour joins enabled trainers to available court quotes without trusting calendar order", () => {
  const slots = [slot(3, [5, 5, 6], { coachedPrice: 220050 }), slot(1, [5, 9, 22]),
    slot(2, [6], { available: false }), slot(1, [6], { start: "15:00" }), slot(2, [6], { date: "2044-04-05" })];
  assert.deepEqual(result(slots), [[5, [[1, 200000], [3, 220050]]], [6, [[3, 220050]]]]);
  assert.equal(slots[0].court, 3);
  assert.deepEqual(result([slot(1, [], { withCoach: true }), slot(2, [5], { elapsed: true })]), []);
});

test("paid moves require the exact total and only release the booked trainer for the same hour", () => {
  const slots = [slot(1, [], { withCoach: false }), slot(2, [6], { coachedPrice: 200001 }), slot(3, [6])];
  assert.deepEqual(result(slots, moving), [[5, [[1, 200000], [3, 200000]]], [6, [[3, 200000]]]]);
  for (const change of [{ date: "2044-04-05" }, { start: "15:00" }, { coach: false }])
    assert.deepEqual(result(slots, { ...moving, ...change }), [[6, [[3, 200000]]]]);
  assert.deepEqual(result([slot(1, [5], { available: false })], moving), []);
  assert.deepEqual(result([slot(3, [6], { coachedPrice: 123450 })], { ...moving, payment: "unpaid" }),
    [[5, [[3, 123450]]], [6, [[3, 123450]]]]);
});

test("a refreshed hour cannot reuse a stale trainer or switch to another court", () => {
  assert.deepEqual(result([slot(1, [5])]), [[5, [[1, 200000]]]]);
  assert.deepEqual(result([slot(1, []), slot(3, [6])]), [[6, [[3, 200000]]]]);
  assert.deepEqual(result([slot(1, [], { withCoach: false })]), []);
});

test("the first suggested hour does not replace an explicit filter or an unavailable hour", () => {
  const slots = [slot(3, [5, 6]), slot(1, [5, 6]), slot(2, [], { start: "09:00" }),
    slot(2, [6], { start: "08:00", elapsed: true }), slot(2, [5], { date: "2044-04-05", start: "13:00" })];
  const list = coachHours(slots, coaches, day);
  assert.deepEqual(list.hours, ["09:00", "14:00"]);
  assert.equal(list.start, "14:00");
  assert.equal(list.options.length, 2);
  for (const hour of ["09:00", "08:00"]) {
    const filter = coachHours(slots, coaches, day, hour);
    assert.equal(filter.start, hour);
    assert.deepEqual(filter.options, []);
  }
});
