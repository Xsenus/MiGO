import type { ReportData, Role } from "./contract";

type Usage = Extract<ReportData, {actor: "owner"}>;
type Finance = Extract<ReportData, {actor: "finance"}>;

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

function financeLines({ rows, total }: Finance, dates: string[]) {
  requireComplete(rows.length <= 500);
  const sum = { collected:0, refunded:0, review:0, requested:0, net:0, discrepancies:0 };
  const seen = new Set<string>();
  const lines = [financeHeader];
  for (const row of rows) {
    requireComplete(row && typeof row.seat === "boolean" && typeof row.matched === "boolean");
    const { number, date, start, price, seat, status, payment, matched, provider } = row;
    const reference = seat ? /^OP-\d{4,}-[1-9]\d*$/ : /^MG-\d{4,}$/;
    requireComplete(typeof number === "string" && reference.test(number) && !seen.has(number) &&
      dates.includes(date) && typeof start === "string" && /^(09|1\d|20):00$/.test(start) && count(price) &&
      typeof status === "string" && Object.hasOwn(states, status) && !(seat && status === "attended") &&
      typeof payment === "string" && Object.hasOwn(payments, payment) &&
      (provider === null || (typeof provider === "string" && Object.hasOwn(providers, provider))));
    seen.add(number);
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

// Validate once at the fetch boundary. Use the original server file only when
// all fields match the display data, never silently generate a replacement.
export function checkedReport(report: ReportData, actor: Role, date: string | null): ReportData {
  requireComplete(report && report.actor === actor && report.date === date &&
    Array.isArray(report.rows) && report.total && Array.isArray(report.days) && report.days.length === 7);
  const { days, csv } = report;
  let previous: number | undefined;
  for (const day of days) {
    requireComplete(typeof day === "string" && /^\d{4}-\d\d-\d\d$/.test(day));
    const time = Date.parse(day);
    requireComplete(Number.isFinite(time) && new Date(time).toISOString().slice(0,10) === day &&
      (previous === undefined || time - previous === 86400000));
    previous = time;
  }
  requireComplete(date === null || days.includes(date));
  const dates = date === null ? days : [date];
  const lines = report.actor === "owner" ? usageLines(report, dates) : financeLines(report, dates);
  return csv === lines.join("\r\n") + "\r\n" ? report : { ...report, csv: null };
}
