"use client";

import { useEffect, useLayoutEffect, useRef, useState } from "react";
import { clock } from "../club-schedule";
import { clubFetch, staffView } from "../contract";
import { roles, type Staff } from "./access";
import c from "../club.module.css";
import s from "./staff.module.css";
import h from "./history.module.css";

type Member = {person:number; role:Staff["actor"]; name:string};
type Props = {user:Staff; member?:Member; disabled?:boolean};
type Options = {run:string; revision:number; personal:boolean; adminShifts:boolean; coaches:Pick<Member,"person"|"name">[]};
type EventRow = {revision:number; at:string; author:number|null} &
  ({enabled:boolean} | {previous:number[]; hours:number[]});
type Page = {run:string; revision:number; history:{entries:EventRow[]; more:boolean}};
type Choice = {label:string; action:"access"|"hours"; role?:Staff["actor"]; person?:number};
const weekdays = ["Понедельник","Вторник","Среда","Четверг","Пятница","Суббота","Воскресенье"];
const time = new Intl.DateTimeFormat("ru-RU",{day:"numeric",month:"long",year:"numeric",hour:"2-digit",
  minute:"2-digit",timeZone:"Asia/Novosibirsk"});
const range = (hours:number[],i:number) => hours[i] ? clock(hours[i])+"–"+clock(hours[i+1]) : "Выходной";

async function request<T>(user:Staff, body:object, signal:AbortSignal):Promise<T> {
  if (staffView()!==user.view) throw new Error("denied");
  const response = await clubFetch("/club/staff/history",{
    method:"POST", headers:{"Content-Type":"application/json"}, redirect:"error", cache:"no-store",
    signal:AbortSignal.any([signal,AbortSignal.timeout(10000)]),
    body:JSON.stringify({actor:user.actor,...body}),
  });
  const result = await response.json();
  if (response.status===403 || staffView()!==user.view) throw new Error("denied");
  if (!response.ok) throw new Error(result.error);
  return result;
}

function choices(user:Staff, options:Options, member?:Member) {
  const values:Choice[] = [];
  if (member || options.personal) {
    const target = member ? {person:member.person,role:member.role} : {};
    values.push({label:"Доступ к роли", action:"access", ...target});
    if ((member?.role ?? user.actor)==="coach") values.push({label:"Рабочий график",action:"hours",...target});
  }
  if (user.actor==="admin" && options.adminShifts) {
    for (const coach of options.coaches)
      values.push({label:"График · "+coach.name+" · № "+coach.person,action:"hours",person:coach.person,role:"coach"});
  }
  return values;
}

function Event({row}:{row:EventRow}) {
  return <>
    <p className={h.when}><time dateTime={row.at}>{time.format(new Date(row.at))}</time> · Версия {row.revision}
      {row.author!==null && <> · Владелец № {row.author}</>}</p>
    {"enabled" in row ? <strong>{row.enabled ? "Доступ восстановлен" : "Доступ приостановлен"}</strong> :
      <dl className={h.diff}>{weekdays.map((day,index)=>{
        const i = index*2;
        const before = range(row.previous,i), after = range(row.hours,i);
        return before===after ? null : <div key={day}>
          <dt>{day}</dt><dd><span>{before}</span> → <b>{after}</b></dd>
        </div>;
      })}</dl>}
  </>;
}

export function HistoryButton({user,member,disabled}:Props) {
  const owner=user.actor==="owner";
  const [available,setAvailable]=useState(owner);
  const [open,setOpen]=useState(false);
  const trigger=useRef<HTMLButtonElement>(null);
  useEffect(()=>{
    if (owner || open) return;
    let pending:AbortController|undefined;
    function refresh() {
      if (document.hidden) return;
      pending?.abort();
      const controller=pending=new AbortController();
      void request<Options>(user,{action:"options"},controller.signal).then(result=>{
        if (controller.signal.aborted) return;
        const show=result.personal || result.adminShifts;
        if (!show && trigger.current===document.activeElement) document.getElementById("staff-sections")?.focus();
        setAvailable(show);
      }).catch(()=>{if (!controller.signal.aborted) setAvailable(false);});
    }
    refresh();
    document.addEventListener("visibilitychange",refresh);
    const timer=window.setInterval(refresh,30000);
    return ()=>{
      pending?.abort();
      document.removeEventListener("visibilitychange",refresh);
      window.clearInterval(timer);
    };
  },[user,owner,open]);
  if (!available) return null;
  const title=member ? "История" : owner ? "Доступ к истории" : "История изменений";
  return <>
    <button ref={trigger} type="button" className={member ? s.edit : s.change} disabled={disabled}
      aria-haspopup="dialog" aria-label={member ? "История · "+member.name+" · "+roles[member.role] : undefined}
      onClick={()=>setOpen(true)}>{title}</button>
    {open && <HistoryDialog user={user} member={member} close={()=>{
      setOpen(false);
      trigger.current?.focus();
    }}/>}
  </>;
}

