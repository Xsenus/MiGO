import type { Command, Pending } from "./contract";

type Store = Pick<Storage, "getItem" | "setItem" | "removeItem">;
type Problem = "damaged" | "unavailable" | "changed";
const guid = (v: unknown) => typeof v === "string" && /^[a-f\d]{8}-(?:[a-f\d]{4}-){3}[a-f\d]{12}$/.test(v) &&
  v !== "00000000-0000-0000-0000-000000000000";
const fields = new Set(["action", "key", "id", "version", "date", "start", "court", "price",
  "coach", "coachId", "expectedCourtPrice", "customer"]);

// Validate the stored format only. Time, price, permission and the receipt are verified by the API.
function decode(raw: string): Pending | undefined {
  if (!raw || raw.length > 2048) return;
  try {
    const value = JSON.parse(raw);
    const cmd: Command = value.command;
    if (!guid(value.run) || Object.keys(value).length !== 2 || !guid(cmd.key) ||
        !["book", "move", "repair", "cancel", "attend"].includes(cmd.action) ||
        Object.keys(cmd).some(k => !fields.has(k)) || JSON.stringify(value) !== raw) return;
    if (cmd.action === "book" || cmd.action === "move" || cmd.action === "repair") {
      if (typeof cmd.date !== "string" || !/^\d{4}-\d\d-\d\d$/.test(cmd.date) ||
          typeof cmd.start !== "string" || !/^\d\d:\d\d$/.test(cmd.start) || !Number.isInteger(cmd.court)) return;
      if (cmd.action !== "repair" && (typeof cmd.coach !== "boolean" || !Number.isSafeInteger(cmd.price))) return;
    }
    if (cmd.action === "book" && cmd.customer !== "player" && cmd.customer !== "guest") return;
    if (cmd.action !== "book" && cmd.action !== "repair" && (!guid(cmd.id) || !Number.isInteger(cmd.version))) return;
    if (cmd.coachId !== undefined && !Number.isInteger(cmd.coachId) ||
        cmd.expectedCourtPrice !== undefined && !Number.isSafeInteger(cmd.expectedCourtPrice)) return;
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

  function inspect(tab: Store) {
    const current = tab.getItem(slot);
    const previous = tab.getItem(legacy);
    if (current !== null && previous !== null) return "damaged";
    const raw = current ?? previous;
    if (raw === null) return;
    const pending = decode(raw);
    if (!pending) return "damaged";
    return { pending, raw, key: current !== null ? slot : legacy };
  }

  function load(): Pending | Problem | undefined {
    if (!valid) return "unavailable";
    try {
      const item = inspect(storage());
      return item === "damaged" ? item : item?.pending;
    } catch { return "unavailable"; }
  }

  // A retry can only reuse the exact operation after a lookup. It never writes over a saved request.
  function stage(attempt: Pending, retry: boolean): Problem | undefined {
    if (!valid) return "unavailable";
    try {
      const raw = JSON.stringify(attempt);
      if (!decode(raw)) return "damaged";
      const tab = storage();
      const item = inspect(tab);
      if (item === "damaged") return item;
      if (retry) return item?.raw === raw ? undefined : "changed";
      if (item) return "changed";
      tab.setItem(slot, raw);
      if (tab.getItem(slot) !== raw) return "unavailable";
    } catch { return "unavailable"; }
  }

  function verify(attempt: Pending, clear: boolean): Problem | undefined {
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
