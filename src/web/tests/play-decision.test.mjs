import assert from "node:assert/strict";
import test from "node:test";
import { decisionStore, DecisionStorageError, isCreation, sameCreation, isLineCreation, sameLine } from "../app/club/play/decision.ts";

const id = n => "76000000-0000-4000-8000-" + String(n).padStart(12, "0");
const original = { actor: "admin", run: id(1), command: { key: id(2), id: id(3), action: "cancel", revision: 3 },
  slot: { date: "2044-01-16", start: "14:00", court: 1 } };
const held = { ...original, command: { ...original.command, action: "hold" } };
const terms = { minimum: 2, capacity: 4, cutoffMinutes: 60, fee: 75000, seats: { order: "fifo", minutes: 15, rejoin: true } };
const create = { key: id(2), action: "create", ...original.slot, coach: true, coachId: 6, terms, shortWindow: false };

test("a game creation has one tab record with its exact terms, shared with the underfill slot", () => {
  const { values, first, forView } = context();
  const pending = { actor: "admin", run: original.run, command: create };
  first.add(pending);
  assert.deepEqual(forView(4, "b").load(), pending);
  assert.equal(forView(5, "a").load(), undefined);
  assert.throws(() => first.add(held), DecisionStorageError);
  first.remove(pending);
  for (const diff of [{ id: id(8) }, { date: "2044-02-31" }, { coach: false }, { coachId: 0 }, { terms: null },
    { terms: { ...terms, seats: { ...terms.seats, code: "x" } } }, { terms: { ...terms, fee: "0" } },
    { terms: { ...terms, seats: { ...terms.seats, rejoin: null } } }, { shortWindow: undefined }]) {
    assert.throws(() => first.add({ ...pending, command: { ...create, ...diff } }), DecisionStorageError);
    assert.equal(values.size, 0);
  }
});

test("a current game can change state but cannot change the confirmed time, price, queue or trainer", () => {
  const row = { ...create, id: id(9), revision: 3, phase: "cancelled" };
  assert.equal(sameCreation(row, create), true);
  for (const diff of [{ date: "2044-03-16" }, { start: "13:00" }, { court: 3 }, { coach: false }, { coachId: 5 },
    { terms: { ...terms, capacity: 3 } }, { terms: { ...terms, minimum: 1 } }, { terms: { ...terms, fee: 60000 } },
    { terms: { ...terms, cutoffMinutes: 1 } }, { terms: { ...terms, seats: { ...terms.seats, minutes: 10 } } }])
    assert.equal(sameCreation({ ...row, ...diff }, create), false);
  const auto = { ...create, coachId: undefined };
  assert.ok(isCreation(auto) && isCreation(JSON.parse(JSON.stringify(auto))));
  assert.ok(sameCreation({ ...row, coachId: 5 }, auto));
  assert.equal(sameCreation({ ...row, coachId: null }, auto), false);
  assert.ok(sameCreation({ ...row, coach: false, coachId: null }, { ...auto, coach: false }));
});

function context() {
  const values = new Map();
  const storage = () => ({ getItem: k => values.get(k) ?? null, setItem: (k, v) => values.set(k, v),
    removeItem: k => values.delete(k) });
  const forView = (n, v, queue) => decisionStore(id(n), v.repeat(32), storage, queue);
  return { values, forView, first: forView(4, "a") };
}

test("court creation binds the bundle and policy without borrowing a game slot or a live price", () => {
  const { values, first, forView } = context();
  const court = forView(4, "a", "court");
  const command = { action: "create", key: id(2), ...original.slot, coach: true, policy: terms.seats };
  const pending = { actor: "admin", run: original.run, command };
  assert.ok(isLineCreation(command));
  assert.ok(sameLine({ ...command, revision: 3, price: 180000, reserved: true }, command));
  assert.throws(() => first.add(pending), DecisionStorageError);
  for (const diff of [{ coach: false }, { start: "09:00" }, { court: 2 }, { date: "2044-01-17" },
    ...[{ minutes: 25 }, { order: "manual" }, { rejoin: false }].map(p => ({ policy: { ...terms.seats, ...p } }))])
    assert.equal(sameLine({ ...command, ...diff }, command), false, JSON.stringify(diff));
  for (const diff of [{ coach: null }, { coachId: 5 }, { id: id(3) }, { terms }, { price: 1 }, { policy: null },
    ...[{ minutes: 0 }, { minutes: 1441 }, { order: "x" }, { key: "x" }].map(p => ({ policy: { ...terms.seats, ...p } }))])
    assert.throws(() => court.add({ ...pending, command: { ...command, ...diff } }), DecisionStorageError);
  court.add(pending);
  first.add(held);
  assert.deepEqual(forView(4, "b", "court").load(), pending);
  assert.equal(forView(5, "a", "court").load(), undefined);
  court.remove(pending);
  assert.equal(values.size, 1);
});

