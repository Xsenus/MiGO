// The per-page nonce is public. Only the server can pair it with the HttpOnly cookie.
export function staffView() {
  return document.querySelector<HTMLElement>("[data-staff-view]")?.dataset.staffView;
}

export function clubFetch(path: string, init: RequestInit) {
  const headers = new Headers(init.headers);
  const view = staffView();
  if (view) headers.set("X-Club-View", view);
  return fetch(path, { ...init, headers });
}

export type Actor = "player" | "guest" | "admin" | "coach";
export type Slot = {
  date: string; // YYYY-MM-DD
  start: string; // HH:mm, club time
  court: number; // 1, 2, 3
  available: boolean;
  elapsed: boolean;
  availableCoaches?: number[] | null;
  withCoach: boolean; // can book WITH the coach
  price: number; // kopecks
  coachedPrice: number;
};
export type Provider = "local" | "yookassa" | "tbank";
export type Booking = {
  provider?: Provider | null;
  game: boolean;
  repair?: boolean;
  id: string;
  number: string;
  date: string;
  start: string;
  court: number;
  coach: boolean;
  coachId?: number | null;
  player: string;
  price: number;
  version: number;
  status: "confirmed" | "cancelled" | "attended" | "maintenance";
  canChange: boolean;
  canAttend: boolean;
  payment: "unpaid" | "paid" | "requested" | "refunded" | "review";
  fullRefund: boolean;
};
export type ClubNotice = {
  deliveries?: { channel: "telegram" | "max"; outcome: "delivered" | "failed" | "unknown" }[];
  kind: "book" | "move" | "cancel" | "pay" | "seat_offer" | "court_offer" | "decision" |
    "hold" | "game_cancelled" | "refund_requested";
  date: string;
  start: string;
  court: number;
  created: string;
};
export type Trainer = { id: number; name: string; enabled: boolean; hours: number[] };
export type Calendar = {
  clientPartition?: string | null;
  coaches?: Trainer[] | null;
  players?: ("player" | "guest")[] | null;
  coachAvailable?: boolean;
  providers: Provider[];
  notices?: ClubNotice[];
  days: string[];
  slots: Slot[];
  bookings: Booking[];
  coachName: string;
  zone: string;
};
export type Command = {
  provider?: Provider;
  key: string; // crypto.randomUUID(), keep across retries
  action: "book" | "move" | "cancel" | "repair" | "attend" | "pay";
  id?: string;
  version?: number;
  date?: string;
  start?: string;
  court?: number;
  coach?: boolean;
  coachId?: number;
  price?: number;
  expectedCourtPrice?: number;
  customer?: "player" | "guest";
  invitation?: string;
};
export type Pending = { run: string; command: Command };
export type ReceiptPrice = { currency: "RUB"; court: number; coach: number | null; total: number };
type Reply = {
  receiptPrice?: ReceiptPrice;
  unresolved?: boolean;
  run?: string;
  key?: string | null;
  lookup?: boolean;
  calendar?: Calendar;
  result?: { id: string; number: string; version: number } | null;
  error?: "busy" | "stale" | "invalid" | "denied" | "reset";
};

const uuid = /^[a-f\d]{8}-(?:[a-f\d]{4}-){3}[a-f\d]{12}$/i;
const money = (value: number) => Number.isSafeInteger(value) && value >= 0;
const flags = (...values: boolean[]) => values.every(value => typeof value === "boolean");

export type ReceiptQuery = { number: string } | { date: string; start: string; court: number };
export type OriginalReceipt = {
  id: string; number: string; kind: "book" | "repair"; currentVersion: number;
  date: string; start: string; court: number; price: ReceiptPrice | null;
};

export function receiptNumber(input: string) {
  const match = input.trim().match(/^(?:№\s*)?(?:MG-)?(\d{4}|[1-9]\d{4,18})$/i);
  if (!match || match[1] === "0000" || (match[1].length === 19 && match[1] > "9223372036854775807")) return null;
  return "MG-" + match[1];
}

