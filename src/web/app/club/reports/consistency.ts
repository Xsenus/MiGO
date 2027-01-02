import type { ReportData, Role } from "./contract";

type Usage = Extract<ReportData, {actor: "owner"}>;
type Finance = Extract<ReportData, {actor: "finance"}>;

const emptyCash = { sale:0, refunds:0, verifiedSale:0, verifiedRefunds:0,
  confirmed:0, pending:0, unknown:0, declined:0, flagged:0 };
const cashFields = Object.keys(emptyCash) as (keyof typeof emptyCash)[];
export type CashTotals = typeof emptyCash;
export type CashRow = Finance["rows"][number] & { cash?: CashTotals };
export type CashFilter = "issues" | "pending" | "complete";

export function matchesCash(cash: CashTotals, filter: CashFilter) {
  switch (filter) {
    case "issues": return cashProblems(cash) > 0;
    case "pending": return cash.pending > 0;
    case "complete": return cash.confirmed > 0 && cashProblems(cash) + cash.pending === 0;
  }
}

export type CashReview = Pick<Finance, "actor" | "days" | "date" | "start" | "page"> & {
  cashFilter?: CashFilter;
  total: CashTotals;
  rows: (CashRow & { cash: CashTotals })[];
};

type ReceiptCounts = Pick<CashTotals, "confirmed" | "pending" | "unknown" | "declined" | "flagged">;
export function cashProblems(cash: ReceiptCounts) {
  return cash.unknown + cash.declined + cash.flagged;
}

export const cashStates = {
  pending: "Ожидает подтверждения",
  unknown: "Результат неизвестен",
  confirmed: "Подтверждён",
  declined: "Отклонён",
};

export const cashReasons = {
  evidence: "Нет подтверждения операции.",
  mismatch: "Сумма или валюта не совпадает.",
  reused: "Получены разные данные с одним номером события.",
  conflict: "Получены разные итоговые статусы.",
};

export type RefundSummary = {
  status: "verified";
  reserved: number; returned: number; remainder: number;
  pending: number; unknown: number; confirmed: number; declined: number;
} | { status: "none" | "unsupported" | "balance" | "events" | "payment" };

type CashReport = Pick<CashRow, "number" | "date" | "start" | "price" | "payment" | "matched"> & {
  actor: "finance";
  refund?: RefundSummary;
  documents: { kind: "sale" | "refund"; amount: number; status: keyof typeof cashStates;
    reason: keyof typeof cashReasons | null }[];
  total: { sale: number; refunds: number; verifiedSale: number; verifiedRefunds: number };
};

function consistentRefund(item: RefundSummary | undefined, data: CashReport) {
  if (!item || typeof item.status !== "string") return false;
  if (item.status !== "verified") return Object.keys(item).length === 1 &&
    (item.status === "none" ? !data.documents.length : ["unsupported", "balance", "events", "payment"].includes(item.status));
  const { reserved, returned, remainder, confirmed, pending, unknown, declined } = item;
  return Object.keys(item).length === 8 &&
    [reserved, returned, remainder, confirmed, pending, unknown, declined].every(count) &&
    data.price > 0 && data.total.sale === data.price && returned === data.total.refunds &&
    confirmed === data.documents.length - 1 && (returned === 0) === (confirmed === 0) &&
    (reserved === 0) === (pending + unknown === 0) && pending + unknown <= reserved &&
    reserved <= data.price && returned <= data.price - reserved && remainder === data.price - reserved - returned;
}

