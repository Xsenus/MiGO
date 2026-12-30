"use client";

import { StaffHeader, useStaff } from "../staff/access";
import { clubFetch } from "../contract";

import { useEffect, useEffectEvent, useRef, useState } from "react";
import { Wordmark } from "../club-art";
import { price } from "../club-schedule";
import c from "../club.module.css";
import s from "./tariffs.module.css";

type Actor = "owner" | "admin";
type Band = {
  from: string; through: string; days: number[]; start: number; end: number;
  court: number; price: number; coach: number;
};
type Policy = { adminEdit: boolean; sameDay: boolean };
type Write = { action: "add"; band: Band } | { action: "reprice"; band: Band; id: string }
  | { action: "stop"; id: string } | { action: "policy"; policy: Policy };
type Plan = {
  run: string; actor: Actor; revision: number; canEdit: boolean; today: string; last: string;
  policy: Policy; defaults: { day: number; evening: number; coach: number };
  rules: { id: string; band: Band }[];
  history: (Policy & { author: string; revision: number; actor: Actor; action: Write["action"]; at: string; band: Band | null; previous: Band | null; id: string | null })[];
};
type Request = { action: "read"; actor: Actor } | (Write & { actor: Actor; key: string; run: string; revision: number });
type Note = { text: string; error?: boolean; refresh?: boolean; retry?: Request; review?: boolean };
type Panel = { kind:"stop"; id:string } |
  { kind:"edit"; id:string; initial:Band; since:string; review:boolean };

const weekdays = ["Пн","Вт","Ср","Чт","Пт","Сб","Вс"];
const issues: Record<string,string> = {
  stale: "Список изменился. Обновите тарифы и проверьте условия перед сохранением.",
  reset: "Клуб перезапущен. Загрузите текущие тарифы.",
  overlap: "В это время уже действует другой тариф. Измените корт, дни или часы.",
  invalid: "Проверьте даты, дни недели и цены. В период должен попадать выбранный день. При смене цены укажите новую сумму.",
  limit: "Уже назначено 32 тарифа. Завершите ненужный тариф перед добавлением.",
  denied: "Доступ изменился. Обновите тарифы, чтобы проверить свои права.",
};
const shortDate = new Intl.DateTimeFormat("ru-RU", { day: "numeric", month: "short", year: "numeric", timeZone: "UTC" });
const when = (date: string) => shortDate.format(new Date(date));
const hour = (value: number) => String(value).padStart(2,"0") + ":00";
const courtName = (court: number) => court ? "Корт " + court : "Все корты";
function earliest(plan: Plan) {
  const d = new Date(plan.today);
  if (!plan.policy.sameDay) d.setUTCDate(d.getUTCDate() + 1);
  return d.toISOString().slice(0,10);
}

function amount(values: FormData, name: string) {
  return Math.round(Number(String(values.get(name)).replace(",", ".")) * 100);
}

function Amounts({ court, coach }: { court: number; coach: number }) {
  return <>
    <label>Корт, ₽/час<input name="amount" inputMode="decimal" autoComplete="off" required
      pattern="[0-9]{1,7}([.,][0-9]{1,2})?" title="Рубли и до двух знаков копеек" defaultValue={court/100}/></label>
    <label>Доплата за тренера, ₽<input name="coach" inputMode="decimal" autoComplete="off" required
      pattern="[0-9]{1,7}([.,][0-9]{1,2})?" title="Рубли и до двух знаков копеек" defaultValue={coach/100}/></label>
  </>;
}

