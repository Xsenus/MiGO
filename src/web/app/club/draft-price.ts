import type { Actor, Command, Slot } from "./contract";

export type Draft = {
  date?: string;
  court?: number;
  start?: string;
  coach: boolean;
  coachId?: number;
  repair: boolean;
  customer: "player" | "guest";
  move?: Pick<Command, "id" | "version">;
  priceAtChoice?: DraftPrice;
};

// Only a comparison for the current tab. Never a source of amounts for a command.
type DraftPrice = { run: string; choice: string; court: number; total: number };

function choiceKey(role: Actor, d: Draft) {
  if (role === "coach" || d.repair || !d.date || !d.start || !d.court) return;
  return JSON.stringify([role, d.date, d.start, d.court, d.coach, d.coachId, d.customer, d.move?.id, d.move?.version]);
}

export function readDraftPrice(value: unknown, role: Actor, draft: Draft): DraftPrice | undefined {
  if (!value || typeof value !== "object") return;
  const { run, choice, court, total } = value as Partial<DraftPrice>;
  if (typeof run !== "string" || !/^[a-f\d]{8}-(?:[a-f\d]{4}-){3}[a-f\d]{12}$/i.test(run) ||
      typeof choice !== "string" || choice !== choiceKey(role, draft) ||
      typeof court !== "number" || !Number.isSafeInteger(court) || court < 1 || court > 100_000_000 ||
      typeof total !== "number" || !Number.isSafeInteger(total) || total < court || total - court > 100_000_000 ||
      (!draft.coach && court !== total)) return;
  return { run, choice, court, total };
}

export function draftPrice(role: Actor, draft: Draft, run?: string, slot?: Slot) {
  if (!slot || slot.elapsed || !slot.available || slot.date !== draft.date ||
      slot.start !== draft.start || slot.court !== draft.court) return;
  return readDraftPrice({
    run, choice: choiceKey(role, draft), court: slot.price, total: draft.coach ? slot.coachedPrice : slot.price,
  }, role, draft);
}

// A live update compares the two visible editions. Reload and unchanged reads
// keep the last comparison, including the first choice if no update was shown.
export function comparisonPrice(role: Actor, draft: Draft, run?: string, slot?: Slot, previous?: Slot) {
  const current = draftPrice(role, draft, run, slot);
  if (!current) return;
  const old = draftPrice(role, draft, run, previous);
  if (old && (old.court !== current.court || old.total !== current.total)) return old;
  const saved = readDraftPrice(draft.priceAtChoice, role, draft);
  return saved?.run === run ? saved : undefined;
}
