import { useLayoutEffect, useRef, useState } from "react";
import { price } from "../club-schedule";
import c from "../club.module.css";
import s from "./tariffs.module.css";
import { Amounts, RateSummary } from "./rate-fields";
import { amount, courtName, earliest, hour, weekdays, when,
  type Band, type HourComparison, type Plan, type PreviewResult, type Write } from "./rate-model";

type Interval = { id: number; start: number; end: number; evening: boolean };
type Review = { revision: number; today: string; bands: Band[]; stale: boolean; prices?:HourComparison[] };

function availableInterval(rows: Interval[]) {
  // Suggest a continuous free range. Never adjust an amount the user already typed.
  const taken = (h: number) => rows.some(row=>row.start<=h && h<row.end);
  let start=rows[rows.length-1].end;
  while (start<21 && taken(start)) start++;
  if (start===21) {
    start=9;
    while (start<21 && taken(start)) start++;
  }
  if (start===21) return;
  let end=start+1;
  while (end<21 && !taken(end)) end++;
  return {start,end,evening:start>=17};
}

function firstOverlap(bands: Band[]) {
  for (const [i,row] of bands.entries()) {
    const j = bands.findIndex(other=>other.start<row.end && row.start<other.end);
    if (j<i) return {row:i,text:"Интервал "+(i+1)+" ("+hour(row.start)+"–"+hour(row.end)+
      ") пересекается с интервалом "+(j+1)+" ("+hour(bands[j].start)+"–"+hour(bands[j].end)+"). Измените время."};
  }
}

function outdated(review: Review, plan: Plan) {
  return review.revision!==plan.revision || review.today!==plan.today;
}

function Comparison({ part, numbered }: { part:HourComparison; numbered:boolean }) {
  const { current, proposed } = part;
  return <li>
    <strong>{numbered && part.row+". "}{hour(part.start)}–{hour(part.end)} · за час</strong>
    <dl className={s.quotes}>
      {([["court","Корт"],["coach","Тренер"],["total","Итого"]] as const).map(([field,label])=>
        <div key={field}>
          <dt>{label}</dt>
          <dd><small className={field==="court" ? undefined : s.repeatLabel}>Сейчас</small>{price(current[field])}</dd>
          <dd><small className={field==="court" ? undefined : s.repeatLabel}>По тарифу</small>{price(proposed[field])}</dd>
        </div>)}
    </dl>
  </li>;
}

function CurrentTerms({ review, plan }: { review: Review; plan: Plan }) {
  const b = review.bands[0];
  const current = plan.rules.filter(({band:r})=>
    (!b.court || !r.court || r.court===b.court) && r.from<=b.through && r.through>=b.from);
  return <div className={s.comparison}>
    <strong>Сейчас · версия {plan.revision}</strong>
    <p>Можно назначить тариф с {when(earliest(plan))}.</p>
    {current.length ? current.map(r=><RateSummary key={r.id} band={r.band}/>) :
      <p>Для выбранных дат и корта действуют базовые цены.</p>}
    <strong>Ваш черновик · версия {review.revision}</strong>
  </div>;
}

function DraftHours({ review, changed }: { review: Review; changed: boolean }) {
  if (!changed && review.prices)
    return review.prices.map(part=><Comparison key={part.start} part={part} numbered={review.bands.length>1}/>);
  return review.bands.map((row,i)=><li key={row.start}>
    <strong>{i+1}. {hour(row.start)}–{hour(row.end)}</strong>
    <p>Корт <span>{price(row.price)}/ч</span></p>
    <p>Тренер <span>+{price(row.coach)}</span></p>
  </li>);
}

function previewCopy(review: Review, changed: boolean) {
  if (changed) return {title:"Сравните тарифы",note:"Вернитесь к правке и проверьте интервалы заново."};
  if (review.stale) return {title:"Ваш черновик",note:"Сравните черновик с текущей версией."};
  if (review.bands.length>1)
    return {title:"Проверьте интервалы",note:"Все интервалы сохранятся вместе в одной версии."};
  return {title:"Проверьте тариф",note:""};
}