function AddRate({ plan, busy, save, warn }: {
  plan: Plan; busy: boolean; save: (write: Write) => void; warn: (text: string) => void;
}) {
  const first = earliest(plan);
  const [draft,setDraft] = useState<{from:string; through:string; defaults:Plan["defaults"]}>();
  const {from,through,defaults} = draft ?? {from:first,through:first,defaults:plan.defaults};
  const expired = !!from && from<first;
  const firstDate = useRef<HTMLInputElement>(null);
  const [start,setStart] = useState(9);
  const [end,setEnd] = useState(17);
  // Follow the club clock until the first input, including a court or weekday selection.
  // From then on a refresh must not silently move the rate or replace either amount.
  return <form className={s.editor} onChange={()=>setDraft(current=>current ?? {from,through,defaults})}
    onSubmit={event => {
      event.preventDefault();
      if (busy) return;
      if (expired) return firstDate.current?.focus();
      const values = new FormData(event.currentTarget);
      const days = values.getAll("day").map(Number);
      if (!days.length) return warn("Выберите хотя бы один день недели.");
      save({ action:"add", band:{ from, through, start, end, days, court:Number(values.get("court")),
        price:amount(values,"amount"), coach:amount(values,"coach") } });
    }}>
    <h2>Новый тариф</h2>
    {expired ? <p id="rate-start-warning" className={c.warning}>
      Дата начала в черновике больше недоступна. Выберите {when(first)} или более позднюю дату.
    </p> : <p>{plan.policy.sameDay ? "Можно начать сегодня со свободных часов." : "Первый доступный день — завтра."}</p>}
    <fieldset disabled={busy} className={s.inputs}>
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
      <label>Начало<select name="start" value={start} onChange={event => {
        const value = Number(event.target.value);
        setStart(value);
        if (value >= end) setEnd(value+1);
      }}>{Array.from({ length:12 },(_,i) => <option key={i} value={9+i}>{hour(9+i)}</option>)}</select></label>
      <label>Окончание<select name="end" value={end} onChange={event => setEnd(Number(event.target.value))}>
        {Array.from({ length:21-start },(_,i) => <option key={i} value={start+1+i}>{hour(start+1+i)}</option>)}
      </select></label>
      <Amounts key={defaults.day+"-"+defaults.coach} court={defaults.day} coach={defaults.coach}/>
    </fieldset>
    <button className={c.primary} aria-disabled={busy} type={expired ? "button" : "submit"}
      onClick={expired && !busy ? ()=>firstDate.current?.focus() : undefined}>Добавить тариф</button>
    <p>Уже созданные брони сохранят свою цену.</p>
  </form>;
}

function RateSummary({ band: b }: { band: Band }) {
  return <p>{courtName(b.court)} · {hour(b.start)}–{hour(b.end)} · {price(b.price)}/ч · тренер +{price(b.coach)}
    <br/>{when(b.from)}{b.from!==b.through && " — "+when(b.through)} · {" "}
    {b.days.length===7 ? "Каждый день" : b.days.map(n=>weekdays[n-1]).join(", ")}</p>;
}

function sameBand(a: Band, b: Band) {
  return a.court===b.court && a.from===b.from && a.through===b.through &&
    a.start===b.start && a.end===b.end && a.price===b.price && a.coach===b.coach &&
    a.days.length===b.days.length && a.days.every((day,i)=>day===b.days[i]);
}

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
  if (panel.review || changed) return {panel:{...panel,review:true},note:{
    text:"Условия тарифа изменились. Сверьте черновик перед сохранением.",error:true,review:true
  }};
  return {panel,note:normal};
}

function afterSave(previous: Plan | undefined, next: Plan, panel: Panel | undefined, action: Write["action"], saved: number) {
  const text = { policy:"Настройки сохранены",add:"Тариф добавлен",reprice:"Цена изменена",stop:"Тариф завершён" }[action]
    + " · версия " + saved;
  // Only the form that submitted its draft can consume it.
  if (panel?.kind==="edit" && (action==="add" || action==="policy")) {
    const fresh = afterRefresh(previous,next,panel);
    return {panel:fresh.panel,note:fresh.note.error ? {...fresh.note,text:text+". "+fresh.note.text} : {text}};
  }
  return {panel:undefined,note:{text}};
}

function Rates({ plan, busy, save, panel, show }: {
  plan: Plan; busy: boolean; save: (write: Write) => void;
  panel?: Panel; show: (panel?: Panel) => void;
}) {
  const stop = panel?.kind==="stop" ? panel.id : undefined;
  const edit = panel?.kind==="edit" ? panel : undefined;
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
            <button type="button" disabled={busy} aria-expanded={stop===id}
              onClick={()=>show(stop===id ? undefined : {kind:"stop",id})}>
              {stop===id ? "Оставить" : "Завершить"}
            </button>
          </div>}
        </div>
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
        {stop===id && <div className={s.confirm}>
          <p>С {when(b.from>earliest(plan) ? b.from : earliest(plan))} для этих часов вернутся базовые цены.
            Стоимость существующих броней сохранится.</p>
          <button type="button" className={c.cancel} disabled={busy} onClick={()=>save({ action:"stop",id })}>
            Подтвердить завершение
          </button>
        </div>}
      </li>)}</ul>}
  </section>;
}

