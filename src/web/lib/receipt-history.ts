// Zones supported by this synthetic stand. Never infer the venue from the device clock.
export const offsets = {
  "Europe/Berlin": ["+01:00", "+02:00"],
  "Asia/Novosibirsk": ["+07:00"],
  UTC: ["+00:00"],
} as const;
export type Site = { key: string; context: string; name: string; zone: keyof typeof offsets; courts: number };
export type Lookup = [booking: string] | [court: number, start: string];
export type Receipt = {
  booking: string; court: number; withCoach: boolean; start: string; end: string;
  zone: Site["zone"]; currency: "XXX"; minorUnits: string;
};

export function validId(value: unknown): value is string {
  return typeof value === "string" && /^[a-f0-9]{8}(?:-[a-f0-9]{4}){3}-[a-f0-9]{12}$/.test(value) &&
    value !== "00000000-0000-0000-0000-000000000000";
}

function court(value: unknown, count: number): value is number {
  return typeof value === "number" && Number.isInteger(value) && value >= 1 && value <= count;
}

export function readSites(value: unknown): Site[] {
  if (!value || typeof value !== "object" || Object.keys(value).length !== 1 || !("sites" in value) ||
      !Array.isArray(value.sites) || value.sites.length > 32) throw new Error("Invalid directory");
  const sites: Site[] = value.sites;
  const keys = new Set<string>();
  const names = new Set<string>();
  for (const site of sites) {
    if (!site || Object.keys(site).length !== 5 || !validId(site.key) || keys.has(site.key) ||
        !validId(site.context) || keys.has(site.context) || site.context === site.key ||
        typeof site.name !== "string" || !site.name.trim() || site.name.length > 80 || names.has(site.name.trim().toLowerCase()) ||
        !court(site.courts, 64) || typeof site.zone !== "string" || !Object.hasOwn(offsets, site.zone))
      throw new Error("Invalid site");
    keys.add(site.key);
    keys.add(site.context);
    names.add(site.name.trim().toLowerCase());
  }
  return sites;
}

function instant(value: unknown, zone?: Site["zone"]): value is string {
  if (typeof value !== "string" ||
      !/^(?!0000)\d{4}-\d\d-\d\dT(?:[01]\d|2[0-3]):[0-5]\d:[0-5]\d\.\d{6}\+0[0127]:00$/.test(value)) return false;
  if (zone && !offsets[zone].some(offset => value.endsWith(offset))) return false;
  const day = value.slice(0, 10);
  return Number.isFinite(Date.parse(day)) && new Date(day).toISOString().startsWith(day + "T");
}

export type LocalStart =
  | { state: "incomplete" | "gap" | "unavailable" }
  | { state: "single"; local: string; offset: string }
  | { state: "fold"; local: string; first: string; second: string };

const formatters = new Map<Site["zone"], Intl.DateTimeFormat>();

// Compare whole local seconds in the venue's IANA zone. Preserve all six fractional
// digits separately, since a JavaScript Date would lose the final three.
function project(zone: Site["zone"], instantMs: number) {
  let formatter = formatters.get(zone);
  if (!formatter) {
    formatter = new Intl.DateTimeFormat("en-GB", {
      timeZone: zone, calendar: "iso8601", numberingSystem: "latn", hourCycle: "h23",
      year: "numeric", month: "2-digit", day: "2-digit", hour: "2-digit", minute: "2-digit", second: "2-digit",
    });
    formatters.set(zone, formatter);
  }
  const parts = Object.fromEntries(formatter.formatToParts(instantMs).map(part => [part.type, part.value]));
  return parts.year.padStart(4, "0") + "-" + parts.month + "-" + parts.day +
    "T" + parts.hour + ":" + parts.minute + ":" + parts.second;
}

