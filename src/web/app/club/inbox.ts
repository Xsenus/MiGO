import type { ClubNotice } from "./contract";

export const messages: Record<ClubNotice["kind"], string> = {
  book: "Бронь подтверждена", move: "Бронь перенесена", cancel: "Бронь отменена",
  pay: "Тестовая оплата прошла", decision: "Недобор участников", hold: "Игра состоится",
  seat_offer: "Вам предложили место в игре", court_offer: "Вам предложили корт",
  game_cancelled: "Игра отменена", refund_requested: "Запрошен полный возврат за место",
};

type Entry = Omit<ClubNotice, "deliveries"> & { deliveries: ClubNotice["deliveries"] | null };

function validDay(date: string) {
  if (typeof date !== "string" || date.startsWith("0000") || !/^\d{4}-\d{2}-\d{2}$/.test(date)) return false;
  const parsed = new Date(date);
  return Number.isFinite(parsed.getTime()) && parsed.toISOString().slice(0, 10) === date;
}

function validEvent(row: ClubNotice) {
  return row && typeof row.kind === "string" && Object.hasOwn(messages, row.kind) &&
    Number.isInteger(row.court) && row.court >= 1 && row.court <= 3 && validDay(row.date) &&
    typeof row.start === "string" && /^(?:09|1\d|20):00$/.test(row.start) &&
    typeof row.created === "string" && validDay(row.created.slice(0, 10)) &&
    /^T(?:[01]\d|2[0-3]):[0-5]\d:[0-5]\d(?:\.\d{1,7})?\+07:00$/.test(row.created.slice(10));
}

// A second channel is meaningful only after a definite refusal on the first.
function validDeliveries(items: ClubNotice["deliveries"]) {
  return items === undefined || (Array.isArray(items) && items.length <= 2 &&
    items.every(d => d && (d.channel === "telegram" || d.channel === "max") &&
      (d.outcome === "delivered" || d.outcome === "failed" || d.outcome === "unknown")) &&
    (items.length < 2 || (items[0].outcome === "failed" && items[0].channel !== items[1].channel)));
}

// Notification data is optional. Its failure must not invalidate a booking receipt
// or remove other events. The server returns at most twelve, already in club time.
export function readInbox(notices: ClubNotice[] | undefined) {
  const entries: Entry[] = [];
  if (notices === undefined) return { entries, incomplete: false };
  if (!Array.isArray(notices) || notices.length > 12) return { entries, incomplete: true };
  let incomplete = false;
  for (const row of notices) {
    if (!validEvent(row)) {
      incomplete = true;
      continue;
    }
    const valid = validDeliveries(row.deliveries);
    if (!valid) incomplete = true;
    entries.push({ ...row, deliveries: valid ? row.deliveries : null });
  }
  return { entries, incomplete };
}
