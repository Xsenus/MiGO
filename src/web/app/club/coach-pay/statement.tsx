import { useLayoutEffect, useRef, useState } from "react";
import { price } from "../club-schedule";
import { downloadCsv } from "../reports/contract";
import { amountLabel, Denial, plus, reasons, when, type Snapshot, type Trainer } from "./contract";
import { readStatement, type Period, type Statement } from "./statement-data";
import c from "../club.module.css";
import r from "../reports/report.module.css";
import s from "./pay.module.css";

type Props = {
  view:string; snapshot:Snapshot; trainers:Trainer[]; name:(id:number|null)=>string;
  back:()=>void; denied:()=>void;
};
type Issue = {text:string; field?:"from"|"through"; retry?:boolean; limit?:boolean};

export function CoachStatement({view,snapshot,trainers,name,back,denied}:Props) {
  const [period,setPeriod]=useState<Period>({from:snapshot.day,through:snapshot.day,coachId:null});
  const [report,setReport]=useState<Statement>();
  const [issue,warn]=useState<Issue>();
  const [busy,setBusy]=useState(false);
  const title=useRef<HTMLHeadingElement>(null);
  const result=useRef<HTMLHeadingElement>(null);
  const error=useRef<HTMLDivElement>(null);
  const start=useRef<HTMLInputElement>(null);
  const end=useRef<HTMLInputElement>(null);
  const pending=useRef(false);
  const {from,through,coachId}=period;
  const min=plus(snapshot.today,-365),max=plus(snapshot.today,365);

  useLayoutEffect(()=>{
    title.current?.focus();
    return ()=>{pending.current=false;};
  },[]);
  useLayoutEffect(()=>{
    if (busy) return;
    if (issue) (issue.field==="from" ? start : issue.field==="through" ? end : error).current?.focus();
    else if (report) result.current?.focus();
  },[issue,busy,report]);

  function select(change:Partial<Period>) {
    setPeriod({...period,...change});
    setReport(undefined);
    warn(undefined);
  }
  async function load(next:Period,download=false) {
    if (pending.current) return;
    const {from,through,coachId}=next;
    if (!from || from<min || from>max) return warn({field:"from",text:"Укажите начало периода в пределах года от сегодняшнего дня."});
    if (!through || through<min || through>max) return warn({field:"through",text:"Укажите конец периода в пределах года от сегодняшнего дня."});
    if (through<from || through>plus(from,30))
      return warn({field:"through",text:"Выберите от 1 до 31 дня. Конец периода должен быть не раньше начала."});
    pending.current=true;
    warn(undefined);
    setBusy(true);
    setPeriod(next);
    if (!download) setReport(undefined);
    try {
      const current=await readStatement(view,snapshot.run,next);
      if (!pending.current) return;
      setReport(current);
      if (download) {
        // Refresh permissions and prevent a changed report from being exported without review.
        if (current.csv!==report?.csv) {
          warn({text:"Ведомость изменилась. Проверьте новые данные перед скачиванием."});
          return;
        }
        try {
          downloadCsv(current.csv,["MiGO","coach",coachId ?? "all",from,through].join("-")+".csv");
        } catch { warn({text:"Не удалось сохранить файл. Повторите скачивание."}); }
      }
    } catch (e) {
      if (!pending.current) return;
      setReport(undefined);
      const code=e instanceof Denial ? e.message : "";
      if (code==="denied") return denied();
      if (code==="limit") warn({text:from===through ? "За день больше 500 занятий. Ведомость недоступна." :
        "За период больше 500 занятий по клубу. Сократите период или откройте первый день.",limit:from!==through});
      else if (code==="inconsistent") warn({text:"Данные не сходятся. Проверьте первичные записи о брони и оплате."});
      else if (code==="invalid") warn({text:"Проверьте даты и выбранного тренера."});
      else if (code==="reset") warn({text:"Клуб перезапущен. Вернитесь к начислениям за день и откройте ведомость заново."});
      else warn({text:"Не удалось загрузить ведомость. Проверьте соединение и повторите запрос.",retry:true});
    } finally {
      pending.current=false;
      setBusy(false);
    }
  }

  return <>
    <div className={s.title}>
      <div><h1 ref={title} tabIndex={-1}>Ведомость тренеров</h1>
        <p className={s.note}>По дате занятия в Новосибирске · до 31 дня. Тестовые суммы без выплат.</p></div>
      <button onClick={back} disabled={busy}>К начислениям за день</button>
    </div>
    <form className={s.period} noValidate onSubmit={event=>{event.preventDefault();void load(period);}}>
      <label>Начало периода
        <input ref={start} type="date" min={min} max={max} required value={from} disabled={busy}
          aria-invalid={issue?.field==="from"} aria-describedby={issue?.field==="from" ? "period-error" : undefined}
          onChange={event=>select({from:event.target.value})}/>
      </label>
      <label>Конец периода
        <input ref={end} type="date" min={min} max={max} required value={through} disabled={busy}
          aria-invalid={issue?.field==="through"} aria-describedby={issue?.field==="through" ? "period-error" : undefined}
          onChange={event=>select({through:event.target.value})}/>
      </label>
      <label>Выбрать тренера
        <select value={coachId ?? ""} disabled={busy} onChange={event=>select({coachId:Number(event.target.value)||null})}>
          <option value="">Все тренеры</option>
          {trainers.map(t=><option value={t.person} key={t.person}>№ {t.person} · {t.name}{!t.enabled && " · доступ приостановлен"}</option>)}
        </select>
      </label>
      <button className={c.primary} disabled={busy}>Сформировать</button>
      {coachId && !report && <p className={s.selection+" "+s.note}>{name(coachId)} · № {coachId}</p>}
    </form>
    {busy && <p role="status" className={c.progress}>Сверяем начисления…</p>}
    {issue && <div role="alert" ref={error} className={c.warning} tabIndex={-1}>
      <p id="period-error">{issue.text}</p>
      {issue.limit && <button onClick={()=>void load({...period,through:from})}>Только первый день</button>}
      {issue.retry && <button onClick={()=>void load(period)}>Повторить запрос</button>}
    </div>}
    {report && <div className={s.statement} aria-busy={busy}>
      <div className={s.line}>
        <h2 tabIndex={-1} ref={result}>{name(report.coachId)}
          <span>{when(report.from)}{report.through!==report.from && " – "+when(report.through)}</span></h2>
        {report.rows.length>0 && <button disabled={busy} onClick={()=>void load(period,true)}>Скачать CSV</button>}
      </div>
      <Result data={report} name={name}/>
    </div>}
  </>;
}