export function localStart(day: string, time: string, zone: Site["zone"]): LocalStart {
  const match = /^([01]\d|2[0-3]):([0-5]\d)(?::([0-5]\d)(?:\.(\d{1,6}))?)?$/.exec(time.trim());
  if (!match) return { state: "incomplete" };
  const whole = day + "T" + match[1] + ":" + match[2] + ":" + (match[3] ?? "00");
  const local = whole + "." + (match[4] ?? "").padEnd(6, "0");
  if (!instant(local + "+00:00")) return { state: "incomplete" };

  try {
    const candidates = offsets[zone].map(offset => {
      const ms = Date.parse(whole + offset);
      return { offset, ms, projected: project(zone, ms) };
    }).sort((a, b) => a.ms - b.ms);
    const valid = candidates.filter(option => option.projected === whole);
    if (valid.length === 1) return { state: "single", local, offset: valid[0].offset };
    if (valid.length === 2) return { state: "fold", local, first: valid[0].offset, second: valid[1].offset };
    if (candidates.length === 2 && candidates[0].projected < whole && candidates[1].projected > whole)
      return { state: "gap" };
  } catch {
    // The device may lack the venue's zone data. Never fall back to its own zone.
  }
  return { state: "unavailable" };
}

export function exactStart(start: LocalStart, choice: string): string {
  if (start.state === "single") return start.local + start.offset;
  if (start.state === "fold" && (choice === start.first || choice === start.second))
    return start.local + choice;
  return "";
}

export function validLookup(value: unknown, site?: Site): value is Lookup {
  return Array.isArray(value) && (value.length === 1 ? validId(value[0]) :
    value.length === 2 && court(value[0], site?.courts ?? 64) && instant(value[1], site?.zone));
}

// A malformed reply is a transport failure, never an empty result or a partially usable receipt.
export function readReply(value: unknown, lookup: Lookup, site?: Site): Receipt | null {
  if (!value || typeof value !== "object" || Object.keys(value).length !== 1 || !("receipt" in value))
    throw new Error("Invalid reply");
  if (value.receipt === null) return null;
  const r = value.receipt as Receipt;
  if (!r || Object.keys(r).length !== 8 || !validId(r.booking) || !court(r.court, site?.courts ?? 64) ||
      typeof r.withCoach !== "boolean" || typeof r.zone !== "string" || !Object.hasOwn(offsets, r.zone) ||
      (site && site.zone !== r.zone) || r.currency !== "XXX" ||
      typeof r.minorUnits !== "string" || !/^(?:0|[1-9]\d{0,18})$/.test(r.minorUnits) ||
      (r.minorUnits.length === 19 && r.minorUnits > "9223372036854775807") ||
      !instant(r.start, r.zone) || !instant(r.end, r.zone) || Date.parse(r.start) >= Date.parse(r.end) ||
      (lookup.length === 1 ? r.booking !== lookup[0] : r.court !== lookup[0] || r.start !== lookup[1]))
    throw new Error("Invalid receipt");
  return r;
}

// The private D5 lesson reader shares the directory's local time and money formats.
export type LessonOption = { quote: string; start: string; end: string; minutes: number; minorUnits: string };
export type LessonCalculation = {
  basePrice: string; discount: string; parts: { durationTicks: string; hourlyRate: string }[];
};
export type LessonPage = {
  venue: string; zone: Site["zone"]; court: number; withCoach: boolean; currency: "XXX"; options: LessonOption[];
  calculation?: LessonCalculation;
};
export type LessonClaim = [string, string, string, number, string];

export function lessonClaim(option: LessonOption): LessonClaim {
  return [option.quote, option.start, option.end, option.minutes, option.minorUnits];
}

function unsignedAmount(value: unknown): value is string {
  return typeof value === "string" && /^(?:0|[1-9]\d{0,18})$/.test(value) &&
    (value.length < 19 || value <= "9223372036854775807");
}

export function validLessonClaim(value: unknown): value is LessonClaim {
  if (!Array.isArray(value) || value.length !== 5) return false;
  const [id, start, end, minutes, cost] = value;
  return validId(id) && instant(start) && instant(end) && Number.isInteger(minutes) && minutes > 0 &&
    minutes <= 2147483647 && start.slice(20, 26) === end.slice(20, 26) &&
    Date.parse(end) - Date.parse(start) === minutes * 60000 && unsignedAmount(cost);
}