export function checkedCash(data: CashReport, row: CashRow) {
  requireComplete(data && Object.keys(data).length === (Object.hasOwn(data, "refund") ? 10 : 9) && data.actor === "finance" &&
    data.date === row.date && data.start === row.start && data.number === row.number &&
    data.total && Object.keys(data.total).length === 4 &&
    Array.isArray(data.documents) && data.documents.length <= 500);
  if (data.price !== row.price || data.payment !== row.payment || data.matched !== row.matched)
    throw new Error("changed");
  let sale = 0, refunds = 0, verifiedSale = 0, verifiedRefunds = 0;
  const tally = { ...emptyCash };
  for (const [i, item] of data.documents.entries()) {
    requireComplete(item && Object.keys(item).length === 4 && item.kind === (i === 0 ? "sale" : "refund")
      && Number.isSafeInteger(item.amount) && item.amount > 0
      && typeof item.status === "string" && Object.hasOwn(cashStates, item.status)
      && (item.reason === null || (typeof item.reason === "string" && Object.hasOwn(cashReasons, item.reason))));
    tally[item.reason ? "flagged" : item.status]++;
    const verified = item.status === "confirmed" && !item.reason;
    if (i === 0) {
      sale = item.amount;
      if (verified) verifiedSale = sale;
    } else {
      requireComplete(item.amount <= sale - refunds);
      refunds += item.amount;
      if (verified) verifiedRefunds += item.amount;
    }
  }
  requireComplete(data.total.sale === sale && data.total.refunds === refunds &&
    data.total.verifiedSale === verifiedSale && data.total.verifiedRefunds === verifiedRefunds);
  checkExpected(row, sale, refunds);
  if (Object.hasOwn(data, "refund") && !consistentRefund(data.refund, data)) throw new Error("refund");
  if (row.cash) {
    const current = { ...tally, ...data.total };
    if (cashFields.some(key => row.cash?.[key] !== current[key])) throw new Error("changed");
  }
  return data;
}

function checkExpected(row: CashRow, sale: number, refunds: number) {
  if (row.matched) requireComplete(row.payment === "unpaid" ? !sale :
    sale === row.price && (row.payment !== "refunded" || refunds === sale));
}

function checkCashTotals(c: CashTotals) {
  requireComplete(c && Object.keys(c).length === cashFields.length && cashFields.every(key => count(c[key])));
  const documents = c.confirmed + c.pending + cashProblems(c);
  const verifiedParts = c.confirmed - Number(c.verifiedSale > 0);
  const parts = documents - Number(c.sale > 0);
  requireComplete(Number.isSafeInteger(documents) && (documents === 0) === (c.sale === 0) &&
    c.refunds <= c.sale && (c.verifiedSale === 0 || c.verifiedSale === c.sale) &&
    parts <= c.refunds && (parts === 0) === (c.refunds === 0) &&
    verifiedParts >= 0 && verifiedParts <= parts && verifiedParts <= c.verifiedRefunds &&
    (verifiedParts === 0) === (c.verifiedRefunds === 0) &&
    c.refunds - c.verifiedRefunds >= parts - verifiedParts &&
    (parts === verifiedParts) === (c.refunds === c.verifiedRefunds));
}

export function checkedCashReview(report: CashReview, date: string | null, start?: string, after?: string, filter?: CashFilter) {
  const dates = reportDates(report, "finance", date, start);
  const limit = filter ? 50 : 500;
  requireComplete(filter ? after !== undefined && report.cashFilter === filter : !Object.hasOwn(report, "cashFilter"));
  requireComplete(Object.keys(report).length === 5 + Number(start !== undefined) + Number(after !== undefined) + Number(!!filter)
    && report.rows.length <= limit && Object.keys(report.total).length === cashFields.length);
  const sum = { ...emptyCash };
  const seen = new Set<string>();
  let previous = "";
  for (const row of report.rows) {
    checkReference(row, dates, seen, start);
    const key = position(row.date + "T" + row.start + "/" + row.number, dates, start);
    requireComplete(key > previous && Object.keys(row).length === 10 && count(row.price) &&
      typeof row.matched === "boolean" && (row.provider === null ||
        (typeof row.provider === "string" && Object.hasOwn(providers, row.provider))));
    previous = key;
    checkCashTotals(row.cash);
    if (filter) requireComplete(matchesCash(row.cash, filter));
    checkExpected(row, row.cash.sale, row.cash.refunds);
    for (const field of cashFields) sum[field] += row.cash[field];
  }
  checkPage(report.page, after, dates, start, report.rows, report.rows.length, limit);
  if (report.page) requireComplete(Object.keys(report.page).length === 3);
  totals(report.total, sum);
  return report;
}

