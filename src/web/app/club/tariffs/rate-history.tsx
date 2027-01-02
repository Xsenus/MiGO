import { Fragment, useRef } from "react";
import { price } from "../club-schedule";
import { RateSummary } from "./rate-fields";
import { historicalPrices, historyPageSize, sameSchedule, when, type HistoryPage, type Plan, type PriceDraft } from "./rate-model";
import s from "./tariffs.module.css";

export function RateHistory({ plan, page, blocked, load, copy }: {
  plan:Plan; page?:HistoryPage; blocked:boolean; load:(through:number)=>void;
  copy?:(draft:PriceDraft)=>void;
}) {
  const status = useRef<HTMLParagraphElement>(null);
  const rows = page?.rows ?? plan.history;
  const total = plan.revision-1;
  const top = rows[0]?.revision ?? 1;
  const bottom = rows.at(-1)?.revision ?? 1;
  const start = plan.revision-top+1;
  const paged = total>historyPageSize && rows.length>0;
  const range = rows.length===1 ? "Запись "+start : "Записи "+start+"–"+(start+rows.length-1);
  function priceButton(item:Plan["history"][number], index=0) {
    const draft=historicalPrices(plan,item,index);
    if (!draft) return null;
    const label=item.action==="reprice" ? "Взять прежние цены" : "Взять цены";
    return <button id={draft.copied.trigger} className={item.added ? s.copy : undefined} type="button" disabled={blocked || !copy}
      aria-label={label+" из записи № "+item.revision+(item.added ? ", интервал "+(index+1) : "")}
      onClick={()=>copy?.(draft)}>{label}</button>;
  }
  function open(through:number) {
    if (blocked) return;
    status.current?.focus();
    load(through);
  }
  const controls = <div className={s.historyActions}>
    <button type="button" disabled={blocked || top===plan.revision}
      onClick={()=>open(Math.min(plan.revision,top+historyPageSize))}>Новее</button>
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
        {item.added.map((r,i)=><Fragment key={r.id}>
          <RateSummary band={r.band}/>
          {priceButton(item,i)}
        </Fragment>)}
      </details> : item.previous && item.band && !sameSchedule(item.previous,item.band) ? <div className={s.snapshot}>
        <strong>Условия тарифа изменены</strong>
        <p>Было</p>
        <RateSummary band={item.previous}/>
        <p>Стало</p>
        <RateSummary band={item.band}/>
      </div> : <>
        <p>{item.action==="add" ? "Добавлен тариф" : item.action==="reprice" ? "Цена изменена" : item.action==="stop" ?
          (item.retainedThrough ? "Срок тарифа сокращён по "+when(item.retainedThrough)+" включительно" : "Завершён тариф") :
          (item.adminEdit ? "Владелец и администратор" : "Только владелец") +
          (item.sameDay ? " · с сегодняшнего дня" : " · со следующего дня")}</p>
        {item.previous && <p>Было {price(item.previous.price)}/ч · тренер +{price(item.previous.coach)}</p>}
        {item.retainedThrough && <strong>Прежние условия</strong>}
        {item.band && <RateSummary band={item.band}/>}
      </>}
      {!item.added && priceButton(item)}
    </li>)}</ol> : <p>Изменений пока нет.</p>}
    {paged && !page?.retry && rows.length>3 && <div className={s.pages+" "+s.pageEnd}>
      <span>{range} из {total}</span>
      {controls}
    </div>}
  </details>;
}
