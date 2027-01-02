"use client";

import { StaffHeader, useStaff } from "../staff/access";
import { clubFetch } from "../contract";

import { useEffect, useEffectEvent, useRef, useState } from "react";
import { Wordmark } from "../club-art";
import { price } from "../club-schedule";
import c from "../club.module.css";
import s from "./tariffs.module.css";

import { AddRate } from "./add-rate";
import { Amounts, RateSummary } from "./rate-fields";
import { focusRate } from "./rate-focus";
import { tariffJournal, type Dismissal } from "./tariff-recovery";
import { ReplaceRate } from "./replace-rate";
import { StopRate } from "./stop-rate";
import { RateHistory } from "./rate-history";
import { amount, courtName, earliest, historyRows, hour, previewResult, weekdays, when,
  replacementResult, stopResult, sameBand, sameSchedule, type ReplaceRequest, type HistoryPage, type HistoryRequest,
  type Replacement, type ScheduledStop,
  type Actor, type Band, type Plan, type PriceDraft, type PreviewRequest, type PreviewResult, type Write } from "./rate-model";

type Request = { action: "read"; actor: Actor } | (Write & { actor: Actor; key: string; run: string; revision: number });
type Note = { text: string; error?: boolean; refresh?: boolean; retry?: Request; review?: boolean; compare?: boolean;
  dismiss?:Dismissal };
type Panel = { kind:"stop"; id:string } |
  { kind:"edit"|"schedule"; id:string; initial:Band; since:string; review:boolean; copied?:PriceDraft["copied"] };

const issues: Record<string,string> = {
  stale: "Список изменился. Обновите тарифы и проверьте условия перед сохранением.",
  reset: "Клуб перезапущен. Загрузите текущие тарифы.",
  overlap: "В это время уже действует другой тариф. Измените корт, дни или часы.",
  invalid: "Проверьте даты, дни недели и цены. В период должен попадать выбранный день. При смене цены укажите новую сумму.",
  limit: "Можно назначить до 32 тарифов. Уберите лишние интервалы или завершите ненужный тариф.",
  denied: "Доступ изменился. Обновите тарифы, чтобы проверить свои права.",
};

function afterRefresh(previous: Plan | undefined, next: Plan, panel?: Panel): {panel?:Panel; note:Note} {
  const normal = { text:next.rules.length ? "Тарифы загружены" : "Действуют только базовые цены" };
  if (!previous) return {note:normal};
  if (previous.run!==next.run || previous.actor!==next.actor)
    return {note:{text:"Клуб перезапущен. Проверьте актуальные тарифы.",error:true}};
  if (!next.canEdit) return {note:previous.canEdit
    ? {text:"Право на изменение тарифов отозвано. Правка закрыта.",error:true} : normal};
  if (!panel) return {note:normal};
  const before = previous.rules.find(rule=>rule.id===panel.id)?.band;
  const current = next.rules.find(rule=>rule.id===panel.id)?.band;
  if (!before || !current || current.through<earliest(next))
    return {note:{text:"Этот тариф больше нельзя изменить. Проверьте список.",error:true}};
  // A reprice can change the band under the same ID. Other rules can move or disappear.
  const changed = !sameBand(before,current) || earliest(previous)!==earliest(next);
  if (panel.kind==="stop")
    return {panel:changed || previous.revision!==next.revision ? undefined : panel,note:normal};
  if (panel.copied && (changed || previous.revision!==next.revision || previous.today!==next.today))
    return {note:{text:"Условия изменились. Выберите цены в истории заново.",error:true}};
  if (panel.review || changed) return {panel:{...panel,review:true},note:{
    text:"Условия тарифа изменились. Сверьте черновик перед сохранением.",error:true,review:true
  }};
  return {panel,note:normal};
}

function afterSave(previous: Plan | undefined, next: Plan, panel: Panel | undefined, request: Write, saved: number) {
  const { action } = request;
  const text = saved<next.revision
    ? "Подтверждено прежнее сохранение версии "+saved+". Текущая версия — "+next.revision+". Повтор ничего не изменил."
    : { policy:"Настройки сохранены",add:"bands" in request ? "Тарифы добавлены" : "Тариф добавлен",
        reprice:"original" in request ? "Условия тарифа изменены" : "Цена изменена",
        stop:"stopFrom" in request ? "Завершение тарифа сохранено" : "Тариф завершён" }[action] + " · версия " + saved;
  // Only the form that submitted its draft can consume it.
  if (panel && panel.kind!=="stop" && (action==="add" || action==="policy")) {
    const fresh = afterRefresh(previous,next,panel);
    return {panel:fresh.panel,note:fresh.note.error ? {...fresh.note,text:text+". "+fresh.note.text} : {text}};
  }
  return {panel:undefined,note:{text}};
}