export const issueReasons = {
  mismatch: "Реквизиты, сумма или валюта платежа расходятся с заказом.",
  conflict: "Для одного платежа получены разные итоговые статусы.",
  reused: "Повторное сообщение об оплате содержит другие данные.",
  late: "Оплата подтверждена по отменённой записи.",
  refund_conflict: "Подтверждения возврата противоречат друг другу.",
};

export type IssueLog = {
  entries: { recorded: string; reason: keyof typeof issueReasons }[];
  hasEarlier: boolean;
};

function checkIssues(log: IssueLog) {
  requireComplete(log && Object.keys(log).length === 2 && Array.isArray(log.entries) &&
    log.entries.length > 0 && log.entries.length <= 10 && typeof log.hasEarlier === "boolean" &&
    (!log.hasEarlier || log.entries.length === 10));
  checkEntries(log.entries);
}

function checkEntries(entries: IssueLog["entries"]) {
  let last = Infinity;
  for (const item of entries) {
    requireComplete(item && Object.keys(item).length === 2 && typeof item.reason === "string" &&
      Object.hasOwn(issueReasons, item.reason) && typeof item.recorded === "string" &&
      /^\d{4}-\d\d-\d\dT(?:[01]\d|2[0-3]):[0-5]\d:[0-5]\d[+]07:00$/.test(item.recorded));
    const date = item.recorded.slice(0,10);
    const instant = Date.parse(item.recorded);
    requireComplete(Number.isFinite(instant) && instant <= last &&
      new Date(date).toISOString().slice(0,10) === date);
    last = instant;
  }
}

export const reportStarts = Array.from({ length: 12 }, (_, i) => String(i + 9).padStart(2, "0") + ":00");

export type PageInfo = { after: string; last: string | null; more: boolean };

type PageRow = { date: string; start: string; number: string };

export type JournalRow = Pick<PageRow, "number" | "date" | "start"> & { issues: IssueLog };
type HistoryReply = PageRow & { actor: "finance"; before: string | null; next: string | null; entries: IssueLog["entries"] };

export function checkedIssuePage(data: HistoryReply, row: JournalRow, before: string | null) {
  requireComplete(data && Object.keys(data).length === 7 && data.actor === "finance" &&
    data.date === row.date && data.start === row.start && data.number === row.number && data.before === before);
  const limit = before === null ? 20 : 10;
  requireComplete(Array.isArray(data.entries) && data.entries.length > 0 && data.entries.length <= limit);
  const more = data.next !== null;
  if (more) {
    requireComplete(data.entries.length === limit && typeof data.next === "string" && data.next.length === 84 &&
      /^\d{20}[0-9a-f]{64}$/.test(data.next) && data.next !== before);
  }
  checkEntries(data.entries);
  // Logged times are local to the second. The boundary retains microseconds
  // in UTC to distinguish events that share the same displayed second.
  const second = (item: IssueLog["entries"][number]) =>
    new Date(item.recorded).toISOString().slice(0, 19).replace(/[-T:]/g, "");
  if (before !== null) requireComplete(second(data.entries[0]) <= before.slice(0, 14));
  if (data.next !== null) {
    requireComplete(second(data.entries[limit - 1]) === data.next.slice(0, 14) &&
      (before === null || data.next.slice(0, 20) <= before.slice(0, 20)));
  }
  if (before === null) {
    // Re-read the visible preview with the first continuation in a single
    // snapshot. An intervening event must not push an item across our cut.
    if (data.entries.length <= 10 || row.issues.entries.length !== 10 ||
      row.issues.entries.some((item, i) => item.reason !== data.entries[i].reason ||
        item.recorded !== data.entries[i].recorded)) throw new Error("changed");
  }
  return { entries: data.entries, next: data.next };
}

// Compare bigint references as decimal strings, including seats 9 → 10.
// Never round an identifier to a JavaScript number.
function position(value: string, dates: string[], start?: string) {
  requireComplete(typeof value === "string" && value.length <= 59);
  const match = /^(\d{4}-\d\d-\d\d)T(\d\d:\d\d)\/(MG|OP)-(\d{4}|[1-9]\d{4,18})(?:-([1-9]\d{0,18}))?$/.exec(value);
  requireComplete(match && match[0] === value && dates.includes(match[1]) && reportStarts.includes(match[2]) &&
    (!start || match[2] === start) && (match[3] === "OP") === !!match[5] && match[4] !== "0000");
  const ref = match[4].padStart(19, "0");
  const seat = (match[5] ?? "0").padStart(19, "0");
  requireComplete(ref <= "9223372036854775807" && seat <= "9223372036854775807");
  return match[1] + match[2] + ref + seat;
}