export type LessonPlace = Pick<LessonPage, "venue" | "zone" | "court" | "withCoach">;

export function readLessonReceipt(value: unknown, claim: LessonClaim, previous?: LessonPage) {
  const receipt = value as LessonPlace & { booking: string; choice: LessonOption; calculation: LessonCalculation };
  if (!receipt || Object.keys(receipt).length !== 7 || !validId(receipt.booking)) throw new Error("Missing receipt");
  const { venue, zone, court, withCoach, choice, calculation } = receipt;
  readLessons({ venue, zone, court, withCoach, currency: "XXX", options: [choice], calculation }, claim, previous);
  const expected = previous?.calculation;
  if (expected && (expected.basePrice !== calculation.basePrice || expected.discount !== calculation.discount ||
      expected.parts.length !== calculation.parts.length || expected.parts.some((part, i) =>
        part.hourlyRate !== calculation.parts[i].hourlyRate || part.durationTicks !== calculation.parts[i].durationTicks)))
    throw new Error("Unmatched calculation");
  return receipt;
}

export function lessonToken(value: unknown): value is string {
  return typeof value === "string" && /^[0-9a-f]{32}$/.test(value) && value !== "0".repeat(32);
}

export async function sendLesson(view: string, signal: AbortSignal, action: "confirm" | "lookup", row: LessonOption,
  previous?: LessonPage, recovery?: string) {
  if (recovery !== undefined && (action !== "lookup" || !lessonToken(recovery))) throw new Error("Invalid lookup");
  const claim = lessonClaim(row);
  const reply = await fetch("/club/staff/lessons/booking", {
    method: "POST", cache: "no-store", redirect: "error", body: JSON.stringify([action, ...claim]),
    headers: { "Content-Type": "application/json", "X-Club-View": view,
      ...(recovery ? { "X-MiGO-Recovery": recovery } : {}) },
    signal: AbortSignal.any([signal, AbortSignal.timeout(8500)]),
  });
  if (reply.status === 404) return "closed" as const;
  if (reply.status === 409 && action === "confirm") return "expired" as const;
  if (reply.status !== 200) return "unknown" as const;
  return readLessonReceipt(await reply.json(), claim, previous);
}

// Check the integrity of the returned quote. Never offer an alternative total
// or submit prices, rates or discounts inferred from this breakdown.
function matchesCalculation(value: LessonCalculation | undefined, row: LessonOption) {
  if (!value || Object.keys(value).length !== 3 || !unsignedAmount(value.basePrice) ||
      !unsignedAmount(value.discount) || !Array.isArray(value.parts) ||
      !value.parts.length || value.parts.length > 256) return false;
  let ticks = 0n;
  let weighted = 0n;
  for (const part of value.parts) {
    if (!part || Object.keys(part).length !== 2 || !unsignedAmount(part.hourlyRate) ||
        !unsignedAmount(part.durationTicks) || part.durationTicks === "0") return false;
    ticks += BigInt(part.durationTicks);
    weighted += BigInt(part.hourlyRate) * BigInt(part.durationTicks);
  }
  const hour = 36_000_000_000n;
  return ticks === BigInt(row.minutes) * (hour / 60n) &&
    (weighted + hour / 2n) / hour === BigInt(value.basePrice) &&
    BigInt(value.basePrice) - BigInt(value.discount) === BigInt(row.minorUnits);
}

function matchesZone(value: string, zone: Site["zone"]) {
  return instant(value, zone) && project(zone, Date.parse(value)) === value.slice(0, 19);
}

