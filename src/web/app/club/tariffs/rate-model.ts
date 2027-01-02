export type Actor = "owner" | "admin";
export type Band = {
  from: string; through: string; days: number[]; start: number; end: number;
  court: number; price: number; coach: number;
};
export type Policy = { adminEdit: boolean; sameDay: boolean };
export type ScheduledStop = {id:string; original:Band; stopFrom:string};
export type Write = { action: "add"; band: Band } | { action: "add"; bands: Band[] }
  | { action: "reprice"; band: Band; id: string; original?:Band }
  | { action: "stop"; id: string } | ({action:"stop"} & ScheduledStop) | { action: "policy"; policy: Policy };
export type Plan = {
  tariffPartition?: string | null;
  run: string; actor: Actor; revision: number; canEdit: boolean; today: string; last: string;
  policy: Policy; defaults: { day: number; evening: number; coach: number };
  rules: { id: string; band: Band }[];
  history: (Policy & { added?: { id: string; band: Band }[] | null; retainedThrough?: string | null;
    author: string; revision: number; actor: Actor; action: Write["action"]; at: string; band: Band | null; previous: Band | null; id: string | null })[];
};

export const weekdays = ["Пн","Вт","Ср","Чт","Пт","Сб","Вс"];
const shortDate = new Intl.DateTimeFormat("ru-RU", { day: "numeric", month: "short", year: "numeric", timeZone: "UTC" });
export const when = (date: string) => shortDate.format(new Date(date));
export const hour = (value: number) => String(value).padStart(2,"0") + ":00";
export const courtName = (court: number) => court ? "Корт " + court : "Все корты";

export const historyPageSize = 12;
export type HistoryRequest = {
  action:"history"; actor:Actor; run:string; revision:number; historyThrough:number;
};
export type HistoryPage = { rows:Plan["history"]; loading?:boolean; retry?:number };

function historyBand(b: Band | null) {
  return !!b && [b.price,b.coach,b.court,b.start,b.end].every(Number.isInteger) &&
    [b.from,b.through].every(d=>typeof d==="string" && Number.isFinite(Date.parse(d))) &&
    Array.isArray(b.days) && b.days.length>0 && b.days.every(d=>Number.isInteger(d) && d>=1 && d<=7);
}

function historyEntry(item: Plan["history"][number]) {
  if (typeof item.author!=="string" || !["owner","admin"].includes(item.actor) ||
      typeof item.at!=="string" || !Number.isFinite(Date.parse(item.at)) ||
      !Number.isFinite(Date.parse(item.at.slice(0,10)))) return false;
  if (item.added!=null && (item.action!=="add" || !Array.isArray(item.added) || item.added.length<2 ||
      !item.added.every(rule=>typeof rule?.id==="string" && historyBand(rule.band)))) return false;
  if (item.previous!=null && item.action!=="reprice") return false;
  if (item.retainedThrough!=null && (item.action!=="stop" || !item.band ||
      !/^\d{4}-\d{2}-\d{2}$/.test(item.retainedThrough) || !Number.isFinite(Date.parse(item.retainedThrough)) ||
      item.retainedThrough<item.band.from || item.retainedThrough>=item.band.through)) return false;
  switch (item.action) {
    case "policy": return !item.band && typeof item.adminEdit==="boolean" && typeof item.sameDay==="boolean";
    case "reprice": return historyBand(item.band) && historyBand(item.previous);
    case "add":
    case "stop": return historyBand(item.band);
    default: return false;
  }
}

// Only replace the visible page when the server returned the exact requested range.
export function historyRows(request: HistoryRequest, response: Pick<Plan,"run"|"actor"|"revision"|"history">
  & { historyThrough:number }) {
  const end = request.historyThrough;
  const rows = response.history;
  if (response.actor!==request.actor || response.run!==request.run || response.revision!==request.revision ||
      response.historyThrough!==end || !Array.isArray(rows) || rows.length!==Math.min(historyPageSize,end-1) ||
      rows.some((item,i)=>item?.revision!==end-i || !historyEntry(item)))
    throw new Error("invalid history");
  return rows;
}