function checkPage(page: PageInfo | undefined, after: string | undefined, dates: string[], start: string | undefined,
  rows: PageRow[], checked: number, limit = 500) {
  if (after === undefined) {
    requireComplete(page === undefined);
    return;
  }
  requireComplete(page && page.after === after && typeof page.more === "boolean" &&
    (!page.more || checked === limit) && (page.last === null) === (checked === 0));
  let previous = after === "" ? "" : position(after, dates, start);
  const last = page.last === null ? "" : position(page.last, dates, start);
  requireComplete(!checked || last > previous);
  for (const row of rows) {
    const current = position(row.date + "T" + row.start + "/" + row.number, dates, start);
    requireComplete(current > previous && current <= last);
    previous = current;
  }
  if (checked && rows.length === checked) requireComplete(previous === last);
}

export type ReasonFilter = "all" | keyof typeof reasons;

export type ReasonReport = {
  reasonFilter?: ReasonFilter;
  page?: PageInfo;
  actor: "finance";
  start?: string;
  days: string[];
  date: string | null;
  total: { checkedRows: number; discrepancies: number; byReason: Record<string, number> };
  rows: (Pick<Extract<ReportData, {actor: "finance"}>["rows"][number],
    "number" | "date" | "start" | "seat" | "status" | "payment"> & { reason: keyof typeof reasons; issues?: IssueLog })[];
};

export type OwnerSummary = {
  actor: "owner";
  cash?: ReceiptCounts & { documents: number };
  decisions?: { records: number; unreviewed: number; reopened: number; closed: number };
  complete?: true;
  days: string[];
  date: string | null;
  total: { checkedBookings: number; checkedSeats: number; bookingDiscrepancies: number; seatDiscrepancies: number };
  rows: { reason: keyof typeof reasons; bookings: number; seats: number }[];
};

export const reasons = {
  receipt_history: "Нарушена последовательность квитанций по брони.",
  latest_receipt: "Последняя квитанция расходится с данными брони.",
  transition: "Статус брони или оплаты не соответствует последнему действию.",
  refund_ack: "Подтверждение возврата расходится с отменённой бронью.",
  unexpected_charge: "У неоплаченной брони есть сведения о платеже. Проверьте списание.",
  payment_receipt: "Проверьте квитанцию оплаты и стоимость услуги до платежа.",
  missing_order: "Для платежа не найден заказ.",
  order_details: "Данные заказа расходятся с записью об оплате.",
  payment_evidence: "Проверьте подтверждение платежа, спор и возврат по заказу.",
  refund_balance: "Сумма возврата расходится с подтверждением клуба.",
  seat_roster: "Место отсутствует в составе игры.",
  seat_log: "В журнале нет записи о вступлении в игру.",
  seat_details: "Проверьте участника и размер взноса за место.",
  game_phase: "Статус игры расходится со статусом брони корта.",
  seat_release: "Проверьте статус места, основание выхода и заявку на возврат.",
  unclassified: "Причина не определена. Сверьте запись с журналом вручную.",
};

const usageHeader = "Дата игры;Корт;Часы брони;Посещения;Часы ремонта;Отмены;Часы без ремонта";
const financeHeader = "Номер;Дата игры;Время;Стоимость (коп.);Бронь;Оплата;Сверка;Чек;Тестовый провайдер";
const states = { confirmed: "Подтверждена", attended: "Посещение", cancelled: "Отменена" };
const payments = { paid: "Оплачено", unpaid: "Без оплаты", refunded: "Возвращено",
  review: "Возврат на проверке", requested: "Запрошен возврат" };
const providers = { local: "Симулятор клуба", yookassa: "ЮKassa", tbank: "Т-Банк" };

