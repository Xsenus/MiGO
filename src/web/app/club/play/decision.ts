import type { Player, Policy } from "./queue";

type Slot = { date: string; start: string; court: number };
type Terms = { minimum: number; capacity: number; fee: number; cutoffMinutes: number; seats: Policy };
export type Creation = Slot & { action: "create"; key: string; coach: boolean; coachId?: number;
  terms: Terms; shortWindow: boolean };
type GameIdentity = Slot & { id: string; coach: boolean; coachId?: number | null; terms: Terms };
type LineIdentity = Slot & { coach: boolean; policy: Policy };
export type LineCreation = LineIdentity & { action: "create"; key: string };

// A replacement D2 view can recover only an unacknowledged creation or decision from the same assignment.
// The namespace is local to this tab. The API derives staff identity from the current admission.
type Queue = "court" | "seat";
export type Decision = {
  actor: "admin";
  run: string;
  command: { action: "hold" | "cancel"; key: string; id: string; revision: number } | Creation | LineCreation |
    { action: "invite"; key: string; id: string; revision: number; nominee: Player };
  queue?: Queue;
  slot?: Slot;
};
type StorageApi = Pick<Storage, "getItem" | "setItem" | "removeItem">;
export class DecisionStorageError extends Error {}

function uuid(value: unknown) {
  return typeof value === "string" && /^[a-f\d]{8}-(?:[a-f\d]{4}-){3}[a-f\d]{12}$/.test(value) &&
    value !== "00000000-0000-0000-0000-000000000000";
}

function validSlot(slot: Slot) {
  return typeof slot?.date === "string" && /^\d{4}-\d\d-\d\d$/.test(slot.date) &&
    Number.isFinite(Date.parse(slot.date)) && new Date(slot.date).toISOString().slice(0, 10) === slot.date &&
    typeof slot.start === "string" && /^(09|1\d|20):00$/.test(slot.start) && [1, 2, 3].includes(slot.court);
}

// Check the exact shape produced by the form. Eligibility and resource allocation stay on the server.
export function isCreation(value: unknown): value is Creation {
  const c = value as Creation;
  if (c?.action !== "create" || !uuid(c.key) || !validSlot(c) || typeof c.coach !== "boolean" ||
      typeof c.shortWindow !== "boolean" || Object.keys(c).length !== (Object.hasOwn(c, "coachId") ? 9 : 8) ||
      (c.coachId !== undefined && (!c.coach || !Number.isSafeInteger(c.coachId) || c.coachId <= 0))) return false;
  const t = c.terms, q = t?.seats;
  return !!t && !!q && Object.keys(t).length === 5 && Object.keys(q).length === 3 &&
    [t.minimum, t.capacity, t.fee, t.cutoffMinutes, q.minutes].every(Number.isSafeInteger) &&
    typeof q.rejoin === "boolean" && (q.order === "fifo" || q.order === "manual");
}

export function sameCreation(game: GameIdentity, cmd: Creation) {
  const a = game.terms, b = cmd.terms;
  return game.date === cmd.date && game.start === cmd.start && game.court === cmd.court &&
    game.coach === cmd.coach && (cmd.coach
      ? Number.isSafeInteger(game.coachId) && game.coachId! > 0 && (cmd.coachId == null || game.coachId === cmd.coachId)
      : game.coachId == null) &&
    a?.minimum === b.minimum && a.capacity === b.capacity && a.fee === b.fee && a.cutoffMinutes === b.cutoffMinutes &&
    a.seats?.order === b.seats.order && a.seats.minutes === b.seats.minutes && a.seats.rejoin === b.seats.rejoin;
}

export function isLineCreation(value: unknown): value is LineCreation {
  const c = value as LineCreation;
  const policy = c?.policy;
  return c?.action === "create" && uuid(c.key) && validSlot(c) && typeof c.coach === "boolean" &&
    Object.keys(c).length === 7 && !!policy && Object.keys(policy).length === 3 &&
    (policy.order === "manual" || policy.order === "fifo") && typeof policy.rejoin === "boolean" &&
    Number.isSafeInteger(policy.minutes) && policy.minutes >= 1 && policy.minutes <= 1440;
}

export function sameLine(line: LineIdentity, cmd: LineCreation) {
  return line.date === cmd.date && line.start === cmd.start && line.court === cmd.court && line.coach === cmd.coach &&
    line.policy?.order === cmd.policy.order && line.policy.minutes === cmd.policy.minutes &&
    line.policy.rejoin === cmd.policy.rejoin;
}

function decode(raw: string, queue: Queue): Decision {
  if (!raw || raw.length > 1024) throw new DecisionStorageError();
  const value = JSON.parse(raw);
  const c = value?.command, s = value?.slot;
  if (value?.actor !== "admin" || !uuid(value.run) || !uuid(c?.key) || JSON.stringify(value) !== raw)
    throw new DecisionStorageError();
  if (c.action === "create") {
    if (Object.keys(value).length !== 3 || !(queue === "court" ? isLineCreation(c) : isCreation(c)))
      throw new DecisionStorageError();
    return value;
  }
  if (!uuid(c.id) || !Number.isSafeInteger(c.revision) || c.revision <= 0 ||
      !validSlot(s) || Object.keys(s).length !== 3) throw new DecisionStorageError();
  if (c.action === "invite") {
    if (value.queue !== queue || Object.keys(value).length !== 5 || Object.keys(c).length !== 5 ||
        (c.nominee !== "guest" && c.nominee !== "player")) throw new DecisionStorageError();
  } else if (queue !== "seat" || Object.keys(value).length !== 4 || Object.keys(c).length !== 4 ||
      (c.action !== "hold" && c.action !== "cancel")) throw new DecisionStorageError();
  return value;
}

export function decisionStore(partition: string | undefined, view: string, storage: () => StorageApi = () => sessionStorage,
  queue: Queue = "seat") {
  const key = (queue === "court" ? "migo.wait.decision." : "migo.play.decision.") + partition;
  function access(mode: "load" | "add" | "remove", request?: unknown) {
    try {
      if (!uuid(partition) || !/^[a-f\d]{32}$/.test(view)) throw new DecisionStorageError();
      const tab = storage();
      const previous = tab.getItem(key);
      if (mode === "load") return previous === null ? undefined : decode(previous, queue);
      const raw = JSON.stringify(request);
      decode(raw, queue);
      if (mode === "add" && previous === null) tab.setItem(key, raw);
      else if (mode === "remove" && previous === raw) tab.removeItem(key);
      else throw new DecisionStorageError();
      if (tab.getItem(key) !== (mode === "add" ? raw : null)) throw new DecisionStorageError();
    } catch { throw new DecisionStorageError(); }
  }

  return { load: () => access("load"), add: (request: unknown) => access("add", request),
    remove: (request: unknown) => access("remove", request) };
}
