import assert from "node:assert/strict";
import test from "node:test";
import { occupiedRecord } from "../app/club/occupied-record.ts";

const time = { date: "2028-02-29", start: "14:00", court: 2 };
const command = { action: "book", ...time };
const slot = { ...time, elapsed: false, available: false };
const current = { ...time, id: "current", status: "confirmed" };
const calendar = { days: [time.date], slots: [slot], bookings: [
  { ...current, id: "cancelled", status: "cancelled" },
  { ...current, id: "other-hour", start: "15:00" },
  { ...current, id: "other-day", date: "2028-03-01" },
  { ...current, id: "other-court", court: 1 },
  current,
] };

test("only an administrator can navigate to the active occupant of this court and hour", () => {
  for (const role of ["player", "guest", "coach"])
    assert.equal(occupiedRecord(role, calendar, command), undefined);
  for (const [action, message] of [["book", "Бронь не создана"], ["repair", "Ремонт не назначен"],
    ["move", "Перенос не выполнен"]]) {
    const notice = occupiedRecord("admin", calendar, { ...command, action, id: "other-hour" });
    assert.equal(notice.id, current.id);
    assert.ok(notice.text.includes(message));
  }
  for (const row of [{ ...current, status: "maintenance" }, { ...current, game: true }])
    assert.equal(occupiedRecord("admin", { ...calendar, bookings: [row] }, command).id, current.id);
});

test("no record for a coach conflict, elapsed hour, missing or ambiguous occupancy", () => {
  for (const slots of [[], [slot, slot], [{ ...slot, elapsed: true }], [{ ...slot, available: true, withCoach: false }]])
    assert.equal(occupiedRecord("admin", { ...calendar, slots }, command), undefined);
  for (const bookings of [[], calendar.bookings.slice(0, -1), [current, { ...current, id: "another" }],
    [current, { ...current, court: 1 }]])
    assert.equal(occupiedRecord("admin", { ...calendar, bookings }, command), undefined);
  assert.equal(occupiedRecord("admin", calendar, { ...command, action: "move", id: current.id }), undefined);
  assert.equal(occupiedRecord("admin", calendar, { ...command, action: "pay" }), undefined);
  assert.equal(occupiedRecord("admin", undefined, command), undefined);
  assert.equal(occupiedRecord("admin", calendar, undefined), undefined);
});