function requireComplete(ok: unknown): asserts ok {
  if (!ok) throw new Error("inconsistent");
}

function count(n: unknown) {
  return typeof n === "number" && Number.isSafeInteger(n) && n >= 0;
}

function totals<T extends object>(actual: T, expected: T) {
  for (const key of Object.keys(expected) as (keyof T)[]) {
    requireComplete(count(expected[key]) && actual[key] === expected[key]);
  }
}

// The calendar is independent of the court rows. Never carry the rejected
// totals, export or any other response fields to the day picker.
export class IncompleteUsageWeek extends Error {
  readonly days: string[];
  constructor(days: string[]) {
    super("inconsistent");
    this.days = days.slice();
  }
}

// LocalClub returns all three courts for every day, including unused courts.
// A missing row is not a free court. Maintenance reduces the twelve available hours.
function usageLines({ rows, total }: Usage, dates: string[]) {
  requireComplete(rows.length === dates.length * 3);
  const sum = { booked:0, attended:0, maintenance:0, cancelled:0, capacity:0 };
  const lines = [usageHeader];
  for (const [i, row] of rows.entries()) {
    requireComplete(row && row.date === dates[Math.floor(i/3)] && row.court === i%3+1);
    const { date, court, booked, attended, maintenance, cancelled, capacity } = row;
    requireComplete([booked, attended, maintenance, cancelled, capacity].every(count) &&
      attended <= booked && booked <= capacity && capacity + maintenance === 12);
    sum.booked += booked;
    sum.attended += attended;
    sum.maintenance += maintenance;
    sum.cancelled += cancelled;
    sum.capacity += capacity;
    lines.push([date, court, booked, attended, maintenance, cancelled, capacity].join(";"));
  }
  totals(total, sum);
  return lines;
}

function checkReference(row: Omit<ReasonReport["rows"][number], "reason">,
  dates: string[], seen: Set<string>, requestedStart?: string) {
  requireComplete(row && typeof row.seat === "boolean");
  const {number, date, start, seat, status, payment} = row;
  const reference = seat ? /^OP-\d{4,}-[1-9]\d*$/ : /^MG-\d{4,}$/;
  requireComplete(typeof number === "string" && reference.test(number) && !seen.has(number) &&
    dates.includes(date) && typeof start === "string" && reportStarts.includes(start) &&
    (requestedStart === undefined || start === requestedStart) &&
    typeof status === "string" && Object.hasOwn(states, status) && !(seat && status === "attended") &&
    typeof payment === "string" && Object.hasOwn(payments, payment));
  seen.add(number);
}

function financeLines({ rows, total, start: requestedStart }: Finance, dates: string[]) {
  requireComplete(rows.length <= 500);
  const sum = { collected:0, refunded:0, review:0, requested:0, net:0, discrepancies:0 };
  const seen = new Set<string>();
  const lines = [financeHeader];
  for (const row of rows) {
    checkReference(row, dates, seen, requestedStart);
    const { number, date, start, price, seat, status, payment, matched, provider } = row;
    requireComplete(typeof matched === "boolean" && count(price) &&
      (provider === null || (typeof provider === "string" && Object.hasOwn(providers, provider))));
    // Keep discrepancies visible. This mirrors ClubReports.Finance, including
    // pending refunds in the balance until their confirmation arrives.
    if (payment !== "unpaid") sum.collected += price;
    if (payment === "refunded" || payment === "review" || payment === "requested") sum[payment] += price;
    if (!matched) sum.discrepancies++;
    const state = seat ? (status === "confirmed" ? "Место подтверждено" : "Место отменено") : states[status];
    const pay = seat && !price && matched && payment === "unpaid" ? "Бесплатно" : payments[payment];
    lines.push([number, date, start, price, state, pay, matched ? "Совпадает" : "Расхождение",
      "Не выпускался", provider === null ? "" : providers[provider]].join(";"));
  }
  sum.net = sum.collected - sum.refunded;
  totals(total, sum);
  return lines;
}

