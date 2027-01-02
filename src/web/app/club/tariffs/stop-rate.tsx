import { useLayoutEffect, useRef, useState } from "react";
import { Comparison } from "./rate-fields";
import { focusRate } from "./rate-focus";
import { courtName, earliest, hour, when,
  type Band, type Plan, type PreviewResult, type ScheduledStop, type StopReview, type Write } from "./rate-model";
import c from "../club.module.css";
import s from "./tariffs.module.css";

type Props = {
  plan:Plan; id:string; original:Band; busy:boolean; save:(command:Write)=>void; cancel:()=>void;
  check:(terms:ScheduledStop)=>Promise<PreviewResult|undefined>;
};

type Step = {kind:"quick"} | {kind:"date"} | {kind:"error"; text:string}
  | {kind:"review"; terms:ScheduledStop; result:StopReview; revision:number; today:string};

export function StopRate({plan,id,original,busy,check,save,cancel}:Props) {
  const first=original.from>earliest(plan) ? original.from : earliest(plan);
  const [step,setStep]=useState<Step>({kind:"quick"});
  const root=useRef<HTMLDivElement>(null);
  const nextFocus=useRef<string|null>(null);
  function show(next:Step, selector:string) {
    nextFocus.current=selector;
    setStep(next);
  }
  useLayoutEffect(()=>{
    if (busy || !nextFocus.current) return;
    focusRate(root.current?.querySelector<HTMLElement>(nextFocus.current) ?? null);
    nextFocus.current=null;
  },[step,busy]);
  function edit() {
    show({kind:"date"},"[name=stopFrom]");
  }
  async function preview(values:FormData) {
    const terms={id,original,stopFrom:String(values.get("stopFrom"))};
    const result=await check(terms);
    if (!result || result==="stale") return;
    if ("text" in result) return show({kind:"error",text:result.text},"[role=alert]");
    if ("effective" in result)
      show({kind:"review",terms,result,revision:plan.revision,today:plan.today},"h3");
  }
  const quick=step.kind==="quick";
  const review=step.kind==="review" && step.revision===plan.revision && step.today===plan.today ? step : null;
  return <div ref={root} className={s.confirm} onKeyDown={event=>{
    if (!busy && event.key==="Escape") { if (review) edit(); else cancel(); }
  }}>
    {quick ? <>
      <p>С {when(first)} для этих часов вернутся базовые цены. Стоимость существующих броней сохранится.</p>
      <div className={s.actions}>
        <button type="button" disabled={busy} onClick={edit}>Выбрать дату и проверить цены</button>
        <button type="button" className={c.cancel} disabled={busy} onClick={()=>save({action:"stop",id})}>
          Подтвердить завершение
        </button>
      </div>
    </> : <form className={s.edit} aria-label="Завершение тарифа" onSubmit={event=>{
      event.preventDefault();
      if (!busy && !review) void preview(new FormData(event.currentTarget));
    }}>
      <div hidden={!!review}>
        <fieldset className={s.inputs} disabled={busy || !!review}>
          <legend className={s.sr}>Возврат к базовым ценам</legend>
          <label className={s.wide}>С какой даты вернуть базовые цены
            <input type="date" name="stopFrom" min={first} max={original.through} defaultValue={first} required/>
          </label>
        </fieldset>
        {step.kind==="error" && <div role="alert" tabIndex={-1} className={c.warning}>{step.text}</div>}
        <p>До выбранной даты тариф сохранится. Проверка не изменит цены.</p>
        <div className={s.actions}>
          <button type="submit" className={c.primary} disabled={busy || !!review}>Проверить цены</button>
          <button type="button" disabled={busy} onClick={cancel}>Отменить завершение</button>
        </div>
      </div>
      {review && <div className={s.terms}>
        <h3 tabIndex={-1}>Возврат к базовым ценам</h3>
        <p>{courtName(original.court)} · {hour(original.start)}–{hour(original.end)}</p>
        {review.result.retained && <p>Особый тариф сохранится по {when(review.result.retained.through)} включительно.</p>}
        <strong>Первый день с базовыми ценами · {when(review.result.effective)}</strong>
        <ol className={s.preview}>{review.result.prices.map(part=>
          <Comparison key={part.start} part={part} after="После"/>)}</ol>
        <p>Стоимость оформленных броней сохранится.</p>
        <div className={s.actions}>
          <button type="button" disabled={busy} onClick={edit}>Изменить дату</button>
          <button type="button" className={c.cancel} disabled={busy}
            onClick={()=>save({action:"stop",...review.terms})}>Подтвердить завершение</button>
        </div>
      </div>}
    </form>}
  </div>;
}
