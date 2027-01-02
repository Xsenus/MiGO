import type { Booking, ReceiptPrice } from "./contract";

export type CalendarReceipt = Pick<Booking, "id" | "number" | "version"> & {
  price?: ReceiptPrice;
  canRecheck: boolean;
};

function receiptRow(rows: Booking[], receipt: CalendarReceipt) {
  const matches = rows.filter(b => b.id === receipt.id || b.number === receipt.number);
  if (!matches.length) return;
  const row = matches[0];
  if (matches.length !== 1 || row.id !== receipt.id || row.number !== receipt.number ||
      row.game !== false || row.version < receipt.version) throw new Error("unverified booking");
  return row;
}

// Within one admin session the last observed version can be newer than the receipt.
// The week can advance. Missing bookings are not evidence of cancellation.
export function checkedDeskRead(previous: Booking[], rows: Booking[], receipt?: CalendarReceipt) {
  const known = new Map(previous.map(b => [b.id, b]));
  for (const row of rows) {
    const old = known.get(row.id);
    if (!old || old.game) continue;
    if (row.number !== old.number || row.version < old.version ||
        (row.version === old.version && (row.date !== old.date || row.start !== old.start ||
          row.court !== old.court || row.status !== old.status || row.price !== old.price ||
          row.coach !== old.coach || row.coachId !== old.coachId))) throw new Error("older or inconsistent calendar");
  }
  if (!receipt) return;
  if (!receiptRow(previous, receipt)) throw new Error("missing original booking");
  return receiptRow(rows, receipt);
}
