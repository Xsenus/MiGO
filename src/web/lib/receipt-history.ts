// Zones supported by this synthetic stand. Never infer the venue from the device clock.
export const offsets = {
  "Europe/Berlin": ["+01:00", "+02:00"],
  "Asia/Novosibirsk": ["+07:00"],
  UTC: ["+00:00"],
} as const;
export type Site = { key: string; name: string; zone: keyof typeof offsets; courts: number };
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
    if (!site || Object.keys(site).length !== 4 || !validId(site.key) || keys.has(site.key) ||
        typeof site.name !== "string" || !site.name.trim() || site.name.length > 80 || names.has(site.name.trim().toLowerCase()) ||
        !court(site.courts, 64) || typeof site.zone !== "string" || !Object.hasOwn(offsets, site.zone))
      throw new Error("Invalid site");
    keys.add(site.key);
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
  return receipt ? { state: "found", receipt } as const : { state: "missing" } as const;
}
