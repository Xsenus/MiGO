"use client";

import { useEffect, useRef, useState } from "react";
import { clubFetch } from "../contract";
import { roles, type Staff } from "./access";
import c from "../club.module.css";
import s from "./staff.module.css";

const methods = { code:"Личный код", Max:"MAX", Telegram:"Telegram", unknown:"Способ входа неизвестен" };
type Session = { reference:string; started:string; expires:string; method:keyof typeof methods };
type Page = { current:Session; others:Session[]; more:boolean };
type Props = { user:Staff; onDenied:()=>void };
const clock = new Intl.DateTimeFormat("ru-RU", {
  day:"numeric", month:"short", hour:"2-digit", minute:"2-digit", second:"2-digit", timeZone:"Asia/Novosibirsk",
});
const short = (item:Session)=>item.reference.slice(-8).toUpperCase();

function valid(item:Session) {
  return item && typeof item.reference==="string" &&
    /^[0-9a-f]{8}(-[0-9a-f]{4}){3}-[0-9a-f]{12}$/.test(item.reference) &&
    Object.hasOwn(methods,item.method) && Date.parse(item.started)<Date.parse(item.expires);
}

async function request(actor:Staff["actor"], body:object, signal:AbortSignal) {
  const response = await clubFetch("/club/staff/devices",{
    method:"POST", cache:"no-store", redirect:"error", headers:{"Content-Type":"application/json"},
    signal:AbortSignal.any([signal,AbortSignal.timeout(10000)]), body:JSON.stringify({ actor,...body }),
  });
  if (!response.ok) throw new Error(String(response.status));
  return response.json();
}

function Details({item,current=false}:{item:Session;current?:boolean}) {
  return <div className={s.details}>
    <strong>{current ? "Этот сеанс" : methods[item.method]} · <bdi>{short(item)}</bdi></strong>
    <span>{current && methods[item.method]+" · "}Вход <time dateTime={item.started}>{clock.format(Date.parse(item.started))}</time></span>
    <span>До <time dateTime={item.expires}>{clock.format(Date.parse(item.expires))}</time></span>
  </div>;
}

export function PersonalSessions({user,onOpen,onDenied}:Props & {onOpen:()=>void}) {
  const trigger = useRef<HTMLButtonElement>(null);
  const [open,setOpen] = useState(false);
  return <>
    <button ref={trigger} aria-haspopup="dialog" onClick={()=>{onOpen(); setOpen(true);}}>Мои сеансы</button>
    {open && <Sessions user={user} onDenied={onDenied} close={()=>{
      setOpen(false);
      trigger.current?.focus();
    }}/>}
  </>;
}