function Rates({ plan, busy, save, panel, show, check }: {
  check: (terms:Replacement|ScheduledStop)=>Promise<PreviewResult|undefined>;
  plan: Plan; busy: boolean; save: (write: Write) => void;
  panel?: Panel; show: (panel?: Panel) => void;
}) {
  const stop = panel?.kind==="stop" ? panel.id : undefined;
  const edit = panel?.kind==="edit" ? panel : undefined;
  const schedule = panel?.kind==="schedule" ? panel : undefined;
  const since = useRef<HTMLInputElement>(null);
  return <section className={s.list} aria-labelledby="rules">
    <h2 id="rules">Особые тарифы</h2>
    {!plan.rules.length ? <p>Пока действуют только базовые цены. Назначьте особую цену для выбранных часов и кортов.</p> :
      <ul>{plan.rules.map(({id,band:b}) => <li key={id}>
        <div className={s.row}>
          <div>
            <strong>{courtName(b.court)} · {hour(b.start)}–{hour(b.end)}</strong>
            <p>{when(b.from)}{b.from!==b.through && " — "+when(b.through)}</p>
            <p>{b.days.length===7 ? "Каждый день" : b.days.map(n=>weekdays[n-1]).join(", ")}</p>
          </div>
          <div><strong>{price(b.price)}/ч</strong><p>Тренер +{price(b.coach)}</p></div>
          {plan.canEdit && b.through>=earliest(plan) && <div className={s.actions}>
            <button type="button" disabled={busy} aria-expanded={edit?.id===id}
              onClick={()=>show(edit?.id===id ? undefined : {kind:"edit",id,initial:b,review:false,
                since:b.from>earliest(plan) ? b.from : earliest(plan)})}>
              {edit?.id===id ? "Отменить правку" : "Изменить цену"}
            </button>
            <button type="button" id={"terms-"+id} disabled={busy} aria-expanded={schedule?.id===id}
              onClick={()=>show(schedule?.id===id ? undefined : {kind:"schedule",id,initial:b,review:false,
                since:b.from>earliest(plan) ? b.from : earliest(plan)})}>
              {schedule?.id===id ? "Отменить изменение" : "Изменить условия"}
            </button>
            <button type="button" id={"stop-"+id} disabled={busy} aria-expanded={stop===id}
              onClick={()=>show(stop===id ? undefined : {kind:"stop",id})}>
              {stop===id ? "Оставить" : "Завершить"}
            </button>
          </div>}
        </div>
        {schedule?.id===id && <ReplaceRate draft={schedule} plan={plan} current={b} busy={busy} check={check}
          save={terms=>save({action:"reprice",...terms})} resume={()=>show({...schedule,review:false})}
          cancel={()=>{ show(); requestAnimationFrame(()=>{
            const trigger=schedule.copied && document.getElementById(schedule.copied.trigger);
            focusRate(trigger?.getClientRects().length ? trigger : document.getElementById("terms-"+id));
          }); }}/>}
        {edit?.id===id && <form className={s.edit} aria-label="Изменить цену" onSubmit={event=>{
          event.preventDefault();
          if (busy || edit.review || !plan.canEdit) return;
          const values = new FormData(event.currentTarget);
          save({ action:"reprice", id, band:{ ...b, from:String(values.get("since")),
            price:amount(values,"amount"), coach:amount(values,"coach") } });
        }}>
          <fieldset disabled={busy || edit.review} className={s.inputs}>
            <legend className={s.sr}>Новые цены</legend>
            <label className={s.wide}>С какой даты изменить цену
              <input ref={since} name="since" type="date" min={b.from>earliest(plan) ? b.from : earliest(plan)}
                max={b.through} defaultValue={edit.since} required/>
            </label>
            <Amounts court={edit.initial.price} coach={edit.initial.coach}/>
          </fieldset>
          {edit.review ? <div className={c.warning}>
            <strong>Черновик не сохранён</strong>
            {!sameSchedule(b,edit.initial) && <RateSummary band={b}/>}
            <p>Тариф с {when(b.from)} — {price(b.price)}/ч. Доплата за тренера — {price(b.coach)}.
              Проверьте дату начала и обе суммы.</p>
            <button id="review-rate" type="button" disabled={busy} onClick={()=>{
              show({...edit,review:false});
              requestAnimationFrame(()=>since.current?.focus());
            }}>Продолжить правку</button>
          </div> : <>
            <p>До выбранной даты действует прежняя цена. Суммы в созданных бронях сохранятся.</p>
            <button type="submit" className={c.primary} aria-disabled={busy}>Сохранить цену</button>
          </>}
        </form>}
        {stop===id && <StopRate plan={plan} id={id} original={b} busy={busy} check={check} save={save}
          cancel={()=>{ show(); requestAnimationFrame(()=>focusRate(document.getElementById("stop-"+id))); }}/>}
      </li>)}</ul>}
  </section>;
}

