import type { Booking, Calendar, Pending } from "./contract";

type Time = Pick<Booking, "date" | "start" | "court">;
export type TransferComparison = { before: Time; requested?: Time };

function time({ date, start, court }: Time): Time {
  return { date, start, court };
}

// Only compare a fresh submission with the exact version the administrator saw.
// The current row comes from changedBooking, never from a saved draft or a receipt.
export function transferComparison(previous: (Calendar & { run?: string }) | undefined,
  attempt: Pending | undefined, current: Booking): TransferComparison | undefined {
  if (!previous?.run || previous.run !== attempt?.run || current.status !== "confirmed") return;
  const { action, id, version, date, start, court } = attempt.command;
  if ((action !== "move" && action !== "cancel") || current.id !== id || version == null || current.version <= version) return;
  const rows = previous.bookings.filter(b => b.id === id);
  const old = rows[0];
  if (rows.length !== 1 || old.version !== version || old.number !== current.number ||
      old.status !== "confirmed" || !old.canChange) return;
  if (old.date === current.date && old.start === current.start && old.court === current.court) return;
  if (action === "cancel") return { before: time(old) };
  const slots = previous.slots.filter(s => s.date === date && s.start === start && s.court === court);
  if (slots.length !== 1 || slots[0].elapsed || !slots[0].available) return;
  return { before: time(old), requested: time(slots[0]) };
}