function reportDates(report: ReportData | ReasonReport | OwnerSummary | CashReview, actor: Role, date: string | null, start?: string) {
  requireComplete(report && report.actor === actor && report.date === date &&
    Array.isArray(report.rows) && report.total && Array.isArray(report.days) && report.days.length === 7);
  // Check the requested scope even for empty results and before accepting CSV.
  requireComplete(start === undefined
    ? !Object.hasOwn(report, "start")
    : actor === "finance" && report.actor === "finance" && date !== null &&
      reportStarts.includes(start) && report.start === start);
  const { days } = report;
  let previous: number | undefined;
  for (const day of days) {
    requireComplete(typeof day === "string" && /^\d{4}-\d\d-\d\d$/.test(day));
    const time = Date.parse(day);
    requireComplete(Number.isFinite(time) && new Date(time).toISOString().slice(0,10) === day &&
      (previous === undefined || time - previous === 86400000));
    previous = time;
  }
  requireComplete(date === null || days.includes(date));
  return date === null ? days : [date];
}

// Only grouped counts belong here. A full finance response must never be treated as an owner summary.
export function checkedSummary(report: OwnerSummary, date: string | null): OwnerSummary {
  reportDates(report, "owner", date);
  const { checkedBookings, checkedSeats, bookingDiscrepancies, seatDiscrepancies } = report.total;
  // A legacy query can stop at 501. Only a confirmed whole-period result
  // may exceed the old limit. Each counter comes from a PostgreSQL integer.
  requireComplete(count(checkedBookings) && checkedBookings <= 2_147_483_647 &&
    count(checkedSeats) && checkedSeats <= 2_147_483_647);
  const large = checkedBookings + checkedSeats > 500;
  const hasCash = Object.hasOwn(report, "cash");
  if (hasCash) {
    const c = report.cash;
    requireComplete(c && Object.keys(c).length === 6 && count(c.documents) && count(c.confirmed) &&
      count(c.pending) && count(c.unknown) && count(c.declined) && count(c.flagged) &&
      c.documents === c.confirmed + c.pending + cashProblems(c) &&
      (c.documents === 0 || checkedBookings + checkedSeats > 0));
  }
  const hasDecisions = Object.hasOwn(report, "decisions");
  requireComplete(Object.keys(report).length === (large ? 6 : 5) + Number(hasCash) + Number(hasDecisions) &&
    Object.keys(report.total).length === 4 &&
    (large ? report.complete === true : !Object.hasOwn(report, "complete")) &&
    count(bookingDiscrepancies) && bookingDiscrepancies <= checkedBookings &&
    count(seatDiscrepancies) && seatDiscrepancies <= checkedSeats);
  if (hasDecisions) {
    const d = report.decisions;
    const payments = bookingDiscrepancies + seatDiscrepancies;
    requireComplete(hasCash && report.cash && d && Object.keys(d).length === 4 &&
      count(d.records) && count(d.unreviewed) && count(d.reopened) && count(d.closed) &&
      d.records <= checkedBookings + checkedSeats && d.records >= payments &&
      d.records - payments <= report.cash.flagged && (report.cash.flagged === 0 || d.records > 0) &&
      d.records === d.unreviewed + d.reopened + d.closed);
  }
  let bookings = 0, seats = 0;
  const seen = new Set<string>();
  for (const row of report.rows) {
    requireComplete(row && Object.keys(row).length === 3 && typeof row.reason === "string" &&
      Object.hasOwn(reasons, row.reason) && !seen.has(row.reason) &&
      count(row.bookings) && row.bookings <= bookingDiscrepancies &&
      count(row.seats) && row.seats <= seatDiscrepancies && row.bookings + row.seats > 0);
    seen.add(row.reason);
    bookings += row.bookings;
    seats += row.seats;
  }
  requireComplete(bookings === bookingDiscrepancies && seats === seatDiscrepancies);
  return report;
}

