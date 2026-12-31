// D5 synthetic venue. The stand uses original local instants, never the device zone.
export type Lookup = [booking: string] | [court: number, start: string];
export type Receipt = {
  booking: string; court: number; withCoach: boolean; start: string; end: string;
  zone: "Europe/Berlin"; currency: "XXX"; minorUnits: string;
};

function number(value: unknown): value is string {
  return typeof value === "string" && /^[a-f0-9]{8}(?:-[a-f0-9]{4}){3}-[a-f0-9]{12}$/.test(value) &&
    value !== "00000000-0000-0000-0000-000000000000";
}

function instant(value: unknown): value is string {
  if (typeof value !== "string" ||
      !/^(?!0000)\d{4}-\d\d-\d\dT(?:[01]\d|2[0-3]):[0-5]\d:[0-5]\d\.\d{6}\+0[12]:00$/.test(value)) return false;
  const day = value.slice(0, 10);
  return Number.isFinite(Date.parse(day)) && new Date(day).toISOString().startsWith(day + "T");
}

export function validLookup(value: unknown): value is Lookup {
  return Array.isArray(value) && (value.length === 1 ? number(value[0]) :
    value.length === 2 && (value[0] === 1 || value[0] === 2) && instant(value[1]));
}

// A malformed reply is a transport failure, never an empty result or a partially usable receipt.
export function readReply(value: unknown, lookup: Lookup): Receipt | null {
  if (!value || typeof value !== "object" || Object.keys(value).length !== 1 || !("receipt" in value))
    throw new Error("Invalid reply");
  if (value.receipt === null) return null;
  const r = value.receipt as Receipt;
  if (!r || Object.keys(r).length !== 8 || !number(r.booking) || (r.court !== 1 && r.court !== 2) ||
      typeof r.withCoach !== "boolean" || r.zone !== "Europe/Berlin" || r.currency !== "XXX" ||
      typeof r.minorUnits !== "string" || !/^(?:0|[1-9]\d{0,18})$/.test(r.minorUnits) ||
      (r.minorUnits.length === 19 && r.minorUnits > "9223372036854775807") ||
      !instant(r.start) || !instant(r.end) || Date.parse(r.start) >= Date.parse(r.end) ||
      (lookup.length === 1 ? r.booking !== lookup[0] : r.court !== lookup[0] || r.start !== lookup[1]))
    throw new Error("Invalid receipt");
  return r;
}

export async function searchReceipt(lookup: Lookup, view: string, signal: AbortSignal) {
  const response = await fetch("/shell/receipt/read", {
    method: "POST", cache: "no-store", redirect: "error", signal,
    headers: { "Content-Type": "application/json", "X-MiGO-View": view },
    body: JSON.stringify(lookup),
  });
  if (response.status === 404) return { state: "closed" } as const;
  if (response.status !== 200) throw new Error("Read unavailable");
  const receipt = readReply(await response.json(), lookup);
  return receipt ? { state: "found", receipt } as const : { state: "missing" } as const;
}