export function readLessons(value: unknown, claim?: LessonClaim, previous?: LessonPage): LessonPage {
  const page = value as LessonPage;
  if (!page || typeof page !== "object" || Object.keys(page).length !== (claim ? 7 : 6) ||
      typeof page.venue !== "string" || !page.venue.trim() || page.venue.length > 80 ||
      typeof page.zone !== "string" || !Object.hasOwn(offsets, page.zone) || !court(page.court, 64) ||
      typeof page.withCoach !== "boolean" || page.currency !== "XXX" ||
      !Array.isArray(page.options) || page.options.length > 96 ||
      (previous && (previous.venue !== page.venue || previous.zone !== page.zone ||
        previous.court !== page.court || previous.withCoach !== page.withCoach))) throw new Error("Invalid lesson page");
  const ids = new Set<string>();
  let last: LessonOption | undefined;
  for (const row of page.options) {
    if (!row || Object.keys(row).length !== 5 || !validLessonClaim(lessonClaim(row)) || ids.has(row.quote) ||
        !matchesZone(row.start, page.zone) || !matchesZone(row.end, page.zone)) throw new Error("Invalid lesson");
    if (last) {
      const gap = Date.parse(row.start) - Date.parse(last.start) ||
        Number(row.start.slice(23, 26)) - Number(last.start.slice(23, 26));
      if (gap < 0 || (!gap && row.minutes <= last.minutes)) throw new Error("Unexpected order");
    }
    ids.add(row.quote);
    last = row;
  }
  if (claim && (page.options.length !== 1 || lessonClaim(page.options[0]).some((v, i) => v !== claim[i]) ||
      !matchesCalculation(page.calculation, page.options[0])))
    throw new Error("Different lesson");
  return page;
}

export async function fetchLessons(view: string, signal: AbortSignal, choice?: { row: LessonOption; page: LessonPage }) {
  const claim = choice && lessonClaim(choice.row);
  const reply = await fetch("/club/staff/lessons/read", {
    method: "POST", cache: "no-store", redirect: "error", body: JSON.stringify(claim ?? []),
    headers: { "Content-Type": "application/json", "X-Club-View": view },
    signal: AbortSignal.any([signal, AbortSignal.timeout(8500)]),
  });
  if (reply.status === 404) return "closed" as const;
  if (reply.status === 409) return "expired" as const;
  if (reply.status !== 200) throw new Error("Unavailable");
  return readLessons(await reply.json(), claim, choice?.page);
}

function requestHistory(view: string, signal: AbortSignal, query?: { site: Site; lookup: Lookup }) {
  return fetch("/club/staff/receipts/read", {
    method: "POST", cache: "no-store", redirect: "error",
    signal: AbortSignal.any([signal, AbortSignal.timeout(8500)]),
    headers: { "Content-Type": "application/json", "X-Club-View": view,
      ...(query && { "X-MiGO-Site": query.site.key }) },
    body: JSON.stringify(query?.lookup ?? []),
  });
}

export async function fetchSites(view: string, signal: AbortSignal): Promise<Site[] | "closed"> {
  const response = await requestHistory(view, signal);
  if (response.status === 404) return "closed";
  if (response.status !== 200) throw new Error("Directory unavailable");
  return readSites(await response.json());
}

export async function searchReceipt(lookup: Lookup, view: string, site: Site, signal: AbortSignal) {
  const response = await requestHistory(view, signal, { site, lookup });
  if (response.status === 404) return { state: "closed" } as const;
  if (response.status !== 200) throw new Error("Read unavailable");
  const receipt = readReply(await response.json(), lookup, site);
  if (receipt) return { state: "found", receipt } as const;

  // An empty reply alone says nothing about the old court number. Only a fresh
  // directory for this device can distinguish a new mapping. Never replay a lookup.
  signal.throwIfAborted();
  const sites = await fetchSites(view, signal);
  signal.throwIfAborted();
  if (sites === "closed") return { state: "closed" } as const;
  const current = sites.find(item => item.context === site.context);
  if (!current) return { state: "removed", sites } as const;
  if (site.name !== current.name || site.zone !== current.zone ||
      (site.key === current.key && site.courts !== current.courts)) throw new Error("Inconsistent directory");
  return current.key === site.key ? { state: "missing", sites } as const : { state: "courts", sites } as const;
}