// Never accept a result from a different run, slot or number. Keep the original price intact.
export function checkedOriginal(reply: { run: string; receipt: OriginalReceipt | null }, run: string, query: ReceiptQuery) {
  if (reply.run !== run || !uuid.test(run) || Object.keys(reply).length !== 2) throw new Error("wrong run");
  const row = reply.receipt;
  if (row === null) return null;
  if (!row || Object.keys(row).length !== 8 || typeof row.id !== "string" || !uuid.test(row.id) ||
      row.id === "00000000-0000-0000-0000-000000000000" || typeof row.number !== "string" ||
      !row.number || receiptNumber(row.number) !== row.number || !Number.isSafeInteger(row.currentVersion) ||
      row.currentVersion < 1 || ![1, 2, 3].includes(row.court) || typeof row.date !== "string" ||
      !/^(?!0000)\d{4}-\d{2}-\d{2}$/.test(row.date) || new Date(row.date).toISOString().slice(0,10) !== row.date ||
      typeof row.start !== "string" || !/^(09|1\d|20):00$/.test(row.start) ||
      ("number" in query ? query.number !== row.number :
        row.date !== query.date || row.start !== query.start || row.court !== query.court))
    throw new Error("wrong original");
  const p = row.price;
  if (row.kind === "repair" ? p !== null :
      row.kind !== "book" || !p || Object.keys(p).length !== 4 || p.currency !== "RUB" ||
      !money(p.court) || p.court < 1 || p.court > 100_000_000 ||
      (p.coach !== null && (!money(p.coach) || p.coach > 100_000_000)) ||
      p.total !== p.court + (p.coach ?? 0)) throw new Error("wrong price");
  return row;
}

export function checkedClientOriginal(reply: { run: string; clientPartition: string; receipt: OriginalReceipt | null },
  run: string, query: ReceiptQuery, partition: string) {
  const { clientPartition, ...data } = reply;
  if (typeof partition !== "string" || clientPartition !== partition || !uuid.test(partition) ||
      partition === "00000000-0000-0000-0000-000000000000") throw new Error("wrong profile");
  const row = checkedOriginal(data, run, query);
  if (row && row.kind !== "book") throw new Error("wrong receipt kind");
  return row;
}

function matchesReceiptKind(original: OriginalReceipt, row: Booking) {
  if (original.kind === "repair")
    return row.price === 0 && !row.coach && (row.status === "maintenance" || row.version > 1 && row.status === "cancelled");
  if (row.status === "maintenance" || row.price < 1 || row.price > 200_000_000) return false;
  return row.version > 1 || (row.status === "confirmed" && original.price !== null &&
    row.price === original.price.total && row.coach === (original.price.coach !== null));
}

// A calendar read can precede the receipt lookup. Never pair a newer receipt
// with an older card or let a duplicate identity pick the first matching row.
export function receiptBooking(original: OriginalReceipt, bookings: Booking[]) {
  let match: Booking | undefined;
  for (const row of bookings) {
    if (row.id !== original.id && row.number !== original.number) continue;
    if (match || row.id !== original.id || row.number !== original.number || row.game !== false ||
        row.version < original.currentVersion)
      return undefined;
    if (!matchesReceiptKind(original, row)) return undefined;
    if (row.version === 1 && (row.date !== original.date || row.start !== original.start || row.court !== original.court))
      return undefined;
    match = row;
  }
  return match;
}

export function validClientPartition(value: unknown): value is string {
  return typeof value === "string" && uuid.test(value) && value !== "00000000-0000-0000-0000-000000000000";
}

function validCalendar(c: Calendar | undefined) {
  if (!c || !Array.isArray(c.days) || !c.days.length || !Array.isArray(c.slots) || !Array.isArray(c.bookings) ||
      typeof c.coachName !== "string" || typeof c.zone !== "string") return false;
  if (c.clientPartition != null && !validClientPartition(c.clientPartition)) return false;
  if (c.coaches != null && (!Array.isArray(c.coaches) || !c.coaches.every(t =>
    Number.isInteger(t.id) && t.id > 0 && typeof t.name === "string" && typeof t.enabled === "boolean" &&
    Array.isArray(t.hours) && t.hours.length === 14 && t.hours.every(Number.isInteger)))) return false;
  const coaches = new Set(c.coaches?.filter(t => t.enabled).map(t => t.id));
  const days = new Set(c.days);
  const slot = (s: Slot | Booking) => days.has(s.date) && /^(?:[01]\d|2[0-3]):[0-5]\d$/.test(s.start) &&
    Number.isInteger(s.court) && s.court > 0 && money(s.price);
  return c.days.every(d => typeof d === "string" && /^\d{4}-\d\d-\d\d$/.test(d) && Number.isFinite(Date.parse(d))) &&
    c.slots.every(s => slot(s) && money(s.coachedPrice) && s.coachedPrice >= s.price &&
      flags(s.available, s.elapsed, s.withCoach) &&
      (c.coaches == null || Array.isArray(s.availableCoaches) && s.availableCoaches.every((id: number) => coaches.has(id)))) &&
    c.bookings.every(b => slot(b) && uuid.test(b.id) && /^MG-\d+$/.test(b.number) &&
      Number.isSafeInteger(b.version) && b.version > 0 && typeof b.player === "string" &&
      flags(b.coach, b.canAttend, b.canChange, b.fullRefund) &&
      ["confirmed", "cancelled", "attended", "maintenance"].includes(b.status) &&
      ["unpaid", "paid", "requested", "refunded", "review"].includes(b.payment));
}