function Feedback({busy,loaded,note,repeat}:{
  busy:boolean; loaded:boolean; note?:Note; repeat:(request?:Request)=>void;
}) {
  if (busy) return <p>{loaded ? "Проверяем тарифы…" : "Загружаем тарифы…"}</p>;
  if (!note) return null;
  return <div className={note.error ? c.warning : s.success}>
    {note.text}
    {note.review && <button type="button" onClick={()=>document.getElementById("review-rate")?.focus()}>
      К черновику
    </button>}
    {(note.retry || note.refresh) && <button type="button" onClick={()=>repeat(note.retry)}>
      {note.retry ? "Повторить" : "Обновить тарифы"}
    </button>}
  </div>;
}

export default function Tariffs() {
  const staff = useStaff();
  const [actor,setActor] = useState<Actor>(staff?.actor === "admin" ? "admin" : "owner");
  const [plan,setPlan] = useState<Plan>();
  const [busy,setBusy] = useState(true);
  const [note,setNote] = useState<Note>();
  const [panel,setPanel] = useState<Panel>();
  const [added,setAdded] = useState(0);
  const message = useRef<HTMLDivElement>(null);
  const sequence = useRef(0);

  function notify(value: Note) {
    setNote(value);
    requestAnimationFrame(()=>message.current?.focus());
  }

  async function send(request: Request, signal?: AbortSignal) {
    const id = ++sequence.current;
    // Keep keyboard focus on a persistent element when the retry button disappears.
    // Initial reads and role changes must not take focus from the user.
    const manualRead = request.action==="read" && !signal;
    if (manualRead) message.current?.focus();
    setBusy(true);
    setNote(undefined);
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
        if (!Object.hasOwn(issues,error)) throw new Error("unavailable");
        if (error==="denied" || error==="reset") {
          setPlan(undefined);
          setPanel(undefined);
        }
        notify({ text:issues[error], error:true, refresh:["denied","stale","reset"].includes(error) });
        return;
      }
      if (value.actor!==request.actor || !Array.isArray(value.rules) || (request.action!=="read" &&
        (value.run!==request.run || value.saved!==request.revision+1))) throw new Error("unavailable");
      if (manualRead) {
        // Announce completion without taking focus back if the user moved on.
        const fresh = afterRefresh(plan,value,panel);
        setPanel(fresh.panel);
        setNote(fresh.note);
      }
      setPlan(value);
      if (request.action!=="read") {
        const fresh = afterSave(plan,value,panel,request.action,value.saved);
        setPanel(fresh.panel);
        if (request.action==="add") setAdded(n=>n+1);
        notify(fresh.note);
      }
    } catch {
      if (sequence.current===id && !signal?.aborted) notify({ error:true,retry:request,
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
    void send({ ...write, actor, run:plan.run, revision:plan.revision, key:crypto.randomUUID() });
  }

  return <div className={c.club}>
    <a className={c.skip} href="#rates">К тарифам</a>
    {staff ? <StaffHeader user={staff}/> : <header className={c.top}>
      <div className={c.brand}><Wordmark/><span>Тестовый клуб</span></div>
      <label className={c.role}><span>Сменить роль</span>
        <select name="role" aria-label="Сменить роль" value={actor} disabled={busy || !!note?.retry}
          onChange={event=>{
            setPlan(undefined); setNote(undefined); setPanel(undefined); setBusy(true);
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
        <Feedback loaded={!!plan} busy={busy} note={note}
          repeat={request=>void send(request ?? {action:"read",actor})}/>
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
          warn={text=>notify({text,error:true})}/>}
        <div className={s.column}>
          <Rates plan={plan} busy={blocked} save={save} panel={panel} show={next=>{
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
          <details className={s.history}>
            <summary>История изменений</summary>
            {plan.revision>13 && <p>Показаны последние 12 изменений.</p>}
            {plan.history.length ? <ol>{plan.history.map(item=><li key={item.revision}>
              <b>№ {item.revision} · {item.author && item.author+" · "}{item.actor==="owner" ? "Владелец" : "Администратор"}</b>
              <time dateTime={item.at}>{when(item.at.slice(0,10))} · {item.at.slice(11,16)}</time>
              <p>{item.action==="add" ? "Добавлен тариф" : item.action==="reprice" ? "Цена изменена" : item.action==="stop" ? "Завершён тариф" :
                (item.adminEdit ? "Владелец и администратор" : "Только владелец") +
                (item.sameDay ? " · с сегодняшнего дня" : " · со следующего дня")}</p>
              {item.previous && <p>Было {price(item.previous.price)}/ч · тренер +{price(item.previous.coach)}</p>}
              {item.band && <RateSummary band={item.band}/>}
            </li>)}</ol> : <p>Изменений пока нет.</p>}
          </details>
        </div>
      </div>}
    </main>
  </div>;
}
