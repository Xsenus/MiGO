import type { Command, Pending } from "./contract";

type Store = Pick<Storage, "getItem" | "setItem" | "removeItem">;
export type StorageProblem = "damaged" | "unavailable" | "changed";
const guid = (v: unknown) => typeof v === "string" && /^[a-f\d]{8}-(?:[a-f\d]{4}-){3}[a-f\d]{12}$/.test(v) &&
  v !== "00000000-0000-0000-0000-000000000000";
const time = ["date", "start", "court"];
const quote = [...time, "price", "coach", "coachId", "expectedCourtPrice"];
const row = new Set(["id", "version"]);
const adminFields = {
  book: new Set([...quote, "customer"]), move: new Set([...quote, ...row]),
  repair: new Set(time), cancel: row, attend: row,
};
const clientFields = {
  book: new Set(quote), move: new Set([...quote, ...row]), cancel: row, pay: new Set([...row, "provider"]),
};
const positive = (v: unknown) => typeof v === "number" && Number.isSafeInteger(v) && v > 0;

function validCommand(cmd: Command, client: boolean) {
  const action = cmd.action;
  const fields: Partial<Record<Command["action"], Set<string>>> = client ? clientFields : adminFields;
  if (!guid(cmd.key) || typeof action !== "string" || !Object.hasOwn(fields, action)) return false;
  const allowed = fields[action];
  if (!allowed || Object.keys(cmd).some(k => k !== "action" && k !== "key" && !allowed.has(k))) return false;
  if (action !== "book" && action !== "repair" && (!guid(cmd.id) || !positive(cmd.version))) return false;
  if (action === "pay") return cmd.provider === "local" || cmd.provider === "tbank" || cmd.provider === "yookassa";
  if (action === "attend" || action === "cancel") return true;
  if (typeof cmd.date !== "string" || !/^\d{4}-\d\d-\d\d$/.test(cmd.date) ||
      typeof cmd.start !== "string" || !/^\d\d:\d\d$/.test(cmd.start) || !positive(cmd.court)) return false;
  if (action === "repair") return true;
  if (!client && action === "book" && cmd.customer !== "player" && cmd.customer !== "guest") return false;
  return typeof cmd.coach === "boolean" && typeof cmd.price === "number" && Number.isSafeInteger(cmd.price) && cmd.price >= 0 &&
    (cmd.coachId === undefined || cmd.coach && positive(cmd.coachId)) &&
    (cmd.expectedCourtPrice === undefined || cmd.coach && positive(cmd.expectedCourtPrice));
}

// Validate the stored format only. Time, price, permission and the receipt are verified by the API.
function decode(raw: string, client: boolean): Pending | undefined {
  if (!raw || raw.length > 2048) return;
  try {
    const value = JSON.parse(raw);
    if (!guid(value.run) || Object.keys(value).length !== 2 || !validCommand(value.command, client) ||
        JSON.stringify(value) !== raw) return;
    return value;
  } catch {
    return;
  }
}

// Only the pending command follows an employee to a replacement D2 session in this tab.
// Drafts and older commands stay private to the view that originally created them.
export function adminPending(partition: string | undefined, view: string, storage: () => Store = () => sessionStorage) {
  const valid = guid(partition) && /^[a-f\d]{32}$/.test(view);
  const slot = "migo.local-club.v2." + partition + ".admin.pending";
  const legacy = "migo.local-club.v1." + view + "admin.pending";
  return pendingStore(storage, valid, slot, legacy);
}

// Signed profiles never import or replace a request from the public role picker.
export function clientPending(partition: string, actor: "player" | "guest", storage: () => Store = () => sessionStorage) {
  const valid = guid(partition) && (actor === "player" || actor === "guest");
  return pendingStore(storage, valid, "migo.local-club.v2." + partition + "." + actor + ".pending");
}

function pendingStore(storage: () => Store, valid: boolean, slot: string, legacy?: string) {
  const client = legacy === undefined;

  function inspect(tab: Store) {
    const current = tab.getItem(slot);
    const previous = legacy ? tab.getItem(legacy) : null;
    if (current !== null && previous !== null) return "damaged";
    const raw = current ?? previous;
    if (raw === null) return;
    const pending = decode(raw, client);
    if (!pending) return "damaged";
    return { pending, raw, key: current !== null || !legacy ? slot : legacy };
  }

  function load(): Pending | StorageProblem | undefined {
    if (!valid) return "unavailable";
    try {
      const item = inspect(storage());
      return item === "damaged" ? item : item?.pending;
    } catch { return "unavailable"; }
  }

  // A retry can only reuse the exact operation after a lookup. It never writes over a saved request.
  function stage(attempt: Pending, retry: boolean): StorageProblem | undefined {
    if (!valid) return "unavailable";
    try {
      const raw = JSON.stringify(attempt);
      if (!decode(raw, client)) return "damaged";
      const tab = storage();
      const item = inspect(tab);
      if (item === "damaged") return item;
      if (retry) return item?.raw === raw ? undefined : "changed";
      if (item) return "changed";
      tab.setItem(slot, raw);
      if (tab.getItem(slot) !== raw) return "unavailable";
    } catch { return "unavailable"; }
  }

  function verify(attempt: Pending, clear: boolean): StorageProblem | undefined {
    if (!valid) return "unavailable";
    try {
      const tab = storage();
      const item = inspect(tab);
      if (item === "damaged") return item;
      if (!item || item.raw !== JSON.stringify(attempt)) return "changed";
      if (clear) {
        tab.removeItem(item.key);
        if (tab.getItem(item.key) !== null) return "unavailable";
      }
    } catch { return "unavailable"; }
  }

  return { load, stage, verify };
}