function Preview({ review, plan, busy }: { review: Review; plan: Plan; busy: boolean }) {
  const b = review.bands[0];
  const changed = outdated(review,plan);
  const {title,note} = previewCopy(review,changed);
  return <>
    <h3 id="rate-preview" tabIndex={-1}>{title}</h3>
    {!changed && !review.stale && !busy && <p>Пересечений нет. Изменения ещё не сохранены.</p>}
    {changed && <CurrentTerms review={review} plan={plan}/>}
    <p>{courtName(b.court)} · {when(b.from)}{b.from!==b.through && " — "+when(b.through)}
      <br/>{b.days.length===7 ? "Каждый день" : b.days.map(n=>weekdays[n-1]).join(", ")}</p>
    <ol className={s.preview}><DraftHours review={review} changed={changed}/></ol>
    <p>{note} Существующие брони сохранят свою цену.</p>
  </>;
}

export function AddRate({ plan, busy, save, warn, check }: {
  plan: Plan; busy: boolean; save: (write: Write) => void; warn: (text: string) => void;
  check: (bands: Band[]) => Promise<PreviewResult | undefined>;
}) {
  const first = earliest(plan);
  const [draft,setDraft] = useState<{from:string; through:string; defaults:Plan["defaults"]}>();
  const {from,through,defaults} = draft ?? {from:first,through:first,defaults:plan.defaults};
  const expired = !!from && from<first;
  const firstDate = useRef<HTMLInputElement>(null);
  const uid = useRef(1);
  const form = useRef<HTMLFormElement>(null);
  const [rows,setRows] = useState<Interval[]>([{id:0,start:9,end:17,evening:false}]);
  const [review,setReview] = useState<Review>();
  const [issue,setError] = useState<{ row?:number; text:string; revision:number; today:string }>();
  const error = issue?.revision===plan.revision && issue.today===plan.today ? issue : undefined;
  const unavailable = error && error.row===undefined;
  const changed = review && outdated(review,plan);
  const next = availableInterval(rows);
  const multiple = rows.length>1;
  // An asynchronous response can reach the next frame before React mounts its target.
  useLayoutEffect(()=>{
    if (error) form.current?.querySelector<HTMLElement>('[role="alert"]')?.focus();
    else if (review && !review.stale) form.current?.querySelector<HTMLElement>("#rate-preview")?.focus();
  },[error,review]);

  function focus(selector: string) {
    requestAnimationFrame(()=>form.current?.querySelector<HTMLElement>(selector)?.focus());
  }
  function keepDraft() {
    setDraft(current=>current ?? {from,through,defaults});
    setError(undefined);
  }
  function back() {
    if (busy) return;
    setReview(undefined);
    focus(expired ? "[name=from]" : changed ? "[name=start]" : "button[name=preview]");
  }
  return <form ref={form} className={s.editor} onChange={keepDraft}
    onKeyDown={event=>{ if (event.key==="Escape" && review) back(); }}
    onSubmit={async event => {
      event.preventDefault();
      if (busy || review) return;
      if (expired) return firstDate.current?.focus();
      const values = new FormData(event.currentTarget);
      const days = values.getAll("day").map(Number);
      if (!days.length) return warn("Выберите хотя бы один день недели.");
      const bands = rows.map(({start,end},i)=>({from,through,days,start,end,court:Number(values.get("court")),
        price:amount(values,"amount",i),coach:amount(values,"coach",i)}));
      if (!multiple && (event.nativeEvent as SubmitEvent).submitter?.getAttribute("name")==="add")
        return save({action:"add",band:bands[0]});
      setError(undefined);
      const result = firstOverlap(bands) ?? await check(bands);
      if (!result) return;
      if (typeof result==="object" && "text" in result) {
        setError({...result,revision:plan.revision,today:plan.today});
        return;
      }
      setReview({bands,revision:plan.revision,today:plan.today,stale:result==="stale",
        prices:result!=="stale" && "prices" in result ? result.prices : undefined});
    }}>
    <h2>Новый тариф</h2>
    <div hidden={!!review}>
      {expired ? <p id="rate-start-warning" className={c.warning}>
        Дата начала в черновике больше недоступна. Выберите {when(first)} или более позднюю дату.
      </p> : <p>{plan.policy.sameDay ? "Можно начать сегодня со свободных часов." : "Первый доступный день — завтра."}</p>}
      <fieldset disabled={busy || !!review} className={s.inputs}>
        <legend className={s.sr}>Условия тарифа</legend>
        <label className={s.wide}>Корт
          <select name="court">{[0,1,2,3].map(n => <option value={n} key={n}>{courtName(n)}</option>)}</select>
        </label>
        <label>С какой даты<input ref={firstDate} type="date" name="from" min={first} max={plan.last} required value={from}
          aria-invalid={expired || undefined} aria-describedby={expired ? "rate-start-warning" : undefined}
          onChange={event => {
            const value = event.target.value;
            setDraft({from:value,through:value>through || through===from ? value : through,defaults});
          }}/></label>
        <label>По какую включительно<input type="date" name="through" min={from || first} max={plan.last} required
          value={through} onChange={event => setDraft({from,through:event.target.value,defaults})}/></label>
        <fieldset className={s.days}>
          <legend>Дни недели</legend>
          <div>{weekdays.map((day,i) => <label key={day}>
            <input type="checkbox" name="day" value={i+1} defaultChecked/><span><i aria-hidden="true">✓</i>{day}</span>
          </label>)}</div>
        </fieldset>
        {rows.map(({id,start,end,evening},i)=><fieldset key={id} className={s.interval}>
          <legend className={multiple ? s.intervalTitle : s.sr}>Интервал {i+1}</legend>
          {error?.row===i && <div className={s.wide}>
            <p id="rate-overlap" role="alert" tabIndex={-1} className={c.warning}>{error.text}</p>
            <button className={s.errorLink} type="button" onClick={()=>focus("#start-"+id)}>К интервалу {i+1}</button>
          </div>}
          <label>Начало<select id={"start-"+id} name="start" value={start}
            aria-invalid={error?.row===i || undefined} aria-describedby={error?.row===i ? "rate-overlap" : undefined}
            onChange={event=>{
              const value = Number(event.target.value);
              setRows(rows.map(r=>r.id===id ? {...r,start:value,end:Math.max(value+1,r.end)} : r));
            }}>{Array.from({ length:12 },(_,n)=><option key={n} value={9+n}>{hour(9+n)}</option>)}</select></label>
          <label>Окончание<select name="end" value={end} onChange={event=>{
            const value = Number(event.target.value);
            setRows(rows.map(r=>r.id===id ? {...r,end:value} : r));
          }}>{Array.from({ length:21-start },(_,n)=><option key={n} value={start+1+n}>{hour(start+1+n)}</option>)}</select></label>
          <Amounts key={defaults.day+"-"+defaults.evening+"-"+defaults.coach}
            court={evening ? defaults.evening : defaults.day} coach={defaults.coach}/>
          {multiple && <button className={s.wide} type="button" onClick={()=>{
            keepDraft();
            const remaining = rows.filter(r=>r.id!==id);
            setRows(remaining);
            focus("#start-"+(remaining[i] ?? remaining[i-1]).id);
          }}>Убрать интервал {i+1}</button>}
        </fieldset>)}
        {next && <button className={s.wide} type="button" onClick={()=>{
          keepDraft();
          const id=uid.current++;
          setRows([...rows,{...next,id}]);
          focus("#start-"+id);
        }}>Добавить интервал</button>}
      </fieldset>
      {unavailable && <p id="rate-check-error" role="alert" tabIndex={-1} className={c.warning}>{error.text}</p>}
      <button name="preview" className={multiple ? c.primary : undefined} aria-disabled={busy}
        type={expired ? "button" : "submit"} disabled={!!review}
        aria-describedby={unavailable ? "rate-check-error" : undefined}
        onClick={expired && !busy ? ()=>firstDate.current?.focus() : undefined}>
        {multiple ? "Проверить тарифы" : "Проверить тариф"}
      </button>
      {!multiple && <button name="add" className={c.primary} aria-disabled={busy} disabled={!!review}
        type={expired ? "button" : "submit"} onClick={expired && !busy ? ()=>firstDate.current?.focus() : undefined}>
        Добавить тариф
      </button>}
      <p>Уже созданные брони сохранят свою цену.</p>
    </div>
    {review && <div className={s.review}>
      <Preview review={review} plan={plan} busy={busy}/>
      <button type="button" disabled={busy} onClick={back}>Вернуться к правке</button>
      {!changed && !review.stale && <button type="button" className={c.primary} disabled={busy}
        onClick={()=>save(multiple ? {action:"add",bands:review.bands} : {action:"add",band:review.bands[0]})}>
        {multiple ? "Сохранить тарифы" : "Сохранить тариф"}</button>}
    </div>}
  </form>;
}
