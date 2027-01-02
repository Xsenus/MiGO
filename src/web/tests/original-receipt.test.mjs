import assert from "node:assert/strict";
import test from "node:test";
import { checkedClientOriginal, checkedOriginal, receiptBooking, receiptNumber } from "../app/club/contract.ts";

const run = "00000000-0000-0000-0000-000000000001";
const id = "00000000-0000-0000-0000-000000000002";
const slot = { date: "2044-01-15", start: "09:00", court: 2 };
const byNumber = { number: "MG-0008" };
const price = { currency: "RUB", court: 110050, coach: 0, total: 110050 };
const receipt = { ...byNumber, ...slot, id, kind: "book", price, currentVersion: 3 };

test("personal search binds both selectors and empty answers to this profile and launch", () => {
  const partition = "00000000-0000-0000-0000-000000000003";
  const reply = { run, clientPartition: partition, receipt };
  for (const query of [slot, byNumber]) {
    const check = patch => checkedClientOriginal({ ...reply, ...patch }, run, query, partition);
    assert.equal(check({}), receipt);
    assert.equal(check({ receipt: null }), null);
    for (const patch of [{ run: id }, { clientPartition: id }, { clientPartition: undefined }, { actor: "guest" },
      { clientPartition: id, receipt: null }, { receipt: { ...receipt, kind: "repair", price: null } }])
      assert.throws(() => check(patch));
    for (const value of ["", "other", "00000000-0000-0000-0000-000000000000"])
      assert.throws(() => checkedClientOriginal({ ...reply, clientPartition: value }, run, query, value));
  }
});

test("the current card must be unique, at least as recent and independent of the original split", () => {
  const moved = { ...slot, ...byNumber, id, start: "12:00", price: 180000, version: 3,
    status: "confirmed", game: false, coach: false };
  assert.equal(receiptBooking(receipt, [moved]), moved);
  assert.equal(receiptBooking(receipt, [{ ...moved, version: 4 }]).price, 180000);
  for (const patch of [{ version: 2 }, { game: true }, { game: undefined }, { price: 0 },
    { status: "maintenance" }, { id: run }, { number: "MG-0001" }])
    assert.equal(receiptBooking(receipt, [{ ...moved, ...patch }]), undefined);
  for (const patch of [{}, { id: run }, { number: "MG-0001" }])
    assert.equal(receiptBooking(receipt, [moved, { ...moved, ...patch }]), undefined);
  assert.equal(receipt.price.total, 110050);
  const repair = { ...receipt, kind: "repair", price: null };
  const cancelled = { ...moved, status: "cancelled", price: 0 };
  assert.equal(receiptBooking(repair, [cancelled]), cancelled);
  assert.equal(receiptBooking(repair, [moved]), undefined);
});

test("first version must match original placement, status, coach presence and price", () => {
  const first = { ...receipt, currentVersion: 1 };
  const current = { ...slot, ...byNumber, id, version: 1, price: price.total,
    status: "confirmed", coach: true, game: false };
  assert.equal(receiptBooking(first, [current]), current);
  for (const patch of [{ start: "10:00" }, { court: 3 }, { price: price.total + 1 },
    { coach: false }, { status: "cancelled" }])
    assert.equal(receiptBooking(first, [{ ...current, ...patch }]), undefined);
});

test("original calendar reference retains the entire number without JS rounding", () => {
  for (const value of ["0008", "mg-0008", "  № MG-0008  "]) assert.equal(receiptNumber(value), "MG-0008");
  assert.equal(receiptNumber("9223372036854775807"), "MG-9223372036854775807");
  for (const value of ["0", "0000", "00008", "MG-8", "mg-00080", "9223372036854775808", "42!"])
    assert.equal(receiptNumber(value), null);
});

test("number or slot finds the same original, a repair has no price and no match means no receipt", () => {
  for (const query of [slot, byNumber]) {
    assert.equal(checkedOriginal({ run, receipt }, run, query), receipt);
    const repair = { ...receipt, kind: "repair", price: null };
    assert.equal(checkedOriginal({ run, receipt: repair }, run, query), repair);
    assert.equal(checkedOriginal({ run, receipt: null }, run, query), null);
  }
});

test("mismatched slot, reference, amount, run and unexpected personal fields fail closed", () => {
  const check = (patch, query = slot) => checkedOriginal({ run, receipt: { ...receipt, ...patch } }, run, query);
  for (const patch of [{ date: "2044-01-16" }, { start: "10:00" }, { court: 3 }, { price: null },
    { price: { ...price, total: 99 } }, { price: { ...price, coach: 1 } }, { price: { ...price, currency: "USD" } },
    { kind: "repair" }, { player: "Test" }, { currentVersion: 0 }, { number: "other" }, { id: "" }])
    assert.throws(() => check(patch));
  assert.throws(() => check({ number: "MG-0042" }, byNumber));
  assert.throws(() => check({ date: "2044-02-31" }, byNumber));
  assert.throws(() => checkedOriginal({ run: id, receipt }, run, slot));
  assert.throws(() => checkedOriginal({ run, receipt, key: "unexpected" }, run, slot));
});
