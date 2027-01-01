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

test("a personal calendar rejects malformed partitions and inconsistent payment providers", () => {
  const intent = { run, command: { ...pending.command, provider: "tbank" } };
  const verified = { ...calendar, clientPartition: id, bookings: [{ ...booking, provider: "tbank" }] };
  assert.equal(checkedReply(200, { ...reply, calendar: verified }, intent, true).result, result);
  for (const clientPartition of ["", 1, {}, "00000000-0000-0000-0000-000000000000"])
    assert.throws(() => checkedReply(200, { ...reply, calendar: { ...verified, clientPartition } }, intent, true));
  for (const provider of [null, undefined, "local", "yookassa"])
    assert.throws(() => checkedReply(200, { ...reply, calendar: { ...verified,
      bookings: [{ ...booking, provider }] } }, intent, true));
});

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

test("coached booking and move receipts bind both components to the reviewed quote", () => {
  const cmd = { ...pending.command, action: "move", coach: true, price: booking.price, expectedCourtPrice: 120000 };
  const entry = { ...booking, coach: true };
  const receiptPrice = { currency: "RUB", court: 120000, coach: 60000, total: booking.price };
  const response = { ...reply, calendar: { ...calendar, bookings: [entry] }, receiptPrice };
  const check = (price, command = cmd) => checkedReply(200, { ...response, receiptPrice: price }, { run, command }, true);
  assert.deepEqual(check(receiptPrice).receiptPrice, receiptPrice);
  for (const change of [{ currency: "USD" }, { total: 1 }, { court: 130000, coach: 50000 },
    { coach: 60001 }, { coach: null }, { coach: -1 }, { court: 0 }, { court: "120000" }, { coach: 0.1 },
    { coach: undefined }, { tariffRevision: 7 }]) {
    assert.throws(() => check({ ...receiptPrice, ...change }));
  }
  assert.throws(() => check(null));
  assert.throws(() => check(undefined));
  const { expectedCourtPrice, ...legacy } = cmd;
  assert.equal(check(undefined, legacy).receiptPrice, undefined);
  const updated = { ...response, calendar: { ...calendar, bookings: [{ ...entry, version: 3, price: 210000 }] } };
  assert.deepEqual(checkedReply(200, updated, { run, command: cmd }, true).receiptPrice, receiptPrice);
  assert.throws(() => checkedReply(200, { ...response, result: null }, { run, command: cmd }, true));
  assert.throws(() => checkedReply(200, { ...reply, receiptPrice }, pending, true));
});

test("zero coaching fee and a court without a coach stay different", () => {
  for (const coach of [false, true]) {
    const cmd = { key, action: "book", coach, price: booking.price, ...(coach && { expectedCourtPrice: booking.price }) };
    const receiptPrice = { currency: "RUB", court: booking.price, coach: coach ? 0 : null, total: booking.price };
    const response = { ...reply, lookup: false, result: { ...result, version: 1 }, receiptPrice,
      calendar: { ...calendar, bookings: [{ ...booking, coach, version: 1 }] } };
    assert.deepEqual(checkedReply(200, response, { run, command: cmd }).receiptPrice, receiptPrice);
    assert.throws(() => checkedReply(200, { ...response, receiptPrice: { ...receiptPrice, coach: coach ? null : 0 } },
      { run, command: cmd }));
  }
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
