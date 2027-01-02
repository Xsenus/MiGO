import { price } from "../club-schedule";

import { courtName, hour, weekdays, when, type Band, type HourComparison } from "./rate-model";
import s from "./tariffs.module.css";

export function Comparison({ part, numbered=false, after="По тарифу" }: { part:HourComparison; numbered?:boolean; after?:string }) {
  const { current, proposed } = part;
  return <li>
    <strong>{numbered && part.row+". "}{hour(part.start)}–{hour(part.end)} · за час</strong>
    <dl className={s.quotes}>
      {([["court","Корт"],["coach","Тренер"],["total","Итого"]] as const).map(([field,label])=>
        <div key={field}>
          <dt>{label}</dt>
          <dd><small className={field==="court" ? undefined : s.repeatLabel}>Сейчас</small>{price(current[field])}</dd>
          <dd><small className={field==="court" ? undefined : s.repeatLabel}>{after}</small>{price(proposed[field])}</dd>
        </div>)}
    </dl>
  </li>;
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
  return <p className={s.summary}>{courtName(b.court)} · {hour(b.start)}–{hour(b.end)} · <span>{price(b.price)}/ч</span> · тренер <span>+{price(b.coach)}</span>
    <br/>{when(b.from)}{b.from!==b.through && " — "+when(b.through)} · {" "}
    {b.days.length===7 ? "Каждый день" : b.days.map(n=>weekdays[n-1]).join(", ")}</p>;
}
