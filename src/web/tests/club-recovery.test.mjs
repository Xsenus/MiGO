import assert from "node:assert/strict";
import test from "node:test";
import { checkedReply } from "../app/club/contract.ts";

const run = "11111111-2222-4333-8444-555555555555";
const key = "22222222-2222-4333-8444-555555555555";
const id = "33333333-2222-4333-8444-555555555555";
const pending = { run, command: { key, action: "pay", id, version: 1 } };
const result = { id, number: "MG-0001", version: 2 };
const booking = { ...result, date: "2026-12-31", start: "20:00", price: 180000, court: 2, coach: false,
  player: "Саша", canAttend: false, canChange: true, fullRefund: true, status: "confirmed", payment: "paid" };
const calendar = { days: [booking.date], slots: [], bookings: [booking], zone: "Asia/Novosibirsk", coachName: "Алексей" };
const reply = { run, key, lookup: true, result, calendar };

test("an unbound rejection cannot discard a saved write or expose cached data", () => {
  for (const [status, error] of [[400, "invalid"], [403, "denied"]]) {
    for (const lookup of [true, false]) {
      const refusal = checkedReply(status, {error}, pending, lookup);
      assert.equal(refusal.unresolved, true);
      assert.equal(refusal.calendar, undefined);
      assert.equal(refusal.result, undefined);
    }
    assert.deepEqual(checkedReply(status, {error}), {error});
  }
});

test("only an explicit lookup can return a missing receipt for a command", () => {
  const unknown = { ...reply, result: null };
  assert.equal(checkedReply(200, unknown, pending, true).result, null);
  assert.throws(() => checkedReply(200, { ...unknown, lookup: false }, pending));
  assert.throws(() => checkedReply(200, { ...reply, result: undefined }, pending, true));
});

test("wrong key, mode, run, malformed calendar and contradictory outcomes remain unknown", () => {
  for (const change of [{ run: key }, { key: id }, { lookup: false }, { error: "busy" },
    { calendar: {} }, { calendar: { ...calendar, days: ["invalid"] } },
    { calendar: { ...calendar, bookings: [{ ...booking, number: "MG-0002" }] } },
    { result: { ...result, id: key } }, { result: { ...result, version: 3 } }]) {
    assert.throws(() => checkedReply(200, { ...reply, ...change }, pending, true));
  }
  for (const status of [400, 403, 404, 409, 500]) {
    assert.throws(() => checkedReply(status, reply, pending, true));
  }
});

test("a booking receipt must agree with the selected trainer even if the price is the same", () => {
  const cmd = { ...pending.command, action: "move", coach: true, coachId: 5, price: booking.price };
  const entry = { ...booking, coach: true, coachId: 5 };
  const outcome = row => ({ ...reply, calendar: { ...calendar, bookings: [row] } });
  assert.equal(checkedReply(200, outcome(entry), { run, command: cmd }, true).result, result);
  assert.throws(() => checkedReply(200, outcome({ ...entry, coachId: 6 }), { run, command: cmd }, true));
  assert.throws(() => checkedReply(200, outcome({ ...entry, coachId: null }), { run, command: cmd }, true));
});

test("a previous run can only return a reset with a fresh calendar", () => {
  const reset = { ...reply, result: undefined, error: "reset" };
  assert.throws(() => checkedReply(409, reset, pending, true));
  assert.equal(checkedReply(409, { ...reset, run: key }, pending, true).error, "reset");
});

test("a historical receipt survives later changes and never replaces the latest status", () => {
  assert.equal(checkedReply(200, reply, pending, true).result, result);
  const unpaid = { ...calendar, bookings: [{ ...booking, payment: "unpaid" }] };
  assert.throws(() => checkedReply(200, { ...reply, calendar: unpaid }, pending, true));
  const current = { ...booking, version: 3, payment: "refunded", status: "cancelled" };
  const response = { ...reply, calendar: { ...calendar, bookings: [current] } };
  const checked = checkedReply(200, response, pending, true);
  assert.equal(checked.result.version, 2);
  assert.equal(checked.calendar.bookings[0].payment, "refunded");
  const stale = { ...calendar, bookings: [{ ...booking, version: 1 }] };
  assert.throws(() => checkedReply(200, { ...reply, calendar: stale }, pending, true));
});

test("a different court or price cannot confirm a new booking", () => {
  const cmd = { key, action: "book", date: booking.date, start: booking.start, court: booking.court,
    price: booking.price, coach: booking.coach };
  const first = { ...reply, lookup: false, result: { ...result, version: 1 }, calendar: { ...calendar,
    bookings: [{ ...booking, version: 1, payment: "unpaid" }] } };
  assert.equal(checkedReply(200, first, { run, command: cmd }).result, first.result);
  for (const change of [{ court: 1 }, { price: 180001 }, { coach: true }, { start: "19:00" }]) {
    assert.throws(() => checkedReply(200, first, { run, command: { ...cmd, ...change } }));
  }
});