// Bind the stored amounts to this command. A later calendar may show a different price.
function validReceiptPrice(price: ReceiptPrice | undefined, cmd: Command) {
  if (price === undefined) return cmd.expectedCourtPrice === undefined; // Legacy command and receipt.
  if (!price || (cmd.action !== "book" && cmd.action !== "move") || Object.keys(price).length !== 4 ||
      price.currency !== "RUB" || !money(price.court) || price.court < 1 || price.court > 100_000_000 ||
      !money(price.total) || price.total !== cmd.price) return false;
  if (cmd.expectedCourtPrice !== undefined && price.court !== cmd.expectedCourtPrice) return false;
  if (cmd.coach === true) {
    return price.coach !== null && money(price.coach) && price.coach <= 100_000_000 &&
      price.court + price.coach === price.total;
  }
  return cmd.coach === false && price.coach === null && price.court === price.total;
}

// An ambiguous response must leave the saved request intact. A lookup never sends a write.
export function checkedReply(status: number, reply: Reply, pending?: Pending, lookup = false): Reply {
  const { calendar, result, error, key, run } = reply;
  const cmd = pending?.command;
  if (reply.receiptPrice !== undefined && (!result || status !== 200)) throw new Error("unbound price");
  if ((status === 400 && error === "invalid" || status === 403 && error === "denied") &&
      !calendar && !result) return pending ? { error, unresolved: true } : { error };
  if (!run || !uuid.test(run) || !validCalendar(calendar) || key !== (cmd?.key ?? null) ||
      reply.lookup !== lookup) throw new Error("unverified response");
  if (status === 409 && pending && !result && (run !== pending.run
    ? error === "reset" : !lookup && (error === "busy" || error === "stale"))) return reply;
  if (status !== 200 || error !== undefined || (pending && run !== pending.run)) throw new Error("unexpected status");
  if (result === null && (!cmd || lookup)) return reply;
  if (!cmd || !result || !uuid.test(result.id) || !/^MG-\d+$/.test(result.number) ||
      (cmd.id && cmd.id !== result.id) || result.version !== (cmd.version ?? 0) + 1)
    throw new Error("wrong receipt");
  if (!validReceiptPrice(reply.receiptPrice, cmd)) throw new Error("inconsistent receipt price");
  const row = calendar!.bookings.find(b => b.id === result.id);
  if (row && (row.number !== result.number || row.version < result.version)) throw new Error("stale calendar");
  if (row && row.version === result.version) {
    const differentSlot = cmd.date && (row.date !== cmd.date || row.start !== cmd.start || row.court !== cmd.court);
    const differentQuote = cmd.price != null && (row.price !== cmd.price || row.coach !== cmd.coach ||
      cmd.coachId != null && row.coachId !== cmd.coachId);
    const expected = { book: "confirmed", move: "confirmed", repair: "maintenance", cancel: "cancelled",
      attend: "attended", pay: "confirmed" }[cmd.action];
    const wrongPayment = cmd.action === "pay" &&
      (row.payment !== "paid" || cmd.provider != null && row.provider !== cmd.provider);
    if (differentSlot || differentQuote || row.status !== expected || wrongPayment)
      throw new Error("inconsistent result");
  }
  return reply;
}

export function clientMode(clientPartition?: string | null) {
  // undefined discovers the current mode, null pins an unsigned calendar operation.
  // No account or partition leaves the browser. The server checks its own admission.
  return { requireClient: clientPartition ? true : undefined, requirePublic: clientPartition === null ? true : undefined };
}

export async function requestClub(actor: Actor, pending?: Pending, lookup = false, clientPartition?: string | null): Promise<Reply> {
  const { requireClient, requirePublic } = clientMode(clientPartition);
  const response = await clubFetch("/club/gateway", {
    method: "POST",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify(pending
      ? { actor, requireClient, requirePublic, run: pending.run, [lookup ? "lookup" : "command"]: pending.command }
      : { actor, requireClient, requirePublic }),
    cache: "no-store",
    redirect: "error",
    signal: AbortSignal.timeout(10000),
  });
  if (response.status >= 500) throw new Error("unavailable");
  const reply = checkedReply(response.status, await response.json(), pending, lookup);
  if (clientPartition !== undefined && reply.calendar && (reply.calendar.clientPartition ?? null) !== clientPartition)
    return { error: "denied", unresolved: true };
  return reply;
}