export function checkedReasons(report: ReasonReport, date: string | null, start?: string, after?: string,
  filter?: ReasonFilter): ReasonReport {
  const dates = reportDates(report, "finance", date, start);
  const { checkedRows, discrepancies, byReason } = report.total;
  const search = filter !== undefined;
  if (search) {
    requireComplete(after !== undefined && report.reasonFilter === filter &&
      (filter === "all" || Object.hasOwn(reasons, filter)) && report.rows.length <= 50 &&
      Object.keys(report).length === 7 + Number(start !== undefined) &&
      Object.keys(report.total).length === 3 && report.page && Object.keys(report.page).length === 3);
  } else requireComplete(!Object.hasOwn(report, "reasonFilter") && checkedRows <= 500);
  requireComplete(count(checkedRows) && checkedRows >= report.rows.length &&
    discrepancies === report.rows.length && byReason && typeof byReason === "object" && !Array.isArray(byReason));
  const seen = new Set<string>();
  const counts = new Map<string, number>();
  for (const row of report.rows) {
    checkReference(row, dates, seen, start);
    requireComplete(typeof row.reason === "string" && Object.hasOwn(reasons, row.reason));
    if (search) requireComplete((filter === "all" || row.reason === filter) &&
      Object.keys(row).length === 7 + Number(row.issues !== undefined));
    if (row.issues !== undefined) checkIssues(row.issues);
    counts.set(row.reason, (counts.get(row.reason) ?? 0) + 1);
  }
  // A search resumes at the last displayed match. A regular part resumes at the last checked row.
  if (search) checkPage(report.page, after, dates, start, report.rows, report.rows.length, 50);
  else checkPage(report.page, after, dates, start, report.rows, checkedRows);
  requireComplete(Object.keys(byReason).length === counts.size);
  for (const [reason, n] of counts) requireComplete(byReason[reason] === n);
  return report;
}

// Validate once at the fetch boundary. Use the original server file only when
// all fields match the display data, never silently generate a replacement.
export function checkedReport(report: ReportData, actor: Role, date: string | null, start?: string, after?: string): ReportData {
  const dates = reportDates(report, actor, date, start);
  const { csv } = report;
  let lines: string[];
  if (report.actor === "owner") {
    requireComplete(after === undefined && !Object.hasOwn(report, "page"));
    try {
      lines = usageLines(report, dates);
    } catch (error) {
      if (date === null && error instanceof Error && error.message === "inconsistent")
        throw new IncompleteUsageWeek(dates);
      throw error;
    }
  } else {
    lines = financeLines(report, dates);
    checkPage(report.page, after, dates, start, report.rows, report.rows.length);
  }
  return csv === lines.join("\r\n") + "\r\n" ? report : { ...report, csv: null };
}

export const decisions = {
  reconciled: "Данные сверены",
  duplicate: "Дубль подтверждён",
  corrected: "Исправление проверено",
};
export const disputeReasons = { ...reasons, receipt: "Есть оспоренные чеки." };
export type Decision = keyof typeof decisions;
export type DisputeTarget = Pick<CashRow, "date" | "start" | "number">;
export type Access = { run: string; revision: number; finance: boolean; permitted: boolean };
type Version = Pick<Access, "run" | "revision">;
type Finding = { reason: keyof typeof disputeReasons; flagged: number };
export type Resolution = Finding & {
  sequence: number; slot: string; recorded: string; decision: Decision; rule: number; actor: Role; own: boolean;
};
export type Inspection = DisputeTarget & Version & Finding & {
  stamp: string; closed: boolean; resolution: Resolution | null;
};
export type LogPage = Version & { entries: Resolution[]; hasEarlier: boolean };
export const caseFilters = {
  waiting: "Ждут решения", new: "Без решения", reopened: "Повторная проверка", closed: "Закрыты",
};
export type CaseFilter = keyof typeof caseFilters;
export type DisputeCase = DisputeTarget & Pick<Finding,"reason"> & { status: Exclude<CaseFilter,"waiting"> };
export type CasePage = Version & {
  filter: CaseFilter; days: string[]; page: PageInfo; rows: DisputeCase[];
};

