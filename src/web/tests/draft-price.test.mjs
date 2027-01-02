import test from "node:test";
import assert from "node:assert/strict";
import { comparisonPrice, draftPrice, readDraftPrice } from "../app/club/draft-price.ts";

const run = "58b70e95-7c09-486e-b8bb-5f24bec78b2f";
const time = { date: "2028-02-29", start: "14:00", court: 1 };
const choice = { ...time, coach: true, coachId: 5, customer: "player", repair: false };
const slot = { ...time, available: true, elapsed: false, price: 160000, coachedPrice: 210000 };

test("live revisions compare consecutive prices, reload and unchanged reads keep the comparison", () => {
  const second = { ...slot, price: 170000 };
  const third = { ...slot, price: 187654, coachedPrice: 230864 };
  const first = draftPrice("player", choice, run, slot);
  const draft = { ...choice, priceAtChoice: first };
  assert.deepEqual(comparisonPrice("player", draft, run, second, slot), first);
  assert.deepEqual(comparisonPrice("player", draft, run, second, second), first);
  assert.deepEqual(comparisonPrice("player", draft, run, third), first);
  const previous = comparisonPrice("player", draft, run, third, second);
  assert.deepEqual(previous, draftPrice("player", choice, run, second));
  assert.deepEqual(comparisonPrice("player", { ...draft, priceAtChoice: previous }, run, third), previous);
  assert.equal(comparisonPrice("player", draft, "d712def7-8fa4-49e3-880a-79d28cd3e562", third), undefined);
  assert.equal(comparisonPrice("player", draft, run, { ...third, available: false }, second), undefined);
});

test("the tab remembers the quoted split even if the total remains the same", () => {
  const hint = draftPrice("player", choice, run, slot);
  const updated = draftPrice("player", choice, run, { ...slot, price: 170000 });
  assert.equal(hint.total, updated.total);
  assert.notEqual(hint.court, updated.court);
  assert.deepEqual(readDraftPrice({ ...hint, ignored: true }, "player", choice), hint);
  assert.deepEqual(Object.keys(hint).sort(), ["choice", "court", "run", "total"]);
});

test("binding includes role, customer, exact coach and the source version for moves", () => {
  const move = { id: "original", version: 3 };
  const draft = { ...choice, move };
  const hint = draftPrice("admin", draft, run, slot);
  assert.equal(readDraftPrice(hint, "admin", draft).court, slot.price);
  for (const change of [{ date: "2028-03-01" }, { court: 2 }, { start: "16:00" }, { customer: "guest" },
    { coachId: 2 }, { coach: false }, { repair: true }, { move: undefined },
    { move: { ...move, id: "another" } }, { move: { ...move, version: 4 } }]) {
    assert.equal(readDraftPrice(hint, "admin", { ...draft, ...change }), undefined);
  }
  for (const role of ["player", "guest", "coach"]) assert.equal(readDraftPrice(hint, role, draft), undefined);
});

test("no quote for a closed or different slot, a repair, or a trainer schedule", () => {
  for (const change of [{ start: "13:00" }, { court: 2 }, { date: "2028-03-01" }, { available: false }, { elapsed: true }]) {
    assert.equal(draftPrice("guest", choice, run, { ...slot, ...change }), undefined);
  }
  assert.equal(draftPrice("coach", choice, run, slot), undefined);
  assert.equal(draftPrice("admin", { ...choice, repair: true }, run, slot), undefined);
  assert.equal(draftPrice("guest", choice, run), undefined);
});

test("old or malformed amounts are ignored, including a surcharge without a trainer", () => {
  const hint = draftPrice("guest", choice, run, slot);
  for (const change of [{ run: "x" }, { choice: null }, { court: 0 }, { court: 1.1 }, { court: "1" },
    { total: 0 }, { total: "200000" }, { total: Infinity }, { total: 100160001 },
    { total: 100000001, court: 100000001 }]) {
    assert.equal(readDraftPrice({ ...hint, ...change }, "guest", choice), undefined);
  }
  assert.equal(readDraftPrice(undefined, "guest", choice), undefined);
  const alone = { ...choice, coach: false, coachId: undefined };
  const court = draftPrice("guest", alone, run, slot);
  assert.equal(court.total, slot.price);
  assert.equal(readDraftPrice({ ...court, total: slot.coachedPrice }, "guest", alone), undefined);
  assert.equal(draftPrice("guest", choice, run, { ...slot, coachedPrice: slot.price }).total, slot.price);
});
