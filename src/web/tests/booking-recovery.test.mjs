import assert from "node:assert/strict";
import test from "node:test";
import { bookingRecovery } from "../lib/booking-recovery.ts";

const id = n => "00000000-0000-0000-0000-" + String(n).padStart(12, "0");
const partition = id(1), venue = id(2), booking = id(3);
const selected = {
  format: 1, key: "attempt_1", venue, service: id(4), edition: id(5), court: id(6), coach: id(7),
  start: "2044-10-30T02:15:00.1234560+02:00", end: "2044-10-30T02:15:00.1234560+01:00",
  minutes: 60, quote: id(8), currency: "XXX", minorUnits: "1100",
};
const encode = patch => JSON.stringify({ ...selected, ...patch });
const original = encode(), next = encode({ key: "new", minorUnits: "1400" });
const answer = (choice = selected) => JSON.stringify({ booking, choice });
const never = () => assert.fail("unexpected read");
function fixture() {
  const values = new Map();
  const tab = {
    getItem: key => values.get(key) ?? null,
    setItem: (key, value) => values.set(key, value),
    removeItem: key => values.delete(key),
  };
  return { tab, values, open: (owner = partition, site = venue) => bookingRecovery(owner, site, () => tab) };
}

test("a fresh instance may read the original choice but not replace or resubmit it", async () => {
  const { open, values } = fixture();
  const sender = open();
  assert.equal(sender.stage(original), "saved");
  assert.equal(sender.stage(original), "pending");
  sender.dispose();
  const reloaded = open();
  assert.equal(reloaded.stage(next), "pending");
  assert.deepEqual([...values.values()], [original]);
  let sent;
  const result = await reloaded.check(async raw => { sent = raw; return answer(); });
  assert.equal(sent, original);
  assert.deepEqual(result, { status: "confirmed", booking, minorUnits: "1100", currency: "XXX", cleared: true });
  assert.equal(values.size, 0);
  assert.deepEqual(await reloaded.check(never), { status: "empty" });
  assert.equal(reloaded.stage(next), "saved");
});

test("zero and exact Int64 totals survive reload, optional coach and negative offsets", async () => {
  for (const minorUnits of ["0", "9223372036854775807"]) {
    const { open } = fixture();
    const raw = encode({ coach: null, minorUnits, key: "_".repeat(64),
      start: "2044-01-15T23:15:00.0000000-03:30", end: "2044-01-16T00:15:00.0000000-03:30" });
    assert.equal(open().stage(raw), "saved");
    const result = await open().check(async pending => answer(JSON.parse(pending)));
    assert.equal(result.minorUnits, minorUnits);
    assert.equal(result.cleared, true);
  }
});

test("same venue in two clubs or profiles, another venue and a separate store stay isolated", async () => {
  const { open, values } = fixture();
  assert.equal(open().stage(original), "saved");
  for (const other of [open(id(9)), open(id(10)), open(partition, id(11)), fixture().open()]) {
    assert.deepEqual(await other.check(never), { status: "empty" });
  }
  assert.equal(open(partition, id(11)).stage(original), "invalid");
  assert.equal(open("").stage(original), "inactive");
  assert.equal(open(id(9)).stage(next), "saved");
  assert.equal((await open().check(async () => answer())).status, "confirmed");
  assert.deepEqual([...values.values()], [next]);
});

test("a different choice at the same price, unknown result and transport errors preserve the pending entry", async () => {
  const { open, values } = fixture();
  const client = open();
  assert.equal(client.stage(original), "saved");
  for (const reply of [null, "", "{", answer() + " ", answer().replace(booking, id(0)),
    answer().replace(booking, "invalid"), answer().replace(booking, booking + '","extra":"data'),
    ...[{ key: "other" }, { quote: id(10) }, { court: id(10) }, { coach: null }, { edition: id(10) },
      { minorUnits: "1400" }, { currency: "YYY" }, { end: selected.end.replace("+01", "+02") }]
      .map(patch => answer({ ...selected, ...patch }))]) {
    assert.deepEqual(await client.check(async () => reply), { status: "unknown" });
  }
  assert.deepEqual(await client.check(async () => { throw new Error("offline"); }), { status: "unknown" });
  assert.deepEqual([...values.values()], [original]);
  assert.equal(client.stage(next), "pending");
});

test("late replies cannot clear a new entry or disclose an old result after switching away and back", async () => {
  for (const replace of [false, true]) {
    const { open, values } = fixture();
    const client = open();
    client.stage(original);
    const delayed = Promise.withResolvers();
    let signal;
    const pending = client.check((raw, current) => { signal = current; return delayed.promise; });
    assert.deepEqual(await client.check(never), { status: "busy" });
    assert.equal(client.stage(next), "pending");
    if (replace) values.set([...values.keys()][0], next);
    else {
      client.dispose();
      assert.equal(signal.aborted, true);
      assert.equal(client.stage(next), "inactive");
      assert.deepEqual(await client.check(never), { status: "inactive" });
      assert.equal(open().stage(next), "pending");
    }
    delayed.resolve(answer());
    assert.deepEqual(await pending, { status: "inactive" });
    assert.deepEqual([...values.values()], [replace ? next : original]);
  }
});

test("blocked storage or an unverified write never authorizes sending", async () => {
  const denied = () => { throw new Error("blocked"); };
  const client = bookingRecovery(partition, venue, denied);
  assert.equal(client.stage(original), "unavailable");
  assert.deepEqual(await client.check(never), { status: "unavailable" });
  const { open, tab } = fixture();
  tab.setItem = denied;
  assert.equal(open().stage(original), "unavailable");
  tab.setItem = () => {};
  assert.equal(open().stage(original), "unavailable");
});

test("failure to clear after a match leaves only a read available", async () => {
  const { open, tab } = fixture();
  open().stage(original);
  tab.removeItem = () => { throw new Error("blocked"); };
  const result = await open().check(async () => answer());
  assert.equal(result.status, "confirmed");
  assert.equal(result.cleared, false);
  assert.equal(open().stage(next), "pending");
});

test("damaged or extended data cannot be saved, sent to lookup or silently overwritten", async () => {
  const { open, values } = fixture();
  const client = open();
  for (const invalid of ["", "null", "x".repeat(641), original + "\n", original.replace("{", '{"format":1,'),
    ...[{ format: 2 }, { key: "a".repeat(65) }, { key: "bad key" }, { court: id(0) }, { coach: selected.court },
      { coach: undefined }, { before: 10 }, { session: "test" }, { minutes: 61 }, { minutes: "60" },
      { minorUnits: 1100 }, { minorUnits: "001" }, { minorUnits: "-1" }, { minorUnits: "9223372036854775808" },
      { currency: "xxx" }, { start: selected.start.replace("10-30", "02-31") },
      { start: selected.start.replace("+02:00", "+15:00") }, { end: selected.end.replace("60+", "70+") }]
      .map(encode)]) {
    assert.equal(client.stage(invalid), "invalid");
    assert.equal(client.stage(original), "saved");
    values.set([...values.keys()][0], invalid);
    assert.deepEqual(await client.check(never), { status: "damaged" });
    assert.equal(client.stage(next), "damaged");
    assert.deepEqual([...values.values()], [invalid]);
    values.clear();
  }
});