export type PreviewRequest = { action:"preview"; actor:Actor; run:string; revision:number; compare:true }
  & ({ band:Band } | { bands:Band[] });
type HourPrice = { court:number; coach:number; total:number };
export type HourComparison = { row:number; start:number; end:number; current:HourPrice; proposed:HourPrice };
export type Replacement = { id:string; original:Band; band:Band };
export type ReplaceRequest = (Replacement|ScheduledStop) & { action:"preview"; actor:Actor; run:string; revision:number };
export type StopReview = { effective:string; retained:Band|null; prices:HourComparison[] };
export type PreviewResult = { prices:HourComparison[] } | { retained:Band|null } | StopReview | "stale" | { row?:number; text:string };
type Conflict = { row:number; date:string; court:number; start:number; end:number; ruleStart:number; ruleEnd:number };

function validAmounts(court:number, coach:number) {
  return Number.isSafeInteger(court) && court>0 && court<=100_000_000 &&
    Number.isSafeInteger(coach) && coach>=0 && coach<=100_000_000;
}

function validPrice(value: HourPrice | undefined) {
  return value && validAmounts(value.court,value.coach) && value.total===value.court+value.coach;
}

// Each quoted hour must be present once and match the exact proposed amounts.
function checkedPrices(bands: Band[], prices?: HourComparison[], baseline?:Plan["defaults"]) {
  if (!Array.isArray(prices) || !prices.length || prices.length>12) throw new Error("invalid prices");
  let index=0;
  for (const [i,band] of bands.entries()) {
    let start=band.start;
    while (start<band.end) {
      const part=prices[index++];
      if (part?.row!==i+1 || part.start!==start || !Number.isInteger(part.end) || part.end<=start ||
          part.end>band.end || !validPrice(part.current) || !validPrice(part.proposed))
        throw new Error("inconsistent comparison");
      const special=baseline ? part.current : part.proposed;
      if (special.court!==band.price || special.coach!==band.coach) throw new Error("wrong tariff");
      if (baseline) {
        for (let h=start;h<part.end;h++)
          if (part.proposed.court!==(h<17 ? baseline.day : baseline.evening) || part.proposed.coach!==baseline.coach)
            throw new Error("wrong base rate");
      }
      start=part.end;
    }
  }
  if (index!==prices.length) throw new Error("unexpected prices");
  return prices;
}

export function previewResult(bands: Band[], conflict: Conflict | null, prices?: HourComparison[]): PreviewResult {
  if (conflict===null) return {prices:checkedPrices(bands,prices)};
  if (prices!==undefined) throw new Error("conflicting prices");
  const {row,date,court,start,end,ruleStart,ruleEnd}=conflict;
  const band=bands[row-1];
  if (!band || ![row,court,start,end,ruleStart,ruleEnd].every(Number.isInteger) ||
      typeof date!=="string" || !/^\d{4}-\d{2}-\d{2}$/.test(date) || date<band.from || date>band.through ||
      !Number.isFinite(Date.parse(date)) || new Date(date).toISOString().slice(0,10)!==date ||
      !band.days.includes(new Date(date).getUTCDay() || 7) ||
      court<0 || court>3 || (band.court && court && court!==band.court) || ruleStart<9 || ruleEnd>21 ||
      start!==Math.max(band.start,ruleStart) || end!==Math.min(band.end,ruleEnd) || start>=end)
    throw new Error("invalid preview");
  return {row:row-1,text:"Интервал "+row+" · пересечение "+hour(start)+"–"+hour(end)+
    ". "+when(date)+" уже действует тариф «"+courtName(court)+"» с "+hour(ruleStart)+" до "+hour(ruleEnd)+
    ". Измените время. Ничего не сохранено."};
}

export function sameSchedule(a: Band, b: Band) {
  return a.court===b.court && a.through===b.through && a.start===b.start && a.end===b.end &&
    a.days.length===b.days.length && a.days.every((day,i)=>day===b.days[i]);
}