function HistoryDialog({user,member,close}:Props & {close:()=>void}) {
  const settings=!member && user.actor==="owner";
  const [policy,setPolicy]=useState<Options>();
  const [personal,setPersonal]=useState(false);
  const [admin,setAdmin]=useState(false);
  const [selection,select]=useState(0);
  const [entries,setEntries]=useState<EventRow[]>([]);
  const [more,setMore]=useState(false);
  const [pending,setPending]=useState<"read"|"save">("read");
  const [busy,setBusy]=useState(true);
  const [message,say]=useState<{text:string; error?:boolean}>();
  const [start,setStart]=useState(-1);
  const dialog=useRef<HTMLDialogElement>(null);
  const notice=useRef<HTMLParagraphElement>(null);
  const heading=useRef<HTMLHeadingElement>(null);
  const first=useRef<HTMLElement>(null);
  const controller=useRef<AbortController|null>(null);
  const scope=policy && !settings ? choices(user,policy,member) : [];
  const saving=busy && pending==="save";
  const changed=policy && (personal!==policy.personal || admin!==policy.adminShifts);

  function dismiss() {
    if (saving) return;
    controller.current?.abort();
    dialog.current?.close();
    close();
  }

  async function load(mode:"open"|"save"|"read"|"more",index=selection) {
    controller.current?.abort();
    const next=controller.current=new AbortController();
    const signal=next.signal;
    setBusy(true);
    setPending(mode==="save" ? "save" : "read");
    say(undefined);
    setStart(-1);
    select(index);
    if (mode!=="more") { setEntries([]); setMore(false); }
    try {
      let current=policy;
      if (mode==="open" || mode==="save") {
        current=await request<Options>(user,mode==="save" ?
          {action:"save",revision:policy!.revision,run:policy!.run,personal,adminShifts:admin} : {action:"options"},signal);
        if (signal.aborted) return;
        setPolicy(current);
        setPersonal(current.personal);
        setAdmin(current.adminShifts);
      }
      if (settings) {
        if (mode==="save") say({text:"Настройки истории сохранены."});
        else if (message?.error) say({text:"Настройки загружены. Проверьте разрешения."});
        return;
      }
      const choice=current && choices(user,current,member)[index];
      if (!current || !choice) throw new Error("denied");
      const {action,role,person}=choice;
      const before=mode==="more" ? entries.at(-1)?.revision : undefined;
      const data=await request<Page>(user,{action,role,person,run:current.run,revision:current.revision,before},signal);
      if (signal.aborted) return;
      if (data.run!==current.run || data.revision!==current.revision) throw new Error("stale");
      const page=data.history;
      // A continuation was promised by an extra row in this same immutable log.
      // An empty first page is valid. An empty continuation must keep the cursor for retry.
      if (!Array.isArray(page?.entries) || typeof page.more!=="boolean" ||
          page.entries.length>12 || (page.more && page.entries.length!==12) ||
          (mode==="more" && page.entries.length===0)
          || page.entries.some((row,i)=>!Number.isSafeInteger(row.revision) || row.revision<=1 ||
              row.revision>=(i===0 ? before ?? Infinity : page.entries[i-1].revision) ||
              !Number.isFinite(Date.parse(row.at)) ||
              (action==="access" ? !("enabled" in row) : !("hours" in row) || row.previous.length!==14 || row.hours.length!==14)))
        throw new Error("unavailable");
      setEntries(mode==="more" ? [...entries,...page.entries] : page.entries);
      setMore(page.more);
      if (mode==="more" || message?.error) setStart(mode==="more" ? entries.length : 0);
    } catch (error) {
      if (signal.aborted) return;
      const code=error instanceof Error ? error.message : "";
      if (mode==="save" || code==="denied" || code==="reset" || code==="stale" || code==="upgrade_required") {
        setPolicy(undefined);
        setEntries([]);
        setMore(false);
      }
      say({error:true,text:code==="denied" ? "Доступ изменился. Проверьте свою роль." :
        code==="upgrade_required" ? "Для истории нужно обновить копию учебного клуба." :
        code==="stale" || code==="reset" ? "Настройки изменились. Загрузите их заново." :
        mode==="save" ? "Ответ не получен. Загрузите настройки и проверьте, что сохранилось." :
        "Не удалось загрузить историю. Повторите запрос."});
    } finally { if (!signal.aborted) setBusy(false); }
  }

  useLayoutEffect(()=>{
    const modal=dialog.current!;
    modal.showModal();
    heading.current?.focus();
    return ()=>{controller.current?.abort();modal.close();};
  },[]);
  useEffect(()=>{
    void load("open",0);
    return ()=>controller.current?.abort();
  },[]);
  // The staff session can remain valid when the owner changes history permissions.
  // Never reuse an earlier page under a new policy or after leaving the tab.
  useEffect(()=>{
    if (user.actor==="owner") return;
    const check=new AbortController();
    function hide() {
      if (check.signal.aborted) return;
      check.abort();
      controller.current?.abort();
      setEntries([]);
      setPolicy(undefined);
      setMore(false);
      setBusy(false);
      say({error:true,text:"Проверьте доступ и загрузите историю заново."});
    }
    function verify() {
      if (document.hidden) return hide();
      if (!policy) return;
      void request<Options>(user,{action:"options"},check.signal).then(result=>{
        if (result.revision!==policy?.revision || result.run!==policy?.run) hide();
      }).catch(hide);
    }
    if (document.hidden) hide();
    document.addEventListener("visibilitychange",verify);
    const timer=window.setInterval(verify,30000);
    return ()=>{
      check.abort();
      window.clearInterval(timer);
      document.removeEventListener("visibilitychange",verify);
    };
  },[policy,user]);
  useLayoutEffect(()=>{
    if (busy) return;
    if (message) notice.current?.focus();
    else if (start>=0) (first.current ?? heading.current)?.focus();
  },[message,busy,start]);

  return <dialog ref={dialog} className={c.review+" "+h.dialog} aria-labelledby="history-heading"
    onCancel={event=>{event.preventDefault();dismiss();}}>
    <div className={c.line}>
      <h2 id="history-heading" ref={heading} tabIndex={-1}>{settings ? "Доступ к истории" : "История изменений"}</h2>
      <button className={c.close} aria-label="Закрыть" disabled={saving} onClick={dismiss}>×</button>
    </div>
    {settings ? policy && <>
      <p>Владелец видит изменения доступа и графиков. Дополнительные разрешения действуют для всего клуба.</p>
      <div className={h.permissions}>
        <label><input type="checkbox" checked={personal} disabled={busy}
          onChange={event=>{say(undefined);setPersonal(event.target.checked);}}/>
          <b>Сотрудники видят свою историю</b>
          <span>Доступ к текущей роли. Тренеры также видят изменения своего графика.</span></label>
        <label><input type="checkbox" checked={admin} disabled={busy}
          onChange={event=>{say(undefined);setAdmin(event.target.checked);}}/>
          <b>Администраторы видят изменения графиков тренеров</b>
          <span>Только изменения рабочих часов. История доступа тренеров остаётся закрытой.</span></label>
      </div>
    </> : <>
      <p><b>{member?.name ?? user.name}</b> · {roles[member?.role ?? user.actor]}</p>
      {scope.length>1 && <label className={h.choose}>Что показать
        <select value={selection} onChange={event=>void load("read",Number(event.target.value))}>
          {scope.map((option,i)=><option value={i} key={i}>{option.label}</option>)}
        </select></label>}
      {scope.length>0 && <p className={h.subject}>{scope[selection]?.label} · Время Новосибирска</p>}
      {!message && !busy && entries.length===0 && <p role="status">Изменений пока нет.</p>}
      {entries.map((row,i)=><article className={h.event} key={row.revision} ref={i===start ? first : undefined}
        tabIndex={-1}><Event row={row}/></article>)}
    </>}
    {busy && <p role="status">{saving ? "Сохраняем настройки…" : "Загружаем…"}</p>}
    {message && <p ref={notice} tabIndex={-1} role={message.error ? "alert" : "status"}
      className={message.error ? c.warning : c.success}>{message.text}</p>}
    {message?.error ? <button onClick={()=>void load(!policy ? "open" : entries.length ? "more" : "read",
      policy ? selection : 0)}>Повторить загрузку</button> :
      settings ? policy && <button className={c.primary} disabled={busy || !changed}
        onClick={()=>void load("save")}>Сохранить настройки</button> :
        more && <button disabled={busy} onClick={()=>void load("more")}>Показать ещё</button>}
  </dialog>;
}
