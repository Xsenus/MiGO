import assert from "node:assert/strict";
import test from "node:test";
import { checkedSeatCharge } from "../app/club/play/seat-charge.ts";

const receipt = { currency: "RUB", amount: 100050, provider: "local" };

test("exact paid join or acceptance uses the original simulator, including old local commands", () => {
  for (const action of ["join", "accept"]) {
    for (const provider of [undefined, "local", "yookassa", "tbank"]) {
      const command = { action, fee: receipt.amount, provider };
      const charge = { ...receipt, provider: provider ?? "local" };
      assert.deepEqual(checkedSeatCharge(command, charge), charge);
      for (const invalid of [undefined, null, { ...charge, internal: true }, { ...charge, currency: "USD" },
        { ...charge, amount: 100000 }, { ...charge, provider: provider === "tbank" ? "local" : "tbank" }])
        assert.throws(() => checkedSeatCharge(command, invalid));
    }
  }
});

test("corrupt tab and journal values cannot validate each other", () => {
  const paid = { action: "accept", fee: receipt.amount, provider: "other" };
  assert.throws(() => checkedSeatCharge(paid, { ...receipt, provider: paid.provider }));
  for (const amount of [-1, 0.1, 100000001, "100050", null, undefined])
    assert.throws(() => checkedSeatCharge({ action: "join", fee: amount }, { ...receipt, amount }));
});

test("only paid seats carry a charge", () => {
  for (const command of [{ action: "join", fee: 0 }, { action: "accept", fee: 0 }, { action: "wait" },
    { action: "withdraw" }, { action: "decline" }, { action: "leave" }]) {
    assert.equal(checkedSeatCharge(command, undefined), undefined);
    assert.throws(() => checkedSeatCharge(command, receipt));
    assert.throws(() => checkedSeatCharge({ ...command, provider: "local" }, undefined));
  }
});
