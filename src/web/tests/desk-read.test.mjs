import assert from "node:assert/strict";
import test from "node:test";
import { checkedDeskRead } from "../app/club/desk-read.ts";

const receipt = { id: "one", number: "MG-0001", version: 2, canRecheck: true };
const original = { ...receipt, date: "2028-02-29", start: "14:00", court: 1, price: 120000, coach: false,
  game: false, status: "confirmed", payment: "unpaid", canChange: true };
const moved = { ...original, version: 3, start: "15:00", court: 2, price: 160000 };
const other = { ...original, id: "other", number: "MG-0002" };

test("recheck the exact receipt or report an absent record without guessing the reason", () => {
  assert.equal(checkedDeskRead([original], [other, original], receipt), original);
  assert.equal(checkedDeskRead([original], [moved], receipt), moved);
  assert.equal(checkedDeskRead([moved], [other], receipt), undefined);
  const cancelled = { ...moved, version: 4, status: "cancelled", payment: "requested" };
  assert.equal(checkedDeskRead([moved], [cancelled], receipt), cancelled);
  // A refund acknowledgement and time-based permissions do not bump the booking version.
  const refunded = { ...cancelled, payment: "refunded", canChange: false };
  assert.equal(checkedDeskRead([cancelled], [refunded], receipt), refunded);
});

test("do not confuse another number, game or duplicate with a known receipt", () => {
  for (const rows of [[other, { ...moved, number: other.number }], [{ ...moved, id: "other" }],
    [moved, moved], [moved, { ...moved, id: "another" }], [{ ...moved, game: true }]]) {
    assert.throws(() => checkedDeskRead([original], rows, receipt));
    assert.throws(() => checkedDeskRead(rows, [moved], receipt));
  }
  assert.throws(() => checkedDeskRead([], [moved], receipt));
  assert.throws(() => checkedDeskRead([{ ...original, version: 1 }], [moved], receipt));
});

test("a plain refresh or a receipt recheck cannot downgrade a previously observed booking", () => {
  for (const change of [{ version: 2 }, { court: 1 }, { start: "11:00" }, { date: "2028-03-01" },
    { price: 1 }, { coach: true }, { coachId: 7 }, { status: "cancelled" }, { number: "MG-0003" }]) {
    const older = { ...moved, ...change };
    assert.throws(() => checkedDeskRead([moved], [older]));
    assert.throws(() => checkedDeskRead([moved], [older], receipt));
  }
  assert.throws(() => checkedDeskRead([moved, other], [moved, { ...other, court: 3 }], receipt));
});
