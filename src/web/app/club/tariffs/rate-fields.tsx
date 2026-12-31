import { price } from "../club-schedule";

export type Actor = "owner" | "admin";
export type Band = {
  from: string; through: string; days: number[]; start: number; end: number;
  court: number; price: number; coach: number;
};
export type Policy = { adminEdit: boolean; sameDay: boolean };
export type Write = { action: "add"; band: Band } | { action: "add"; bands: Band[] }
  | { action: "reprice"; band: Band; id: string }
  | { action: "stop"; id: string } | { action: "policy"; policy: Policy };
export type Plan = {
  run: string; actor: Actor; revision: number; canEdit: boolean; today: string; last: string;
  policy: Policy; defaults: { day: number; evening: number; coach: number };
  rules: { id: string; band: Band }[];
  history: (Policy & { added?: { id: string; band: Band }[] | null;
    author: string; revision: number; actor: Actor; action: Write["action"]; at: string; band: Band | null; previous: Band | null; id: string | null })[];
};

export const weekdays = ["Пн","Вт","Ср","Чт","Пт","Сб","Вс"];
const shortDate = new Intl.DateTimeFormat("ru-RU", { day: "numeric", month: "short", year: "numeric", timeZone: "UTC" });
export const when = (date: string) => shortDate.format(new Date(date));
export const hour = (value: number) => String(value).padStart(2,"0") + ":00";
export const courtName = (court: number) => court ? "Корт " + court : "Все корты";
export function earliest(plan: Plan) {
  const d = new Date(plan.today);
  if (!plan.policy.sameDay) d.setUTCDate(d.getUTCDate() + 1);
  return d.toISOString().slice(0,10);
}

export function amount(values: FormData, name: string, index=0) {
  return Math.round(Number(String(values.getAll(name)[index]).replace(",", ".")) * 100);
}

export function Amounts({ court, coach }: { court: number; coach: number }) {
  return <>
    <label>Корт, ₽/час<input name="amount" inputMode="decimal" autoComplete="off" required
      pattern="[0-9]{1,7}([.,][0-9]{1,2})?" title="Рубли и до двух знаков копеек" defaultValue={court/100}/></label>
    <label>Доплата за тренера, ₽<input name="coach" inputMode="decimal" autoComplete="off" required
      pattern="[0-9]{1,7}([.,][0-9]{1,2})?" title="Рубли и до двух знаков копеек" defaultValue={coach/100}/></label>
  </>;
}

export function RateSummary({ band: b }: { band: Band }) {
  return <p>{courtName(b.court)} · {hour(b.start)}–{hour(b.end)} · <span>{price(b.price)}/ч</span> · тренер <span>+{price(b.coach)}</span>
    <br/>{when(b.from)}{b.from!==b.through && " — "+when(b.through)} · {" "}
    {b.days.length===7 ? "Каждый день" : b.days.map(n=>weekdays[n-1]).join(", ")}</p>;
}