function Sessions({user,onDenied,close}:Props & {close:()=>void}) {
  const panel = useRef<HTMLDialogElement>(null);
  const title = useRef<HTMLHeadingElement>(null);
  const input = useRef<HTMLInputElement>(null);
  const restore = useRef<string | null>(null);
  const active = useRef<AbortController | null>(null);
  const [page,setPage] = useState<Page>();
  const [history,setHistory] = useState<string[]>([]);
  const [selected,select] = useState<Session>();
  const [uncertain,setUncertain] = useState(false);
  const [busy,setBusy] = useState(false);
  const [error,setError] = useState("");
  const [message,setMessage] = useState("");

  useEffect(()=>{
    const dialog = panel.current!;
    dialog.showModal();
    void list([]);
    return ()=>{ active.current?.abort(); active.current=null; dialog.close(); };
  },[]);

  useEffect(()=>{
    if (busy) return;
    if (restore.current) {
      const row = document.getElementById("end-"+restore.current);
      restore.current=null;
      if (row) { row.focus(); return; }
    }
    const target = selected && !uncertain ? input.current : title.current;
    if (target===title.current && panel.current) panel.current.scrollTop=0;
    target?.focus();
  },[selected,busy,uncertain]);

  function exit() {
    if (active.current && selected) return;
    if (selected && !uncertain) {
      restore.current=selected.reference;
      setError("");
      select(undefined);
    } else {
      panel.current?.close();
      close();
    }
  }

  async function list(cursors:string[], notice="") {
    if (active.current) return;
    const controller = active.current = new AbortController();
    setBusy(true);
    setError("");
    setMessage(notice);
    try {
      const result:Page = await request(user.actor,{action:"list",before:cursors.at(-1)},controller.signal);
      if (controller.signal.aborted) return;
      const {current,others,more} = result;
      if (!valid(current) || !Array.isArray(others) || others.length>8 || !others.every(valid) ||
          new Set([current,...others].map(item=>item.reference)).size!==others.length+1 ||
          typeof more!=="boolean" || (more && others.length!==8)) throw new Error("invalid");
      setHistory(cursors);
      setPage(result);
    } catch (e) {
      if (controller.signal.aborted) return;
      if (e instanceof Error && e.message==="403") return onDenied();
      setPage(undefined);
      setError("Список не загрузился. Повторите запрос.");
    } finally {
      if (!controller.signal.aborted) {active.current=null; setBusy(false);}
    }
  }

  async function endOrCheck() {
    if (active.current || !selected) return;
    const controller = active.current = new AbortController();
    const device = selected.reference;
    setBusy(true);
    setError("");
    try {
      const reading = request(user.actor,uncertain ? {action:"check",device}
        : {action:"end",device,code:input.current!.value.trim()},controller.signal);
      if (input.current) input.current.value="";
      const result = await reading;
      if (controller.signal.aborted) return;
      if (uncertain ? typeof result?.active!=="boolean" : result?.ended!==true) throw new Error("invalid");
      if (uncertain && result.active) {
        setUncertain(false);
        setError("Сеанс ещё активен. Чтобы завершить его, введите код заново.");
        return;
      }
    } catch (e) {
      if (controller.signal.aborted) return;
      const status = e instanceof Error ? e.message : "";
      if (status==="403") return onDenied();
      if (!uncertain && (status==="400" || status==="429")) {
        setError(status==="429" ? "Слишком много попыток. Подождите минуту и попробуйте снова."
          : "Код не подошёл. Введите свой личный код заново.");
        return;
      }
      if (status!=="409" || uncertain) {
        setUncertain(true);
        setError("Нет ответа от клуба. Проверьте, остался ли сеанс активным.");
        return;
      }
    } finally {
      if (!controller.signal.aborted) {active.current=null; setBusy(false);}
    }
    setUncertain(false);
    select(undefined);
    setPage(undefined);
    await list([],"Сеанс "+short(selected)+" больше не активен.");
  }

  return <dialog ref={panel} className={c.review+" "+s.sessions} aria-labelledby="sessions-title"
    onCancel={event=>{event.preventDefault();exit();}}>
    <div className={s.sessionTitle}>
      <h2 id="sessions-title" tabIndex={-1} ref={title}>{uncertain ? "Проверка сеанса" :
        selected ? "Завершить сеанс?" : "Мои сеансы"}</h2>
      {!selected && <button className={c.close} onClick={exit} aria-label="Закрыть">
        <svg width="20" height="20" viewBox="0 0 20 20" fill="none" aria-hidden="true">
          <path d="M5 5l10 10M15 5L5 15" stroke="currentColor" strokeWidth="2" strokeLinecap="round"/>
        </svg>
      </button>}
    </div>
    <p className={s.identity}>{roles[user.actor]} · {user.name}</p>
    {selected ? <form className={s.form} onSubmit={event=>{event.preventDefault();void endOrCheck();}}>
      <Details item={selected}/>
      {!uncertain && <>
        <small>Для этого входа потребуется новая авторизация. Текущий сеанс и другие роли сохранятся.</small>
        <label htmlFor="end-code">Личный код</label>
        <input ref={input} id="end-code" name="code" type="password" autoComplete="off" autoCapitalize="none"
          required spellCheck={false} readOnly={busy} maxLength={64} aria-describedby="end-notice"/>
      </>}
      <div id="end-notice" className={s.error} role="alert">{error}</div>
      <div className={s.policyActions}>
        <button type="button" disabled={busy} onClick={exit}>{uncertain ? "Закрыть" : "Отмена"}</button>
        <button type="submit" className={uncertain ? c.primary : c.danger} disabled={busy}>
          {uncertain ? busy ? "Проверяем…" : "Проверить сеанс" : busy ? "Завершаем…" : "Завершить сеанс"}
        </button>
      </div>
    </form> : <>
      <div role="status" className={s.result}>{message}{busy && " Загружаем сеансы…"}</div>
      {error && <p role="alert" className={s.error}>{error}</p>}
      {page && <>
        <div className={s.current}><Details item={page.current} current/></div>
        <h3>Другие сеансы этой роли</h3>
        {page.others.length ? <ul className={s.policySummary}>
          {page.others.map(item=><li key={item.reference}>
            <Details item={item}/>
            <button type="button" id={"end-"+item.reference} disabled={busy}
              aria-label={"Завершить сеанс "+short(item)} onClick={()=>{setMessage("");select(item);}}>Завершить сеанс</button>
          </li>)}
        </ul> : <p>{history.length ? "На этой странице больше нет сеансов." : "Других активных сеансов нет."}</p>}
        <small>Время клуба · Новосибирск (UTC+7)</small>
      </>}
      <div className={s.policyActions}>
        {page && history.length>0 && <button disabled={busy} onClick={()=>void list(history.slice(0,-1))}>Назад</button>}
        {page?.more && <button disabled={busy}
          onClick={()=>void list([...history,page.others.at(-1)!.reference])}>Дальше</button>}
        <button disabled={busy} onClick={()=>void list([])}>{error ? "Повторить" : "Обновить список"}</button>
      </div>
    </>}
  </dialog>;
}
