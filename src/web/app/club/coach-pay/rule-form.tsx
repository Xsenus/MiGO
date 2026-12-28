import { useId, useLayoutEffect, useRef, useState, type FormEvent } from "react";
import { minor, plus, rateLabel, triggers, when, type Rate, type Terms, type Trainer, type Policy } from "./contract";
import c from "../club.module.css";
import s from "./pay.module.css";

export function TermsSummary({terms}:{terms:Terms}) {
  return <div className={s.terms}>
    <strong>{rateLabel(terms.lesson)}{terms.lesson.kind==="percent" && " от работы тренера"}</strong>
    <p>{triggers[terms.trigger]}</p>
    <p>Отмена · {terms.cancellation ? rateLabel(terms.cancellation) : "без начисления"}</p>
    <p>Неявка · {terms.noShow ? rateLabel(terms.noShow) : "без начисления"}</p>
  </div>;
}

function RateFields({title,field,rate,optional=false,problem}:{
  title:string;field:string;rate?:Rate|null;optional?:boolean;problem?:{field:string};
}) {
  const [kind,select] = useState(rate?.kind ?? (optional ? "off" : "fixed"));
  const label = useId();
  const invalid = problem?.field===field;
  const group = useRef<HTMLDivElement>(null);
  const input = useRef<HTMLInputElement>(null);
  // Wait for the description to take up space in the dialog before positioning
  // the field. Repeating the same invalid submission must also restore focus.
  useLayoutEffect(()=>{
    if (invalid) {
      input.current?.focus({preventScroll:true});
      group.current?.scrollIntoView({block:"center",behavior:"instant"});
    }
  },[invalid,problem]);
  return <div ref={group} className={s.rate} role="group" aria-labelledby={label}>
    <label><span id={label}>{title}</span>
      <select value={kind} name={field} onChange={event=>select(event.target.value)}>
        {optional && <option value="off">Без начисления</option>}
        <option value="fixed">Фиксированная сумма</option>
        <option value="percent">Процент от работы</option>
      </select>
    </label>
    {kind!=="off" && <label key={kind}>{kind==="percent" ? "Ставка, %" : "Сумма, ₽"}
      <input ref={input} inputMode="decimal" name={field+"Value"} required
        aria-invalid={invalid} aria-describedby={invalid ? label+"-error" : undefined}
        aria-label={(kind==="percent" ? "Ставка, %" : "Сумма, ₽")+" · "+title}
        defaultValue={rate?.kind===kind ? String(rate.value/100).replace(".",",") : ""}/>
    </label>}
    {invalid && <p className={s.error} id={label+"-error"} role="alert">{kind==="percent" ?
      "Введите ставку от 0,01 до 100 % с точностью до сотых." :
      "Введите сумму от 0,01 до 1 000 000 ₽ с точностью до копейки."}</p>}
  </div>;
}

type RuleProps = {
  day:string; today:string; trainers:Trainer[]; current?:Policy; busy:boolean;
  review:(trigger:HTMLElement|null, action:string, fields:object, title:string, detail:string, terms?:Terms)=>void;
  name:(coach:number|null)=>string;
};

export function RuleForm({day,today,trainers,current,busy,review,name}:RuleProps) {
  const [problem,setProblem] = useState<{field:string}>();
  const old = current?.terms;
  const [target,setTarget] = useState(current?.coachId ?? null);
  const [from,setFrom] = useState(day < today ? today : day);
  function submit(e: FormEvent<HTMLFormElement>) {
    e.preventDefault();
    const data = new FormData(e.currentTarget);
    const coachId = current ? current.coachId : target;
    function parse(field:string):Rate|null {
      const kind = data.get(field);
      if (kind==="off") return null;
      const value = minor(String(data.get(field+"Value")));
      if (kind!=="percent" && kind!=="fixed" || !value || value>(kind==="percent" ? 10000 : 100000000))
        throw new Error(field);
      return {kind,value};
    }
    try {
      const lesson = parse("lesson");
      if (!lesson) throw new Error("lesson");
      const terms = {lesson,trigger:data.get("trigger") as Terms["trigger"],cancellation:parse("cancellation"),noShow:parse("noShow")};
      setProblem(undefined);
      review((e.nativeEvent as SubmitEvent).submitter,"set",{coachId,from,terms},"Сохранить правило",name(coachId)+" · с "+when(from),terms);
    } catch (error) {
      const field = error instanceof Error ? error.message : "lesson";
      setProblem({field});
    }
  }

  return <form onSubmit={submit} className={s.editor} onChange={()=>setProblem(undefined)}>
    <fieldset disabled={busy}>
      <legend>{old ? "Изменить правило" : "Новое правило"}</legend>
      <label>Для кого
        <select name="coach" disabled={!!current} defaultValue={current?.coachId ?? ""} onChange={e=>setTarget(Number(e.target.value)||null)}>
          <option value="">Весь клуб</option>
          {trainers.filter(t=>t.enabled || t.person===current?.coachId).map(t=>
            <option value={t.person} key={t.person}>{t.name}{!t.enabled && " · доступ приостановлен"}</option>)}
        </select>
      </label>
      {target && <p className={s.note}>{name(target)}</p>}
      <label>Дата начала
        <input type="date" name="from" required min={today} max={plus(today,365)}
          value={from} onChange={e=>setFrom(e.target.value)}/>
      </label>
      <label>Условие начисления
        <select name="trigger" defaultValue={old?.trigger ?? "paid_attended"}>
          {Object.entries(triggers).map(([v,label])=><option value={v} key={v}>{label}</option>)}
        </select>
      </label>
      <RateFields field="lesson" title="Занятие" rate={old?.lesson} problem={problem}/>
      <p className={s.note}>Процент считаем от стоимости работы тренера без аренды корта.</p>
      <RateFields field="cancellation" title="Отмена" rate={old?.cancellation} optional problem={problem}/>
      <RateFields field="noShow" title="Неявка" rate={old?.noShow} optional problem={problem}/>
      <div className={s.actions}>
        <button className={c.primary} type="submit">Проверить правило</button>
        {current && old && target===current.coachId && <button className={c.cancel} type="button" disabled={!from || from<today || from>plus(today,365)}
          onClick={e=>review(e.currentTarget,"stop",{from,coachId:current.coachId},"Остановить правило",
            name(current.coachId)+" · с "+when(from)+". "+(current.coachId ?
              "С этой даты действует общее правило клуба, если оно задано." : "Персональные правила сохранятся."))}>
          Остановить правило
        </button>}
      </div>
    </fieldset>
  </form>;
}
