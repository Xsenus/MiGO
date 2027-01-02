import assert from "node:assert/strict";
import test from "node:test";
import { adminPending, clientPending } from "../app/club/admin-pending.ts";

const guid = n => "00000000-0000-0000-0000-" + String(n).padStart(12, "0");
const a = guid(1), other = guid(2), view = "3".repeat(32), fresh = "4".repeat(32);
const run = guid(5);
const command = { action: "book", key: guid(6), customer: "player", date: "2044-01-15",
  start: "12:00", court: 1, price: 110000, coach: false };
const attempt = { command, run };
const changed = { command: { ...command, court: 2 }, run };
function fixture() {
  const values = new Map();
  const tab = {
    getItem: key => values.get(key) ?? null,
    setItem: (key, value) => values.set(key, value),
    removeItem: key => values.delete(key),
  };
  return { tab, values, open: (key = a, page = view) => adminPending(key, page, () => tab) };
}

test("personal requests stay separate from the public profile, other club, guest and administrator", () => {
  const { open, tab, values } = fixture();
  const profile = (partition = a, actor = "player") => clientPending(partition, actor, () => tab);
  const { customer, ...book } = command;
  const saved = { command: book, run };
  tab.setItem("migo.local-club.v1.player.pending", "public");
  assert.equal(profile().load(), undefined);
  assert.equal(profile().stage(saved, false), undefined);
  for (const otherStore of [profile(other), profile(a, "guest"), open()]) {
    assert.equal(otherStore.load(), undefined);
    assert.equal(otherStore.verify(saved, true), "changed");
  }
  assert.equal(profile(guid(0)).load(), "unavailable");
  assert.equal(profile(a, "admin").load(), "unavailable");
  assert.deepEqual(profile().load(), saved);
  assert.equal(profile().verify(saved, true), undefined);
  assert.deepEqual([...values.values()], ["public"]);
});

test("a client can recover the same move, cancellation or simulated provider, never staff actions", () => {
  const { tab, values } = fixture();
  const profile = clientPending(other, "guest", () => tab);
  const entry = { id: guid(9), version: 3, key: command.key };
  const { customer, ...quote } = command;
  const pay = { action: "pay", ...entry };
  for (const request of [{ ...quote, ...entry, action: "move" }, { ...entry, action: "cancel" },
    ...["local", "tbank", "yookassa"].map(provider => ({ ...pay, provider }))]) {
    const saved = { run, command: request };
    assert.equal(profile.stage(saved, false), undefined);
    assert.equal(profile.stage(saved, true), undefined);
    assert.deepEqual(profile.load(), saved);
    assert.equal(profile.verify(saved, true), undefined);
  }
  for (const request of [command, pay, { ...pay, provider: "unknown" }, { ...entry, action: "attend" },
    { ...quote, invitation: guid(7) }, { ...quote, action: "repair" }, { ...quote, actor: "player" }])
    assert.equal(profile.stage({ run, command: request }, false), "damaged");
  assert.equal(values.size, 0);
});

test("a replacement D2 view reads only the same calendar assignment in the same tab", () => {
  const { open, values } = fixture();
  assert.equal(open().stage(attempt, false), undefined);
  assert.deepEqual(open(a, fresh).load(), attempt);
  assert.equal(open(other, fresh).load(), undefined);
  assert.equal(fixture().open().load(), undefined);
  assert.equal(open(other, fresh).stage(changed, false), undefined);
  assert.equal(open(a, fresh).verify(attempt, true), undefined);
  assert.equal(open().load(), undefined);
  assert.deepEqual(open(other).load(), changed);
  assert.equal(values.size, 1);
  assert.ok(!JSON.stringify([...values]).includes(fresh));
});

test("a missing, replaced or different request cannot be retried or erased by an old response", () => {
  const { open, values } = fixture();
  const slot = open();
  assert.equal(slot.stage(attempt, true), "changed");
  assert.equal(slot.stage(attempt, false), undefined);
  assert.equal(slot.stage(attempt, false), "changed");
  assert.equal(slot.stage(changed, false), "changed");
  assert.equal(slot.stage(changed, true), "changed");
  assert.equal(slot.stage(attempt, true), undefined);
  assert.equal(slot.verify(attempt, false), undefined);
  values.set([...values.keys()][0], JSON.stringify(changed));
  assert.equal(slot.verify(attempt, true), "changed");
  assert.deepEqual(slot.load(), changed);
});

test("the legacy pending key is consulted only for its original view", () => {
  const { open, values } = fixture();
  const legacy = "migo.local-club.v1." + view + "admin.pending";
  values.set(legacy, JSON.stringify(attempt));
  assert.equal(open(a, fresh).load(), undefined);
  assert.deepEqual(open().load(), attempt);
  assert.equal(open().verify(attempt, true), undefined);
  assert.equal(values.size, 0);
});

test("staff operations round trip with their original payloads", () => {
  const { open } = fixture();
  const row = { id: guid(11), version: 3, key: guid(9) };
  const time = { date: command.date, start: command.start, court: 1, key: guid(10) };
  for (const cmd of [
    { ...row, action: "attend" }, { ...row, action: "cancel" }, { ...time, action: "repair" },
    { ...command, coach: true, coachId: 7, expectedCourtPrice: 80000 },
    { ...time, ...row, action: "move", coach: false, price: 110000 }
  ]) {
    const saved = { command: cmd, run };
    assert.equal(open().stage(saved, false), undefined);
    assert.deepEqual(open(a, fresh).load(), saved);
    assert.equal(open(a, fresh).verify(saved, true), undefined);
  }
});

test("unknown, damaged or oversized entries are retained without submitting another request", () => {
  const { open, values } = fixture();
  for (const raw of ["", "null", "x".repeat(2049), "{", JSON.stringify({ ...attempt, extra: 1 }),
    ...[{ key: "bad" }, { actor: "admin" }, { action: "unknown" }, { coachId: {} }, { price: null },
        { id: {} }, { version: 1 }, { court: 0 }, { price: -1 }, { coachId: 7 }, { expectedCourtPrice: 80000 },
        { action: "repair" }, { action: "cancel", id: guid(9), version: 1 },
        { action: "move" }, { action: "pay" }].map(patch => JSON.stringify({ command: { ...command, ...patch }, run }))]) {
    assert.equal(open().stage(attempt, false), undefined);
    values.set([...values.keys()][0], raw);
    assert.equal(open().load(), "damaged");
    assert.equal(open().stage(changed, false), "damaged");
    assert.equal(open().verify(attempt, true), "damaged");
    assert.deepEqual([...values.values()], [raw]);
    values.clear();
  }
});

test("no shared fallback on invalid identity, storage denial, write or removal failure", () => {
  const { open, tab } = fixture();
  const deny = () => { throw new Error("blocked"); };
  for (const slot of [adminPending(undefined, view), open(guid(0)), open(a, "invalid"), adminPending(a, view, deny)]) {
    assert.equal(slot.load(), "unavailable");
    assert.equal(slot.stage(attempt, false), "unavailable");
  }
  const save = tab.setItem;
  tab.setItem = deny;
  assert.equal(open().stage(attempt, false), "unavailable");
  tab.setItem = () => {};
  assert.equal(open().stage(attempt, false), "unavailable");
  tab.setItem = save;
  assert.equal(open().stage(attempt, false), undefined);
  tab.removeItem = deny;
  assert.equal(open().verify(attempt, true), "unavailable");
  assert.deepEqual(open().load(), attempt);
});
