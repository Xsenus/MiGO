import assert from "node:assert/strict";
import test from "node:test";
import { transferComparison } from "../app/club/transfer-comparison.ts";

const before = { date: "2028-02-29", start: "14:00", court: 3 };
const requested = { ...before, start: "15:00" };
const old = { ...before, id: "first", number: "MG-0001", version: 3, canChange: true,
  status: "confirmed", player: "Игрок", price: 88800 };
const current = { ...old, version: 5, court: 2 };
const slot = { ...requested, available: true, elapsed: false, price: 88800 };
const previous = { run: "one", bookings: [old], slots: [slot] };
const command = { action: "move", id: old.id, version: old.version, ...requested };
const attempt = { run: "one", command };

test("the stale move compares three times without retaining personal or price data", () => {
  for (const change of [{ court: 1 }, { start: "15:00" }, { date: "2028-03-01" }])
    assert.deepEqual(transferComparison(previous, attempt, { ...old, version: 4, ...change }), { before, requested });
  const cancel = { action: "cancel", id: old.id, version: old.version };
  assert.deepEqual(transferComparison(previous, { ...attempt, command: cancel }, current), { before });
});

test("reject another run, ambiguous records, mismatched versions and unrelated changes", () => {
  for (const source of [undefined, { ...previous, run: "two" }, { ...previous, run: undefined }])
    assert.equal(transferComparison(source, attempt, current), undefined);
  for (const bookings of [[], [old, old], [{ ...old, id: "other" }], [{ ...old, number: "MG-0002" }],
    [{ ...old, version: 4 }], [{ ...old, canChange: false }], [{ ...old, status: "cancelled" }]])
    assert.equal(transferComparison({ ...previous, bookings }, attempt, current), undefined);
  for (const row of [old, { ...old, version: 4, payment: "paid" }, { ...current, id: "other" },
    { ...current, version: 2 }, { ...current, status: "attended" }, { ...current, status: "cancelled" }])
    assert.equal(transferComparison(previous, attempt, row), undefined);
  for (const action of ["attend", "pay", "book", "repair"])
    assert.equal(transferComparison(previous, { ...attempt, command: { ...command, action } }, current), undefined);
});

test("a proposed time requires one available slot from the reviewed calendar", () => {
  for (const slots of [[], [slot, slot], [{ ...slot, elapsed: true }], [{ ...slot, available: false }],
    [{ ...slot, court: 1 }], [{ ...slot, date: "2028-03-01" }], [{ ...slot, start: "16:00" }]])
    assert.equal(transferComparison({ ...previous, slots }, attempt, current), undefined);
});
