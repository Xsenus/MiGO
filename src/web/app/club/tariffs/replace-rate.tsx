import { useLayoutEffect, useRef, useState } from "react";
import { price } from "../club-schedule";
import { Amounts, RateSummary } from "./rate-fields";
import { focusRate } from "./rate-focus";
import { amount, courtName, earliest, hour, weekdays, when,
  type Band, type Plan, type PreviewResult, type PriceDraft, type Replacement } from "./rate-model";
import c from "../club.module.css";
import s from "./tariffs.module.css";

export type CheckTerms = (terms:Replacement)=>Promise<PreviewResult|undefined>;
type Draft = { id:string; initial:Band; since:string; review:boolean; copied?:PriceDraft["copied"] };
type Review = { terms:Replacement; retained:Band|null; revision:number; today:string };

function TermsFields({draft,plan,current,disabled}:{
  draft:Draft;plan:Plan;current:Band;disabled:boolean;
}) {
  const b=draft.initial;
  const days=new Set(b.days);
  const first=current.from>earliest(plan) ? current.from : earliest(plan);
  if (draft.copied) return <fieldset disabled={disabled} className={s.inputs}>
    <legend className={s.source}>Цены из записи № {draft.copied.revision}</legend>
    <div className={s.wide}>
      <strong>Корт {price(draft.copied.price)}/ч · тренер +{price(draft.copied.coach)}</strong>
      <p>Корт, дни и часы останутся как в текущем тарифе.</p>
    </div>
    <label className={s.wide}>Дата перехода<input type="date" name="from" min={first} max={current.through}
      defaultValue={draft.since} required/></label>
  </fieldset>;
  return <fieldset disabled={disabled} className={s.inputs}>
    <legend className={s.sr}>Новые условия</legend>
    <label className={s.wide}>Корт
      <select name="court" defaultValue={b.court}>
        {[0,1,2,3].map(n=><option key={n} value={n}>{courtName(n)}</option>)}
      </select>
    </label>
    <label>Дата перехода<input type="date" name="from" min={first} max={current.through}
      defaultValue={draft.since} required/></label>
    <label>Последний день<input type="date" name="through" min={first} max={plan.last}
      defaultValue={b.through} required/></label>
    <fieldset className={s.days}>
      <legend>Дни недели</legend>
      <div>{weekdays.map((day,i)=><label key={day}>
        <input type="checkbox" name="day" value={i+1} defaultChecked={days.has(i+1)}/>
        <span><i aria-hidden="true">✓</i>{day}</span>
      </label>)}</div>
    </fieldset>
    <label>Начало<select name="start" defaultValue={b.start}>
      {Array.from({length:12},(_,i)=><option key={i} value={9+i}>{hour(9+i)}</option>)}
    </select></label>
    <label>Окончание<select name="end" defaultValue={b.end}>
      {Array.from({length:12},(_,i)=><option key={i} value={10+i}>{hour(10+i)}</option>)}
    </select></label>
    <Amounts court={b.price} coach={b.coach}/>
  </fieldset>;
}

function Comparison({review,busy,back,save,source}:{
  review:Review;busy:boolean;back:()=>void;save:(terms:Replacement)=>void;source?:number;
}) {
  const {original,band}=review.terms;
  return <div className={s.terms}>
    <h3 tabIndex={-1}>Проверьте изменения</h3>
    <strong>Сейчас</strong>
    <RateSummary band={original}/>
    {source && <p>С тренером за час · {price(original.price+original.coach)}</p>}
    {review.retained && <p>Прежние условия сохранятся по {when(review.retained.through)} включительно.</p>}
    <strong>После перехода{source && " · цены из записи № "+source}</strong>
    <RateSummary band={band}/>
    {source && <p>С тренером за час · {price(band.price+band.coach)}</p>}
    <p>{!source && "Для часов, которые выйдут из тарифа, вернутся базовые цены. "}Стоимость созданных броней сохранится.</p>
    <div className={s.actions}>
      <button type="button" disabled={busy} onClick={back}>Вернуться к условиям</button>
      <button type="button" disabled={busy} className={c.primary}
        onClick={()=>save(review.terms)}>Подтвердить изменение</button>
    </div>
  </div>;
}