function Result({data,name}:{data:Statement; name:Props["name"]}) {
  const {total,rows}=data;
  if (!rows.length) return <p className={r.empty}>Нет занятий за этот период. Измените даты или выберите другого тренера.</p>;
  return <>
    <dl className={r.summary+" "+r.money}>
      <div><dt>Итого</dt><dd>{price(total.recorded)}</dd></div>
      <div><dt>Начислено</dt><dd>{price(total.original)}</dd></div>
      <div><dt>Изменения</dt><dd>{price(total.delta)}</dd></div>
      <div><dt>С записью</dt><dd>{total.posted}</dd></div>
      <div><dt>Без записи</dt><dd>{total.unposted}</dd></div>
    </dl>
    <p className={s.note}>Занятий за период — {rows.length}. Аннулировано — {total.voided}.
      Прочерк означает, что в журнале нет записи. В CSV суммы указаны в копейках.</p>
    <table className={r.table} aria-label="Занятия и начисления">
      <thead><tr><th scope="col">Бронь</th><th scope="col">Занятие</th><th scope="col">Тренер</th>
        <th scope="col">Запись</th><th scope="col" className={r.num}>Начислено</th>
        <th scope="col" className={r.num}>Изменение</th><th scope="col" className={r.num}>Итого</th></tr></thead>
      <tbody>{rows.map(row=><tr key={row.number}>
        <th scope="row" translate="no">{row.number}</th>
        <td><time dateTime={row.date+"T"+row.start}>{when(row.date)}<br/>{row.start}</time> · Корт {row.court}</td>
        <td><span className={r.label} aria-hidden="true">Тренер</span>
          <span>{name(row.coachId)}<br/><small>№ {row.coachId} · Работа {price(row.fee)}</small></span></td>
        <td><span className={r.label} aria-hidden="true">Запись</span>
          <span>{row.reason ? reasons[row.reason] : "Без записи"}
            {row.sequence && <><br/><small>{row.outcome && row.outcome!==row.reason && reasons[row.outcome]+" · "}
              Правило № {row.ruleRevision} · Версия {row.sequence}</small></>}</span></td>
        <td className={r.num}><span className={r.label} aria-hidden="true">Начислено</span>{amountLabel(row.original)}</td>
        <td className={r.num}><span className={r.label} aria-hidden="true">Изменение</span>{amountLabel(row.delta)}</td>
        <td className={r.num}><span className={r.label} aria-hidden="true">Итого</span><strong>{amountLabel(row.recorded)}</strong></td>
      </tr>)}</tbody>
    </table>
  </>;
}
