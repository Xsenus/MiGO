import assert from "node:assert/strict";
import test from "node:test";
import { decisionStore, DecisionStorageError } from "../app/club/play/decision.ts";

const id = n => "76000000-0000-4000-8000-" + String(n).padStart(12, "0");
const original = { actor: "admin", run: id(1), command: { key: id(2), id: id(3), action: "cancel", revision: 3 },
  slot: { date: "2044-01-16", start: "14:00", court: 1 } };
const held = { ...original, command: { ...original.command, action: "hold" } };

function context() {
  const values = new Map();
  const storage = () => ({ getItem: k => values.get(k) ?? null, setItem: (k, v) => values.set(k, v),
    removeItem: k => values.delete(k) });
  const forView = (n, v) => decisionStore(id(n), v.repeat(32), storage);
  return { values, forView, first: forView(4, "a") };
}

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
