export type Visit = { number: number | string; starts: string; court: number;
  status: "confirmed" | "attended" | "cancelled"; game: boolean };
export type AccessEvent = { actor: "admin" | "owner"; reason: "request" | "inactive" | "ended" | "restore";
  revision: number; at: string };
export type Part = "events" | "visits";
export type PageRequest = { actor: "admin" | "owner"; run: string; subject: string; revision: number;
  action: Part; before: string };
export type HistoryPage = { entries: (Visit | AccessEvent)[]; earlier: string | null };

const club = new Intl.DateTimeFormat("sv-SE", { timeZone:"Asia/Novosibirsk", year:"numeric", month:"2-digit",
  day:"2-digit", hour:"2-digit", minute:"2-digit", hourCycle:"h23" });
function invalid(): never { throw new Error("invalid"); }
function exact(row: object, fields: string[]) {
  return row && Object.keys(row).length === fields.length && fields.every(key => Object.hasOwn(row,key));
}
function visitPosition(visit: Visit) {
  const { number, starts, court, status, game } = visit;
  if (!exact(visit,["number","starts","court","status","game"]) ||
      (typeof number === "number" ? !Number.isSafeInteger(number) || number < 1 :
        typeof number !== "string" || !/^[1-9]\d{0,18}$/.test(number) || BigInt(number) > 9223372036854775807n) ||
      ![1,2,3].includes(court) || !["confirmed","cancelled","attended"].includes(status) ||
      typeof game !== "boolean" || typeof starts !== "string" || !Number.isFinite(Date.parse(starts))) invalid();
  const slot = club.format(new Date(starts)).replace(" ","T");
  if (!/^\d{4}-\d{2}-\d{2}T(09|1\d|20):00$/.test(slot)) invalid();
  return { slot, number: String(number).padStart(4,"0") };
}

// The response must belong to this card and this exact step in its history.
export function checkedPage(request: PageRequest, reply: PageRequest & HistoryPage): HistoryPage {
  const { action, subject, revision, before } = request;
  const prefix = subject + "/" + revision + "/" + action + "/";
  if (!before.startsWith(prefix) || !reply || !exact(reply, [...Object.keys(request),"entries","earlier"]) ||
      !Object.entries(request).every(([key,v]) => reply[key as keyof PageRequest] === v) ||
      !Array.isArray(reply.entries)) invalid();
  const { entries, earlier } = reply;
  const size = action === "visits" ? 5 : 6;
  if (!entries.length || entries.length > size || (earlier !== null && entries.length !== size)) invalid();
  let end = before.slice(prefix.length);
  if (action === "visits") {
    const pair = /^(\d{4}-\d{2}-\d{2}T\d{2}:00)\/MG-(\d{4,19})$/.exec(end);
    if (!pair) invalid();
    let [, previous, ref] = pair;
    const seen = new Set<string>();
    for (const visit of entries as Visit[]) {
      const { slot, number } = visitPosition(visit);
      if (slot > previous || (slot === previous && BigInt(number) >= BigInt(ref)) || seen.has(number)) invalid();
      seen.add(number);
      previous = slot;
      ref = number;
      end = slot + "/MG-" + number;
    }
  } else {
    let next = Number(end);
    if (!Number.isInteger(next) || next > revision || next < 3) invalid();
    for (const event of entries as AccessEvent[]) {
      if (!exact(event,["actor","reason","revision","at"]) || event.revision !== --next || next < 2 ||
          !["admin","owner"].includes(event.actor) || !["request","inactive","restore"].includes(event.reason) ||
          typeof event.at !== "string" || !Number.isFinite(Date.parse(event.at))) invalid();
    }
    if ((next === 2) !== (earlier === null)) invalid();
    end = String(next);
  }
  if (earlier !== null && earlier !== prefix + end) invalid();
  return { entries, earlier };
}