export function checkedCases(value: CasePage, access: Access, days: string[], filter: CaseFilter, after: string) {
  requireComplete(access.permitted && value && Object.keys(value).length === 6 && value.run === access.run &&
    value.revision === access.revision && Object.hasOwn(caseFilters,filter) && value.filter === filter &&
    Array.isArray(value.days) && [1,7].includes(days.length) && value.days.length === days.length &&
    days.every((date,i) => date === value.days[i]) && Array.isArray(value.rows) && value.rows.length <= 10 &&
    value.page && Object.keys(value.page).length === 3);
  const seen = new Set<string>();
  for (const row of value.rows) {
    requireComplete(row && Object.keys(row).length === 5 && typeof row.number === "string" && !seen.has(row.number) &&
      typeof row.reason === "string" && Object.hasOwn(disputeReasons,row.reason) &&
      typeof row.start === "string" && typeof row.date === "string" &&
      (filter === "waiting" ? row.status === "new" || row.status === "reopened" : row.status === filter));
    seen.add(row.number);
  }
  checkPage(value.page,after,days,undefined,value.rows,value.rows.length,10);
  return value;
}

export function validTarget(target: DisputeTarget, dates: string[]) {
  try {
    position(target.date + "T" + target.start + "/" + target.number, dates);
    return true;
  } catch {
    return false;
  }
}

export function checkedAccess(value: Access, actor: Role, previous?: Access) {
  requireComplete(value && Object.keys(value).length === 4 && typeof value.run === "string" &&
    /^[a-f0-9]{8}(?:-[a-f0-9]{4}){3}-[a-f0-9]{12}$/.test(value.run) && count(value.revision) &&
    typeof value.finance === "boolean" && value.permitted === (actor === "owner" || value.finance));
  if (previous) requireComplete(actor === "owner" && value.run === previous.run &&
    value.finance !== previous.finance && value.revision === previous.revision + 1);
  return value;
}

function checkFinding(item: Finding) {
  requireComplete(item && typeof item.reason === "string" && Object.hasOwn(disputeReasons, item.reason)
    && count(item.flagged) && (item.reason !== "receipt" || item.flagged > 0));
}

function checkDecision(entry: Resolution, access: Access, actor: Role) {
  checkFinding(entry);
  const time = (value: string) => typeof value === "string" &&
    /^\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d(?:\.\d+)?\+07:00$/.test(value) && Number.isFinite(Date.parse(value));
  requireComplete(Object.keys(entry).length === 9 && count(entry.sequence) && entry.sequence > 0 &&
    time(entry.recorded) && time(entry.slot) && typeof entry.decision === "string" && Object.hasOwn(decisions, entry.decision) &&
    count(entry.rule) && entry.rule <= access.revision && (entry.actor === "owner" || entry.actor === "finance") &&
    typeof entry.own === "boolean" && (!entry.own || actor === entry.actor));
}

export function checkedInspection(item: Inspection, access: Access, actor: Role, target: DisputeTarget,
  write?: { stamp: string; decision: Decision }) {
  checkFinding(item);
  requireComplete(access.permitted && Object.keys(item).length === 10 && item.run === access.run &&
    item.revision === access.revision && item.number === target.number && item.date === target.date &&
    item.start === target.start && typeof item.stamp === "string" && /^[a-f0-9]{64}$/.test(item.stamp) &&
    item.closed === (item.resolution !== null));
  if (item.resolution !== null) {
    const entry = item.resolution;
    checkDecision(entry, access, actor);
    requireComplete(entry.reason === item.reason && entry.flagged === item.flagged &&
      entry.slot.slice(0, 16) === target.date + "T" + target.start);
  }
  if (write) requireComplete(item.stamp === write.stamp && item.resolution?.own &&
    item.resolution.decision === write.decision && item.resolution.rule === access.revision);
  return item;
}

export function checkedDecisions(page: LogPage, access: Access, actor: Role, before?: number) {
  requireComplete(access.permitted && page && Object.keys(page).length === 4 &&
    page.run === access.run && page.revision === access.revision && Array.isArray(page.entries) &&
    page.entries.length <= 10 && (before === undefined || page.entries.length > 0));
  let previous = before;
  for (const entry of page.entries) {
    checkDecision(entry, access, actor);
    requireComplete(previous === undefined || previous === entry.sequence + 1);
    previous = entry.sequence;
  }
  requireComplete(page.hasEarlier === ((previous ?? 1) > 1) && (!page.hasEarlier || page.entries.length === 10));
  return page;
}