test("court and game invitations stay separate even with the same key, target and signed view", () => {
  const { values, first, forView } = context();
  const court = forView(4, "a", "court");
  const seat = { ...original, queue: "seat", command: { ...original.command, action: "invite", nominee: "guest" } };
  const line = { ...seat, queue: "court", command: { ...seat.command, nominee: "player" } };
  for (const bad of [held, seat, { actor: "admin", run: original.run, command: create }])
    assert.throws(() => court.add(bad), DecisionStorageError);
  assert.throws(() => first.add(line), DecisionStorageError);
  for (const change of [{ nominee: "admin" }, { nominee: null }, { fee: 0 }, { name: "x" }, { revision: 0 }])
    assert.throws(() => first.add({ ...seat, command: { ...seat.command, ...change } }), DecisionStorageError);
  first.add(seat);
  court.add(line);
  assert.equal(values.size, 2);
  assert.deepEqual(forView(4, "b", "court").load(), line);
  assert.deepEqual(forView(4, "c", "seat").load(), seat);
  for (const other of [5, 6]) for (const queue of ["court", "seat"])
    assert.equal(forView(other, "a", queue).load(), undefined);
  assert.throws(() => first.remove(line), DecisionStorageError);
  court.remove(line);
  assert.deepEqual(first.load(), seat);
  first.remove(seat);
  assert.equal(values.size, 0);
});

test("decisions follow the same assignment across views and cannot cross two clubs or administrators", () => {
  const { values, forView, first } = context();
  first.add(original);
  const same = forView(4, "b");
  assert.deepEqual(same.load(), original);
  for (const other of [forView(5, "a"), forView(6, "c")]) {
    assert.equal(other.load(), undefined);
    assert.throws(() => other.remove(original), DecisionStorageError);
    other.add(held);
  }
  assert.throws(() => same.add(held), DecisionStorageError);
  assert.throws(() => same.remove(held), DecisionStorageError);
  assert.deepEqual(first.load(), original);
  same.remove(same.load());
  assert.equal(first.load(), undefined);
  assert.equal(values.size, 2);
});

test("unknown commands or corrupt tab data cannot be written, sent, replaced or discarded", () => {
  const { values, first } = context();
  const field = "migo.play.decision." + id(4);
  for (const bad of [{ actor: "player" }, { run: "x" }, { slot: null }, { view: "x" }, { slot: { ...original.slot, court: 4 } },
    ...[{ action: "create" }, { action: "invite" }, { id: null }, { fee: 100 }, { revision: 0 }, { revision: 1.5 },
      { key: "00000000-0000-0000-0000-000000000000" }].map(diff => ({ command: { ...original.command, ...diff } }))]) {
    assert.throws(() => first.add({ ...original, ...bad }), DecisionStorageError);
    assert.equal(values.size, 0);
  }
  for (const text of ["{", "null", JSON.stringify({ ...original, clientPartition: id(5) }), "x".repeat(1025)]) {
    values.set(field, text);
    assert.throws(() => first.load(), DecisionStorageError);
    assert.throws(() => first.add(original), DecisionStorageError);
    assert.throws(() => first.remove(original), DecisionStorageError);
    assert.equal(values.get(field), text);
  }
});

test("an invalid staff binding or storage refusing a write cannot stage a decision", () => {
  const discard = () => ({ getItem: () => null, setItem() {}, removeItem() {} });
  const view = "a".repeat(32);
  for (const store of [decisionStore(undefined, view, discard), decisionStore(id(1), "x", discard),
    decisionStore(id(1), view, discard), decisionStore(id(1), view, () => { throw Error(); })])
    assert.throws(() => store.add(original), DecisionStorageError);
});
