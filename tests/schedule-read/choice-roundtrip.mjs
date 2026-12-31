import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import { bookingRecovery } from "../../src/web/lib/booking-recovery.ts";

// Offline Node 24 Web Storage. Synthetic documents and public storage IDs only.
const [selection, reply, a, b, replacement] = readFileSync(0, "utf8").split(/\r?\n/);
const { venue, minorUnits, currency } = JSON.parse(selection);
const { booking } = JSON.parse(reply);
assert.equal(minorUnits, "1100");
assert.notEqual(a, b);
assert.equal(replacement, a);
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

const reloaded = bookingRecovery(replacement, venue);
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
