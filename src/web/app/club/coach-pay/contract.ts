import { clubFetch, staffView, type Booking } from "../contract";
import { price } from "../club-schedule";

export type Rate = {kind: "fixed" | "percent"; value: number};
export type Terms = {lesson: Rate; trigger: keyof typeof triggers; cancellation: Rate | null; noShow: Rate | null};
export type Policy = {revision: number; coachId: number | null; from: string; terms: Terms | null};
export type History = Policy & {author: string; at: string};
export type Reason = keyof typeof reasons;
export type Posted = {sequence: number; ruleRevision: number; amount: number; reason: Reason; outcome: Reason};
export type Entry = {
  id: string; number: string; coachId: number; version: number; status: string; payment: Booking["payment"]; start: string;
  court: number; quoteVersion: number; tariffRevision: number; canRecord: boolean; noShowAmount: number | null;
  estimate: {ruleRevision: number | null; fee: number; reason: Reason; amount: number | null};
  posted: Posted | null;
};
export type Log = Pick<Posted,"sequence"|"ruleRevision"|"amount"|"reason"> & {
  author: string; at: string; delta: number; terms: Terms; from: string;
  version: number; quoteVersion: number; fee: number; personalCoach: number | null;
};
export type Snapshot = {
  run: string; coachPayPartition: string; revision: number; today: string; day: string; history: History[]; effective: Policy[];
  preview: {rows: Entry[]; total: number; recorded: number};
};
export type Trainer = {person: number; name: string; enabled: boolean};
export type Write = {action: string; key: string; run: string; revision: number} & Record<string,unknown>;

export const triggers = {paid_attended:"Оплата и посещение", paid:"Только оплата", attended:"Только посещение"};
export const paymentLabels: Record<Booking["payment"],string> = {
  paid:"Оплачено", unpaid:"Без оплаты", requested:"Запрошен полный возврат",
  refunded:"Полный возврат подтверждён", review:"Возврат на проверке",
};
export const reasons = {
  awaiting_payment:"Ожидает оплаты", awaiting_attendance:"Нет отметки о посещении", lesson:"Занятие",
  cancelled:"Отмена", no_show:"Неявка", unconfigured:"Нет правила", void:"Аннулирование",
  rate_error:"Исправление суммы", attendance_error:"Исправление посещения",
};

const dates = new Intl.DateTimeFormat("ru-RU",{day:"numeric",month:"long",year:"numeric",timeZone:"UTC"});
const datesAt = new Intl.DateTimeFormat("ru-RU",{day:"numeric",month:"short",year:"numeric",hour:"2-digit",
  minute:"2-digit",timeZone:"Asia/Novosibirsk"});
const percent = new Intl.NumberFormat("ru-RU",{maximumFractionDigits:2});
export const when = (day: string) => dates.format(new Date(day));
export const stamp = (at: string) => datesAt.format(new Date(at));
export const plus = (day: string, n: number) => new Date(Date.parse(day)+n*86400000).toISOString().slice(0,10);
export const rateLabel = (rate: Rate) => rate.kind==="fixed" ? price(rate.value) : percent.format(rate.value/100)+" %";
export const amountLabel = (amount: number|null) => amount===null ? "—" : price(amount);
export function minor(input: string) {
  const match = input.trim().match(/^(\d{1,7})(?:[,.](\d{1,2}))?$/);
  return match ? Number(match[1])*100 + Number((match[2] ?? "").padEnd(2,"0")) : undefined;
}

export class Denial extends Error {}

export async function request<T>(view: string, body: object, team = false): Promise<T> {
  if (staffView() !== view) throw new Denial("denied");
  const reply = await clubFetch(team ? "/club/staff/data" : "/club/coach-pay/data",{
    method:"POST", cache:"no-store", redirect:"error", signal:AbortSignal.timeout(10000),
    headers:{"Content-Type":"application/json"},
    body:JSON.stringify(team ? body : {actor:"owner",...body}),
  });
  if (reply.status===403 || staffView() !== view) throw new Denial("denied");
  if (reply.status>=500) throw new Error();
  const data = await reply.json();
  if (!reply.ok) throw new Denial(data.error);
  return data;
}

// The journal is immutable. Check the boundary with the previous page and
// work back from the posted amount, all the way to zero before version 1.
export function checkJournal(page: Log[], posted: Posted, last?: Log) {
  const newest = last ? last.sequence-1 : posted.sequence;
  if (!Number.isSafeInteger(newest) || newest<1 || !Array.isArray(page)) throw new Error();
  // Another owner can add a correction between loading the day and opening the lesson.
  if (!last && Number.isSafeInteger(page[0]?.sequence) && page[0].sequence!==newest) throw new Denial("stale");
  if (page.length!==Math.min(newest,12)) throw new Error();
  let amount = last ? last.amount-last.delta : posted.amount;
  for (const [index,row] of page.entries()) {
    if (row?.sequence!==newest-index || row.ruleRevision!==posted.ruleRevision ||
        !Number.isSafeInteger(row.amount) || row.amount!==amount || !Number.isSafeInteger(row.delta))
      throw new Error();
    amount -= row.delta;
    if (amount<0 || !Number.isSafeInteger(amount) || (row.sequence===1 && amount!==0)) throw new Error();
  }
}

export async function readDay(view: string, day?: string, run?: string, before?: number) {
  const data = await request<Snapshot>(view,{action:"read",day,run,before});
  if (!data.run || (run && data.run!==run) || (day && day!==data.day) ||
      !Number.isSafeInteger(data.revision) || !Array.isArray(data.effective) ||
      !Array.isArray(data.history) || !Array.isArray(data.preview?.rows) ||
      !Number.isSafeInteger(data.preview.recorded) || !Number.isSafeInteger(data.preview.total))
    throw new Error();
  // Policy revisions start at 1 and are never deleted. Do not present a
  // repeated or incomplete page as the end of the owner's audit history.
  const newest = before === undefined ? data.revision : before - 1;
  if (newest < 0 || data.history.length !== Math.min(newest, 12) ||
      data.history.some((item,index) => item?.revision !== newest-index)) throw new Error();
  return data;
}