export function sameBand(a: Band, b: Band) {
  return sameSchedule(a,b) && a.from===b.from && a.price===b.price && a.coach===b.coach;
}

function firstDay(band:Band, start:string) {
  const date=new Date(start>band.from ? start : band.from);
  const days=new Set(band.days);
  for (let i=0;i<7 && date.toISOString().slice(0,10)<=band.through;i++) {
    if (days.has(date.getUTCDay() || 7)) return date.toISOString().slice(0,10);
    date.setUTCDate(date.getUTCDate()+1);
  }
}

// Only non-expired days before the cutover can survive as a separate rule.
function prefix(old:Band, today:string, from:string) {
  const first=firstDay(old,today);
  if (!first || first>=from) return null;
  const last=new Date(from);
  last.setUTCDate(last.getUTCDate()-1);
  return {...old,through:last.toISOString().slice(0,10)};
}

export type PriceDraft = {
  id:string; initial:Band; since:string;
  copied:{revision:number; trigger:string; price:number; coach:number};
};

// A split gives the retained prefix a new ID. Never match it by court or hours.
export function historicalPrices(plan:Plan, item:Plan["history"][number], index=0):PriceDraft|undefined {
  if (!plan.canEdit || !Number.isInteger(item.revision) || item.revision<2 || item.revision>plan.revision) return;
  const group=item.action==="add" ? item.added : null;
  const id=group ? group[index]?.id : item.id;
  const source=item.action==="reprice" ? item.previous :
    item.action==="add" ? (group ? group[index]?.band : item.band) : null;
  if (!id || !source || !validAmounts(source.price,source.coach) ||
      group && group.filter(r=>r.id===id).length!==1) return;
  const targets=plan.rules.filter(rule=>rule.id===id);
  if (targets.length!==1) return;
  const initial=targets[0].band;
  if (initial.price===source.price && initial.coach===source.coach) return;
  const since=firstDay(initial,earliest(plan));
  if (!since) return;
  return {id,initial,since,copied:{revision:item.revision,trigger:"prices-"+item.revision+"-"+index,
    price:source.price,coach:source.coach}};
}

export function replacementResult(request:Replacement,
  reply:Replacement & {today:string;retained:Band|null;conflict:Conflict|null}): PreviewResult {
  const expected=prefix(request.original,reply.today,request.band.from);
  if (reply.id!==request.id || !historyBand(reply.original) || !sameBand(request.original,reply.original) ||
      !historyBand(reply.band) || !sameBand(request.band,reply.band) || "prices" in reply ||
      (expected ? !reply.retained || !historyBand(reply.retained) || !sameBand(expected,reply.retained) : reply.retained!==null))
    throw new Error("invalid replacement");
  return reply.conflict===null ? {retained:expected} : previewResult([request.band],reply.conflict);
}

export function stopResult(request:ScheduledStop,plan:Plan,
  reply:ScheduledStop & StopReview):StopReview {
  const {id,original,stopFrom}=request;
  const effective=firstDay(original,stopFrom);
  const retained=prefix(original,plan.today,stopFrom);
  if (!effective || stopFrom<earliest(plan) || stopFrom<original.from || reply.id!==id ||
      reply.stopFrom!==stopFrom || reply.effective!==effective || !historyBand(reply.original) ||
      !sameBand(original,reply.original) || "band" in reply || "conflict" in reply ||
      (retained ? !historyBand(reply.retained) || !sameBand(retained,reply.retained!) : reply.retained!==null))
    throw new Error("invalid stop preview");
  return {effective,retained,prices:checkedPrices([original],reply.prices,plan.defaults)};
}

export function earliest(plan: Plan) {
  const d = new Date(plan.today);
  if (!plan.policy.sameDay) d.setUTCDate(d.getUTCDate() + 1);
  return d.toISOString().slice(0,10);
}

export function amount(values: FormData, name: string, index=0) {
  return Math.round(Number(String(values.getAll(name)[index]).replace(",", ".")) * 100);
}