function readTerms(values:FormData):Band {
  return {court:Number(values.get("court")),days:values.getAll("day").map(Number),
    from:String(values.get("from")),through:String(values.get("through")),
    start:Number(values.get("start")),end:Number(values.get("end")),
    price:amount(values,"amount"),coach:amount(values,"coach")};
}

export function ReplaceRate({draft,plan,current,busy,check,save,resume,cancel}:{
  draft:Draft; plan:Plan; current:Band; busy:boolean; check:CheckTerms;
  save:(terms:Replacement)=>void; resume:()=>void; cancel:()=>void;
}) {
  const form=useRef<HTMLFormElement>(null);
  const [review,setReview]=useState<Review>();
  const [error,setError]=useState<{text:string}>();
  const ready=!draft.review && review?.revision===plan.revision && review.today===plan.today;
  const pendingFocus=useRef<string|null>(draft.copied ? "[name=from]" : null);
  useLayoutEffect(()=>{
    if (busy || draft.review || !pendingFocus.current) return;
    const target=form.current?.querySelector<HTMLElement>(pendingFocus.current);
    if (!target) return;
    pendingFocus.current=null;
    focusRate(target);
  },[error,review,busy,draft.review]);
  function back() {
    pendingFocus.current="[name=from]";
    setReview(undefined);
    setError(undefined);
    if (draft.review) resume();
  }
  function warn(text:string) {
    pendingFocus.current="[role=alert]";
    setError({text});
  }
  async function preview(values:FormData) {
    const band=draft.copied ? {...current,from:String(values.get("from")),
      price:draft.copied.price,coach:draft.copied.coach} : readTerms(values);
    if (!band.days.length) return warn("Выберите хотя бы один день недели.");
    if (band.start>=band.end) return warn("Окончание должно быть позже начала.");
    if (band.through<band.from) return warn("Последний день раньше даты перехода.");
    const terms={id:draft.id,original:current,band};
    setError(undefined);
    const result=await check(terms);
    if (!result || result==="stale") return;
    if ("text" in result) return warn(result.text);
    if (!("retained" in result)) return;
    pendingFocus.current="h3";
    setReview({terms,retained:result.retained,revision:plan.revision,today:plan.today});
  }
  return <form ref={form} className={s.edit} aria-label={draft.copied ? "Цены из истории" : "Изменить условия"}
    onKeyDown={event=>{ if (!busy && event.key==="Escape") { if (ready) back(); else cancel(); } }}
    onSubmit={event=>{
      event.preventDefault();
      if (!busy && !ready && !draft.review) void preview(new FormData(event.currentTarget));
    }}>
    <div hidden={ready}>
      {draft.review && <div className={c.warning}>
        <strong>Условия изменились. Сверьте черновик с текущим тарифом.</strong>
        <RateSummary band={current}/>
        <button id="review-rate" type="button" onClick={back} disabled={busy}>Продолжить правку</button>
      </div>}
      <TermsFields draft={draft} plan={plan} current={current} disabled={busy || ready || draft.review}/>
      {error && !draft.review && <div className={c.warning} role="alert" tabIndex={-1}>{error.text}</div>}
      <p>До даты перехода сохранятся прежние условия. Проверка не изменит тариф.</p>
      <div className={s.actions}>
        <button type="submit" className={c.primary} disabled={busy || ready || draft.review}>Проверить условия</button>
        {draft.copied && <button type="button" disabled={busy} onClick={cancel}>К истории</button>}
      </div>
    </div>
    {ready && <Comparison review={review} busy={busy} back={back} save={save} source={draft.copied?.revision}/>}
  </form>;
}
