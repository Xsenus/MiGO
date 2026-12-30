"use client";

import { StaffHeader, useStaff } from "../staff/access";
import { clubFetch } from "../contract";

import { useEffect, useRef, useState } from "react";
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
type Note = { text: string; error?: boolean; refresh?: boolean; retry?: Request };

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
  const [from,setFrom] = useState(first);
  const [through,setThrough] = useState(first);
  const [start,setStart] = useState(9);
  const [end,setEnd] = useState(17);
  return <form className={s.editor} onSubmit={event => {
    event.preventDefault();
    if (busy) return;
    const values = new FormData(event.currentTarget);
    const days = values.getAll("day").map(Number);
    if (!days.length) return warn("Выберите хотя бы один день недели.");
    save({ action:"add", band:{ from, through, start, end, days, court:Number(values.get("court")),
      price:amount(values,"amount"), coach:amount(values,"coach") } });
  }}>
    <h2>Новый тариф</h2>
    <p>{plan.policy.sameDay ? "Можно начать сегодня со свободных часов." : "Первый доступный день — завтра."}</p>
    <fieldset disabled={busy} className={s.inputs}>
      <legend className={s.sr}>Условия тарифа</legend>
      <label className={s.wide}>Корт
        <select name="court">{[0,1,2,3].map(n => <option value={n} key={n}>{courtName(n)}</option>)}</select>
      </label>
      <label>С какой даты<input type="date" name="from" min={first} max={plan.last} required value={from}
        onChange={event => {
          const value = event.target.value;
          setFrom(value);
          if (value > through || through === from) setThrough(value);
        }}/></label>
      <label>По какую включительно<input type="date" name="through" min={from || first} max={plan.last} required
        value={through} onChange={event => setThrough(event.target.value)}/></label>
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
      <Amounts court={plan.defaults.day} coach={plan.defaults.coach}/>
    </fieldset>
    <button className={c.primary} aria-disabled={busy} type="submit">Добавить тариф</button>
    <p>Уже созданные брони сохранят свою цену.</p>
  </form>;
}

function RateSummary({ band: b }: { band: Band }) {
  return <p>{courtName(b.court)} · {hour(b.start)}–{hour(b.end)} · {price(b.price)}/ч · тренер +{price(b.coach)}
    <br/>{when(b.from)}{b.from!==b.through && " — "+when(b.through)} · {" "}
    {b.days.length===7 ? "Каждый день" : b.days.map(n=>weekdays[n-1]).join(", ")}</p>;
}

function Rates({ plan, busy, save }: { plan: Plan; busy: boolean; save: (write: Write) => void }) {
  const [stop,setStop] = useState<string>();
  const [edit,setEdit] = useState<string>();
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
            <button type="button" disabled={busy} aria-expanded={edit===id}
              onClick={()=>{ setStop(undefined); setEdit(edit===id ? undefined : id); }}>
              {edit===id ? "Отменить правку" : "Изменить цену"}
            </button>
            <button type="button" disabled={busy} aria-expanded={stop===id}
              onClick={()=>{ setEdit(undefined); setStop(stop===id ? undefined : id); }}>
              {stop===id ? "Оставить" : "Завершить"}
            </button>
          </div>}
        </div>
        {edit===id && <form className={s.edit} aria-label="Изменить цену" onSubmit={event=>{
          event.preventDefault();
          if (busy) return;
          const values = new FormData(event.currentTarget);
          save({ action:"reprice", id, band:{ ...b, from:String(values.get("since")),
            price:amount(values,"amount"), coach:amount(values,"coach") } });
        }}>
          <fieldset disabled={busy} className={s.inputs}>
            <legend className={s.sr}>Новые цены</legend>
            <label className={s.wide}>С какой даты изменить цену
              <input name="since" type="date" min={b.from>earliest(plan) ? b.from : earliest(plan)}
                max={b.through} defaultValue={b.from>earliest(plan) ? b.from : earliest(plan)} required/>
            </label>
            <Amounts court={b.price} coach={b.coach}/>
          </fieldset>
          <p>До выбранной даты действует прежняя цена. Суммы в созданных бронях сохранятся.</p>
          <button type="submit" className={c.primary} aria-disabled={busy}>Сохранить цену</button>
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

export default function Tariffs() {
  const staff = useStaff();
  const [actor,setActor] = useState<Actor>(staff?.actor === "admin" ? "admin" : "owner");
  const [plan,setPlan] = useState<Plan>();
  const [busy,setBusy] = useState(true);
  const [note,setNote] = useState<Note>();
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
        if (error==="denied" || error==="reset") setPlan(undefined);
        notify({ text:issues[error], error:true, refresh:["denied","stale","reset"].includes(error) });
        return;
      }
      if (value.actor!==request.actor || (request.action!=="read" &&
        (value.run!==request.run || value.saved!==request.revision+1))) throw new Error("unavailable");
      setPlan(value);
      if (manualRead) {
        // Announce completion without taking focus back if the user moved on.
        setNote({ text:value.rules.length ? "Тарифы загружены" : "Действуют только базовые цены" });
      }
      if (request.action!=="read") {
        if (request.action==="add") setAdded(n=>n+1);
        const text = { policy:"Настройки сохранены",add:"Тариф добавлен",reprice:"Цена изменена",stop:"Тариф завершён" }[request.action];
        notify({ text:text+" · версия "+value.saved });
      }
    } catch {
      if (sequence.current===id && !signal?.aborted) notify({ error:true,retry:request,
        text:request.action==="read" ? "Не удалось загрузить тарифы." :
          "Ответ не получен. Повторите запрос с тем же номером, чтобы проверить сохранение." });
    } finally {
      if (sequence.current===id && !signal?.aborted) setBusy(false);
    }
  }

  useEffect(()=>{
    const controller = new AbortController();
    void send({ action:"read",actor },controller.signal);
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
            setPlan(undefined); setNote(undefined); setBusy(true);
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
        {busy && <p>{plan ? "Проверяем тарифы…" : "Загружаем тарифы…"}</p>}
        {note && <div className={note.error ? c.warning : s.success}>
          {note.text}
          {(note.retry || note.refresh) && <button type="button" onClick={()=>void send(note.retry ?? {action:"read",actor})}>
            {note.retry ? "Повторить" : "Обновить тарифы"}
          </button>}
        </div>}
      </div>
      {plan && <div className={s.grid} data-rates-ready="">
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
          <Rates key={plan.revision} plan={plan} busy={blocked} save={save}/>
          {actor==="owner" ? <form className={s.policy} key={plan.revision+"policy"} onSubmit={event=>{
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
            "Доступен только просмотр. Добавлять и завершать тарифы может владелец клуба."}</p>}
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
