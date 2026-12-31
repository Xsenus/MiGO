import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import { bookingRecovery } from "../../src/web/lib/booking-recovery.ts";

// Offline Node 24 Web Storage. Only the two synthetic documents from the D5 read enter this process.
const [selection, reply] = readFileSync(0, "utf8").split(/\r?\n/);
const { venue, minorUnits, currency } = JSON.parse(selection);
const { booking } = JSON.parse(reply);
assert.equal(minorUnits, "1100");
const a = "10000000-0000-0000-0000-000000000001";
const b = "10000000-0000-0000-0000-000000000002";
const first = bookingRecovery(a, venue);
assert.equal(first.stage(selection), "saved");
first.dispose();

const other = bookingRecovery(b, venue);
assert.deepEqual(await other.check(assert.fail), { status: "empty" });
assert.equal(other.stage(selection), "saved");
const switched = bookingRecovery(a, venue);
const late = switched.check(async () => reply);
switched.dispose();
assert.deepEqual(await late, { status: "inactive" });

const reloaded = bookingRecovery(a, venue);
assert.equal(reloaded.stage(selection), "pending");
assert.deepEqual(await reloaded.check(async () => null), { status: "unknown" });
let submitted;
const result = await reloaded.check(async pending => {
  submitted = pending;
  return reply;
});
assert.deepEqual(result, { status: "confirmed", booking, minorUnits, currency, cleared: true });
assert.deepEqual(await reloaded.check(assert.fail), { status: "empty" });
assert.equal(other.stage(selection), "pending");
process.stdout.write(submitted);