function Feedback({busy,loaded,note,repeat}:{
  busy:boolean; loaded:boolean; note?:Note; repeat:(request?:Request,dismiss?:Dismissal)=>void;
}) {
  if (busy) return <p>{loaded ? "Проверяем тарифы…" : "Загружаем тарифы…"}</p>;
  if (!note) return null;
  return <div className={note.error ? c.warning : s.success}>
    {note.text}
    {note.review && <button type="button" onClick={()=>document.getElementById("review-rate")?.focus()}>
      К черновику
    </button>}
    {(note.retry || note.refresh) && <button type="button" onClick={()=>repeat(note.retry)}>
      {note.retry ? "Повторить" : note.compare ? "Сравнить с текущей версией" : "Обновить тарифы"}
    </button>}
    {note.dismiss && <button type="button" onClick={()=>repeat(undefined,note.dismiss)}>Завершить сверку</button>}
  </div>;
}

export default function Tariffs() {
  const staff = useStaff();
  const [actor,setActor] = useState<Actor>(staff?.actor === "admin" ? "admin" : "owner");
  const [plan,setPlan] = useState<Plan>();
  const [history,setHistory] = useState<HistoryPage>();
  const [busy,setBusy] = useState(true);
  const [note,setNote] = useState<Note>();
  const [panel,setPanel] = useState<Panel>();
  const [added,setAdded] = useState(0);
  const message = useRef<HTMLDivElement>(null);
  const sequence = useRef(0);

  function notify(value: Note) {
    setNote(value);
    requestAnimationFrame(()=>focusRate(message.current));
  }

  async function recover(current:Plan, id:number, signal?:AbortSignal, dismiss?:Dismissal) {
    if (!staff || !current.canEdit) return false;
    try {
      const journal=tariffJournal(current);
      const ref=journal.load();
      if (!ref) return false;
      const response=await clubFetch("/club/tariffs/data",{
        method:"POST", cache:"no-store", redirect:"error", headers:{"Content-Type":"application/json"},
        signal:AbortSignal.any([AbortSignal.timeout(10000),...(signal ? [signal] : [])]),
        body:JSON.stringify({action:"lookup",actor:current.actor,run:current.run,
          key:ref.key,revision:ref.revision,lookup:ref.action})
      });
      const result=await response.json();
      if (sequence.current!==id || signal?.aborted) return true;
      if (!response.ok) {
        if (response.status===403 || result?.error==="reset") {
          setPlan(undefined);
          setPanel(undefined);
          notify({text:response.status===403 ? issues.denied : issues.reset,error:true,refresh:true});
          return true;
        }
        throw new Error("unavailable");
      }
      notify(journal.resolve(ref,result,dismiss));
    } catch {
      if (sequence.current!==id || signal?.aborted) return true;
      notify({text:"Не удалось сверить изменение. Проверьте соединение и доступ к хранилищу вкладки.",
        error:true,refresh:true});
    }
    setPanel(undefined);
    setPlan(current);
    return true;
  }

  async function send(request: Request | PreviewRequest | ReplaceRequest | HistoryRequest, signal?: AbortSignal,
      dismiss?:Dismissal): Promise<PreviewResult | undefined> {
    const visible = history?.rows ?? plan?.history;
    if (request.action==="history" && (!visible || busy)) return;
    const id = ++sequence.current;
    // Keep keyboard focus on a persistent element when the retry button disappears.
    // Initial reads and role changes must not take focus from the user.
    const manualRead = request.action==="read" && !signal;
    if (staff && "key" in request) {
      try {
        if (!plan || plan.run!==request.run || plan.actor!==request.actor) throw new Error("changed editor");
        const journal=tariffJournal(plan);
        if (!journal.matches(request)) throw new Error("changed reference");
      } catch {
        notify({text:"Номер запроса недоступен. Обновите тарифы перед сохранением.",error:true,refresh:true});
        return;
      }
    }
    if (manualRead) focusRate(message.current);
    setBusy(true);
    if (request.action==="history" && visible) setHistory({rows:visible,loading:true});
    else setNote(undefined);
    try {
      const res = await clubFetch("/club/tariffs/data", {
        method:"POST", cache:"no-store", redirect:"error", headers:{ "Content-Type":"application/json" },
        signal:AbortSignal.any([AbortSignal.timeout(10000),...(signal ? [signal] : [])]),
        body:JSON.stringify(request),
      });
      const value = await res.json();
      if (sequence.current!==id || signal?.aborted) return;
      if (!res.ok) {
        const error = value?.error;
        if (res.status>=500 || !Object.hasOwn(issues,error)) throw new Error("unavailable");
        if (staff && plan && "key" in request && (res.status===400 && error==="invalid" ||
            res.status===409 && ["stale","overlap","limit"].includes(error))) tariffJournal(plan).clear(request);
        if (request.action==="history" && !["stale","denied","reset"].includes(error))
          throw new Error("unavailable");
        if (request.action==="preview" && "stopFrom" in request && error==="invalid")
          return {text:"В оставшемся сроке нет подходящих дней. Выберите более раннюю дату."};
        if (request.action==="preview" && "original" in request && error==="invalid")
          return {text:"Измените условия. Проверьте сумму, даты и дни недели. Дата перехода должна попадать в срок действия прежнего тарифа."};
        if ((request.action==="preview" && !("original" in request) || "bands" in request) && error==="stale") {
          notify({ text:"Тарифы изменились. Ваши интервалы не сохранены. Черновик остался в форме.",
            error:true, refresh:true, compare:true });
          return "stale";
        }
        if (error==="denied" || error==="reset") {
          setPlan(undefined);
          setPanel(undefined);
          setHistory(undefined);
        } else if (request.action==="history" && visible) {
          setHistory({rows:visible});
        }
        notify({ text:issues[error], error:true, refresh:["denied","stale","reset"].includes(error) });
        return;
      }
      if (request.action==="history") {
        setHistory({rows:historyRows(request,value)});
        return;
      }
      if (request.action==="preview") {
        if (value.actor!==request.actor || value.run!==request.run || value.revision!==request.revision ||
            typeof value.today!=="string" || "saved" in value) throw new Error("invalid preview");
        if (value.today!==plan?.today) {
          notify({ text:"В клубе начался новый день. Обновите тарифы и проверьте даты черновика.",
            error:true, refresh:true, compare:!("original" in request) });
          return "stale";
        }
        if ("stopFrom" in request && plan) return stopResult(request,plan,value);
        if ("original" in request && "band" in request) return replacementResult(request,value);
        if (!("compare" in request)) throw new Error("invalid preview");
        return previewResult("band" in request ? [request.band] : request.bands,value.conflict,value.prices);
      }
      if (value.actor!==request.actor || !Array.isArray(value.rules) || (request.action!=="read" &&
        (value.run!==request.run || value.saved!==request.revision+1 || !Number.isInteger(value.revision) ||
          value.revision<value.saved || value.tariffPartition!==plan?.tariffPartition))) throw new Error("unavailable");
      setHistory(undefined);
      if (request.action==="read") {
        if (await recover(value,id,signal,dismiss) || sequence.current!==id || signal?.aborted) return;
      } else if (staff && plan) tariffJournal(plan).clear(request);
      if (manualRead) {
        // Announce completion without taking focus back if the user moved on.
        const fresh = afterRefresh(plan,value,panel);
        setPanel(fresh.panel);
        setNote(fresh.note);
        if (note?.compare) requestAnimationFrame(()=>document.getElementById("rate-preview")?.focus());
      }
      setPlan(value);
      if (request.action!=="read") {
        const fresh = afterSave(plan,value,panel,request,value.saved);
        setPanel(fresh.panel);
        if (request.action==="add") setAdded(n=>n+1);
        notify(fresh.note);
      }
    } catch {
      if (sequence.current!==id || signal?.aborted) return;
      if (request.action==="history") {
        if (visible) setHistory({rows:visible,retry:request.historyThrough});
        return;
      }
      if (request.action==="preview")
        return {text:"Не удалось проверить интервалы. Ничего не сохранено. Повторите проверку."};
      notify({ error:true,retry:request,
        text:request.action==="read" ? "Не удалось загрузить тарифы." :
          "Ответ не получен. Повторите запрос с тем же номером, чтобы проверить сохранение." });
    } finally {
      if (sequence.current===id && !signal?.aborted) setBusy(false);
    }
  }

  const initialRead = useEffectEvent((role:Actor, signal:AbortSignal)=>{
    void send({ action:"read",actor:role },signal);
  });
  useEffect(()=>{
    const controller = new AbortController();
    initialRead(actor,controller.signal);
    return ()=>controller.abort();
  },[actor]);

  const blocked = busy || !!note?.retry || !!note?.refresh;
  function save(write: Write) {
    if (!plan || blocked) return;
    const request={ ...write, actor, run:plan.run, revision:plan.revision, key:crypto.randomUUID() };
    if (staff) {
      try { tariffJournal(plan).stage(request); }
      catch {
        notify({text:"Не удалось записать номер запроса во вкладке. Изменение не отправлено. Обновите тарифы.",
          error:true,refresh:true});
        return;
      }
    }
    void send(request);
  }

  return <div className={c.club}>
    <a className={c.skip} href="#rates">К тарифам</a>
    {staff ? <StaffHeader user={staff}/> : <header className={c.top}>
      <div className={c.brand}><Wordmark/><span>Тестовый клуб</span></div>
      <label className={c.role}><span>Сменить роль</span>
        <select name="role" aria-label="Сменить роль" value={actor} disabled={busy || !!note?.retry}
          onChange={event=>{
            setPlan(undefined); setHistory(undefined); setNote(undefined); setPanel(undefined); setBusy(true);
            setActor(event.target.value as Actor);
          }}>
          <option value="owner">Владелец</option><option value="admin">Администратор</option>
        </select>
      </label>
      <a className={c.jump} href="/club/settings">Настройки</a>
      <a className={c.jump} href="/club">Расписание</a>
    </header>}
    <main className={c.main} id="rates" tabIndex={-1}>
      <div className={s.title}>
        <div><h1>Тарифы кортов</h1><p>Новосибирск · Время клуба{plan && " · Версия "+plan.revision}</p></div>
        <button type="button" disabled={busy || !!note?.retry} onClick={()=>void send({action:"read",actor})}>
          Обновить
        </button>
      </div>
      <div className={s.feedback} ref={message} tabIndex={-1} role="status" aria-atomic="true">
        <Feedback loaded={!!plan} busy={busy && !history?.loading} note={note}
          repeat={(request,dismiss)=>void send(request ?? {action:"read",actor},undefined,dismiss)}/>
      </div>
      {plan && <div key={plan.run} className={s.grid} data-rates-ready="">
        <section className={s.base} aria-labelledby="base">
          <h2 id="base">Базовые цены <span>за час</span></h2>
          <dl>
            <div><dt>09:00–17:00</dt><dd>{price(plan.defaults.day)}</dd></div>
            <div><dt>17:00–21:00</dt><dd>{price(plan.defaults.evening)}</dd></div>
            <div><dt>С тренером</dt><dd>+{price(plan.defaults.coach)}</dd></div>
          </dl>
        </section>
        {plan.canEdit && <AddRate key={added} plan={plan} busy={blocked} save={save}
          check={bands=>send({action:"preview",actor,run:plan.run,revision:plan.revision,compare:true,
            ...(bands.length===1 ? {band:bands[0]} : {bands})})}
          warn={text=>notify({text,error:true})}/>}
        <div className={s.column}>
          <Rates plan={plan} busy={blocked} save={save} panel={panel}
            check={terms=>send({action:"preview",actor,run:plan.run,revision:plan.revision,...terms})} show={next=>{
            if (note?.review) setNote(undefined);
            setPanel(next);
          }}/>
          {actor==="owner" && plan.canEdit ? <form className={s.policy} key={plan.revision+"policy"} onSubmit={event=>{
            event.preventDefault();
            const values = new FormData(event.currentTarget);
            save({ action:"policy",policy:{ adminEdit:values.has("admin"),sameDay:values.has("today") } });
          }}>
            <h2>Права и сроки</h2>
            <label><input name="admin" type="checkbox" disabled={blocked} defaultChecked={plan.policy.adminEdit}/>
              Администратор площадки может менять тарифы</label>
            <label><input name="today" type="checkbox" disabled={blocked} defaultChecked={plan.policy.sameDay}/>
              Разрешить изменения с сегодняшнего дня</label>
            <button type="submit" disabled={blocked}>Сохранить настройки</button>
          </form> : <p className={s.admin}>{plan.canEdit ? "Права и сроки задаёт владелец клуба." :
            "Доступен только просмотр. Для изменения тарифов проверьте свои права."}</p>}
          <RateHistory plan={plan} page={history} blocked={blocked}
            copy={panel ? undefined : draft=>setPanel({...draft,kind:"schedule",review:false})} load={historyThrough=>
            void send({action:"history",actor,run:plan.run,revision:plan.revision,historyThrough})}/>
        </div>
      </div>}
    </main>
  </div>;
}
