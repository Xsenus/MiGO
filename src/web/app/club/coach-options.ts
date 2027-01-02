import type { Booking, Slot, Trainer } from "./contract";
import type { Draft } from "./draft-price";

// The matrix and trainer comparison must agree, including a change of court within one lesson.
export function available(slot: Slot, draft: Pick<Draft, "coach" | "coachId">, moving?: Booking) {
  if (slot.elapsed || !slot.available) return false;
  const sameLesson = moving?.coach && moving.date === slot.date && moving.start === slot.start &&
    (moving.coachId ?? undefined) === draft.coachId;
  const free = slot.availableCoaches == null ? slot.withCoach :
    draft.coachId != null && slot.availableCoaches.includes(draft.coachId);
  return !draft.coach || free || !!sameLesson;
}

// Project the server's availability for one local hour. Shift labels alone do not account for
// other lessons or holds. Keep the actual slot for each court so its price split is not lost.
export function coachOptions(slots: Slot[], coaches: Trainer[], date: string, start: string, moving?: Booking) {
  const hour = slots.filter(slot => slot.date === date && slot.start === start &&
    slot.availableCoaches != null && (moving?.payment !== "paid" || slot.coachedPrice === moving.price))
    .sort((a, b) => a.court - b.court);
  return coaches.flatMap(trainer => {
    if (!trainer.enabled) return [];
    const courts = hour.filter(slot => available(slot, { coach: true, coachId: trainer.id }, moving));
    return courts.length ? [{ trainer, courts }] : [];
  });
}

export function coachHours(slots: Slot[], coaches: Trainer[], date: string, preferred?: string, moving?: Booking) {
  const hours = [...new Set(slots.filter(slot => slot.date === date && !slot.elapsed).map(slot => slot.start))].sort();
  const results = new Map(hours.map(hour => [hour, coachOptions(slots, coaches, date, hour, moving)]));
  // Default to the first possible lesson only when there was no explicit choice or conflict.
  const start = preferred || hours.find(hour => results.get(hour)?.length) || hours[0];
  return { hours, results, start, options: results.get(start) ?? [] };
}
