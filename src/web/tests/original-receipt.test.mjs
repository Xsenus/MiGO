import assert from "node:assert/strict";
import test from "node:test";
import { checkedOriginal, receiptNumber } from "../app/club/contract.ts";

const run = "00000000-0000-0000-0000-000000000001";
const id = "00000000-0000-0000-0000-000000000002";
const slot = { date: "2044-01-15", start: "09:00", court: 2 };
const byNumber = { number: "MG-0008" };
const price = { currency: "RUB", court: 110050, coach: 0, total: 110050 };
const receipt = { ...byNumber, ...slot, id, kind: "book", price, currentVersion: 3 };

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
