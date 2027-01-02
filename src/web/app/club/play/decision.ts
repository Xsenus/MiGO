// A replacement D2 view can recover only an unacknowledged hold/cancel from the same assignment.
// The namespace is local to this tab. The API derives staff identity from the current admission.
export type Decision = {
  actor: "admin";
  run: string;
  command: { action: "hold" | "cancel"; key: string; id: string; revision: number };
  slot: { date: string; start: string; court: number };
};
type StorageApi = Pick<Storage, "getItem" | "setItem" | "removeItem">;
export class DecisionStorageError extends Error {}

function uuid(value: unknown) {
  return typeof value === "string" && /^[a-f\d]{8}-(?:[a-f\d]{4}-){3}[a-f\d]{12}$/.test(value) &&
    value !== "00000000-0000-0000-0000-000000000000";
}

function decode(raw: string): Decision {
  if (!raw || raw.length > 1024) throw new DecisionStorageError();
  const value = JSON.parse(raw);
  const c = value?.command, s = value?.slot;
  if (value?.actor !== "admin" || !uuid(value.run) || Object.keys(value).length !== 4 ||
      !uuid(c?.key) || !uuid(c.id) || !Number.isSafeInteger(c.revision) || c.revision <= 0 ||
      (c.action !== "hold" && c.action !== "cancel") || Object.keys(c).length !== 4 ||
      typeof s?.date !== "string" || !/^\d{4}-\d\d-\d\d$/.test(s.date) ||
      typeof s.start !== "string" || !/^(09|1\d|20):00$/.test(s.start) || ![1, 2, 3].includes(s.court) ||
      Object.keys(s).length !== 3 || JSON.stringify(value) !== raw) throw new DecisionStorageError();
  return value;
}

export function decisionStore(partition: string | undefined, view: string, storage: () => StorageApi = () => sessionStorage) {
  const key = "migo.play.decision." + partition;
  function access(mode: "load" | "add" | "remove", request?: unknown) {
    try {
      if (!uuid(partition) || !/^[a-f\d]{32}$/.test(view)) throw new DecisionStorageError();
      const tab = storage();
      const previous = tab.getItem(key);
      if (mode === "load") return previous === null ? undefined : decode(previous);
      const raw = JSON.stringify(request);
      decode(raw);
      if (mode === "add" && previous === null) tab.setItem(key, raw);
      else if (mode === "remove" && previous === raw) tab.removeItem(key);
      else throw new DecisionStorageError();
      if (tab.getItem(key) !== (mode === "add" ? raw : null)) throw new DecisionStorageError();
    } catch { throw new DecisionStorageError(); }
  }

  return { load: () => access("load"), add: (request: unknown) => access("add", request),
    remove: (request: unknown) => access("remove", request) };
}
