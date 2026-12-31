import { useRef } from "react";
import { price } from "../club-schedule";
import { RateSummary } from "./rate-fields";
import { when, type Actor, type Plan } from "./rate-model";
import s from "./tariffs.module.css";

const size = 12;
export type HistoryRequest = {
  action:"history"; actor:Actor; run:string; revision:number; historyThrough:number;
};
export type HistoryPage = { rows:Plan["history"]; loading?:boolean; retry?:number };

// Only replace the visible page when the server returned the exact requested range.
export function historyRows(request: HistoryRequest, response: Pick<Plan,"run"|"actor"|"revision"|"history">
  & { historyThrough:number }) {
  const end = request.historyThrough;
  const rows = response.history;
  if (response.actor!==request.actor || response.run!==request.run || response.revision!==request.revision ||
      response.historyThrough!==end || !Array.isArray(rows) || rows.length!==Math.min(size,end-1) ||
      rows.some((item,i)=>item?.revision!==end-i || !["owner","admin"].includes(item.actor) ||
        !["policy","reprice","add","stop"].includes(item.action) ||
        typeof item.at!=="string" || !Number.isFinite(Date.parse(item.at))))
    throw new Error("invalid history");
  return rows;
}

export function RateHistory({ plan, page, blocked, load }: {
  plan:Plan; page?:HistoryPage; blocked:boolean; load:(through:number)=>void;
}) {
  const status = useRef<HTMLParagraphElement>(null);
  const rows = page?.rows ?? plan.history;
  const total = plan.revision-1;
  const top = rows[0]?.revision ?? 1;
  const bottom = rows.at(-1)?.revision ?? 1;
  const start = plan.revision-top+1;
  const paged = total>size && rows.length>0;
  const range = rows.length===1 ? "Запись "+start : "Записи "+start+"–"+(start+rows.length-1);
  function open(through:number) {
    if (blocked) return;
    status.current?.focus();
    load(through);
  }
  const controls = <div className={s.historyActions}>
    <button type="button" disabled={blocked || top===plan.revision}
      onClick={()=>open(Math.min(plan.revision,top+size))}>Новее</button>
    <button type="button" disabled={blocked || bottom<=2}
      onClick={()=>open(bottom-1)}>Ранее</button>
  </div>;
  return <details className={s.history}>
    <summary>История изменений</summary>
    {paged && <div className={s.pages}>
      <p ref={status} role="status" tabIndex={-1} aria-atomic="true">
        {page?.loading ? "Загружаем историю…" : page?.retry ? "Не удалось загрузить историю. Попробуйте ещё раз." :
          range+" из "+total}
      </p>
      {page?.retry ? <button type="button" disabled={blocked} onClick={()=>open(page.retry!)}>
        Повторить загрузку
      </button> : controls}
    </div>}
    {rows.length ? <ol aria-busy={!!page?.loading}>{rows.map(item=><li key={item.revision}>
      <b>№ {item.revision} · {item.author && item.author+" · "}{item.actor==="owner" ? "Владелец" : "Администратор"}</b>
      <time dateTime={item.at}>{when(item.at.slice(0,10))} · {item.at.slice(11,16)}</time>
      {item.added ? <details className={s.snapshot}>
        <summary>Версия {item.revision} · {item.added.length} {item.added.length<=4 ? "интервала" : "интервалов"}</summary>
        <strong>Условия на момент сохранения</strong>
        {item.added.map(r=><RateSummary key={r.id} band={r.band}/>)}
      </details> : <>
        <p>{item.action==="add" ? "Добавлен тариф" : item.action==="reprice" ? "Цена изменена" : item.action==="stop" ? "Завершён тариф" :
          (item.adminEdit ? "Владелец и администратор" : "Только владелец") +
          (item.sameDay ? " · с сегодняшнего дня" : " · со следующего дня")}</p>
        {item.previous && <p>Было {price(item.previous.price)}/ч · тренер +{price(item.previous.coach)}</p>}
        {item.band && <RateSummary band={item.band}/>}
      </>}
    </li>)}</ol> : <p>Изменений пока нет.</p>}
    {paged && !page?.retry && rows.length>3 && <div className={s.pages}>
      <span>{range} из {total}</span>
      {controls}
    </div>}
  </details>;
}
