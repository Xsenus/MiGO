"use client";

import { useEffect, useLayoutEffect, useRef, useState } from "react";
import { clubFetch } from "../contract";
import { ClientRequest } from "./client-request";
import { roles, type Staff } from "./access";
import c from "../club.module.css";
import s from "./staff.module.css";

const services = { Max:"MAX", Telegram:"Telegram" };
type Channel = {provider:keyof typeof services; version:string};
type Rule = {allowed:boolean; revision:number};
type Review = {independent?:true; request:string; expires:string; members:{name:string; role:Staff["actor"]; enabled:boolean}[]};
type Props = {user:Staff; onDenied:()=>void; onBusy:(active:boolean)=>void; onDone:(code:string)=>void};
const id = /^[\da-f]{8}(-[\da-f]{4}){3}-[\da-f]{12}$/;
const time = new Intl.DateTimeFormat("ru-RU",{
  hour:"2-digit",minute:"2-digit",second:"2-digit",timeZone:"Asia/Novosibirsk",
});

async function send(user:Staff,body:object,signal:AbortSignal,links=false) {
  const response = await clubFetch("/club/staff/"+(links?"links":"recovery"),{
    method:"POST", cache:"no-store", redirect:"error", headers:{"Content-Type":"application/json"},
    signal:AbortSignal.any([signal,AbortSignal.timeout(10000)]),body:JSON.stringify({actor:user.actor,...body}),
  });
  if (!response.ok) throw new Error(String(response.status));
  return response.json();
}

function valid(rule:Rule) {
  return typeof rule.allowed==="boolean" && Number.isSafeInteger(rule.revision) && rule.revision>0;
}

export function Recovery(props:Props) {
  const [open,setOpen] = useState(false);
  const trigger = useRef<HTMLButtonElement>(null);
  const restore = useRef(false);
  // Return focus after unmount. An immediate Enter must open a new panel,
  // even when cancelling the previous request needed a server round trip.
  useEffect(()=>{
    if (!open && restore.current) {
      restore.current=false;
      trigger.current?.focus();
    }
  },[open]);
  return <>
    <button ref={trigger} aria-haspopup="dialog" onClick={()=>setOpen(true)}>
      {props.user.actor==="owner" ? "Восстановление кода" : "Восстановить код"}
    </button>
    {open && <RecoveryPanel {...props} close={()=>{restore.current=true;setOpen(false);}}/>}
  </>;
}

function RecoveryPanel({user,onDenied,onBusy,onDone,close}:Props & {close:()=>void}) {
  const owner=user.actor==="owner";
  const panel=useRef<HTMLDialogElement>(null);
  const heading=useRef<HTMLHeadingElement>(null);
  const input=useRef<HTMLInputElement>(null);
  const active=useRef<AbortController | null>(null);
  const [busy,setBusy]=useState(true);
  const [error,setError]=useState("");
  const [rule,setRule]=useState<Rule>();
  const [channels,setChannels]=useState<Channel[]>([]);
  const [review,setReview]=useState<Review & Channel>();
  const [approval,setApproval]=useState<"waiting" | "pending" | "approved">("waiting");
  const feedback=useRef<HTMLParagraphElement>(null);
  const [saved,setSaved]=useState(false);
  const [editing,setEditing]=useState(false);

  useEffect(()=>{
    const dialog=panel.current!;
    dialog.showModal();
    void run("policy");
    return ()=>{active.current?.abort();active.current=null;dialog.close();};
  },[]);
  // Focus the new step before its actions can receive keyboard input.
  useLayoutEffect(()=>{
    if (busy) return;
    if (feedback.current) {
      feedback.current.focus();
      return;
    }
    if (panel.current) panel.current.scrollTop=0;
    (input.current ?? heading.current)?.focus();
  },[busy,editing]);

  function exit() {
    if (busy) return;
    if (review) void run("cancel",review);
    else if (editing) {setEditing(false);setError("");}
    else close();
  }

  async function run(action:"policy"|"save"|"preview"|"simulate"|"cancel"|"check"|"confirm",channel?:Channel) {
    if (active.current) return;
    const controller=new AbortController();
    const {signal}=controller;
    active.current=controller;
    setBusy(true);
    setError("");
    setSaved(false);
    const issuing=action==="simulate" || action==="confirm";
    if (issuing) onBusy(true);
    try {
      const result=await send(user,{action,provider:channel?.provider,version:channel?.version,
        ...(action==="save" && {allowed:!rule?.allowed,revision:rule?.revision,code:input.current?.value.trim()}),
        ...(issuing && {confirmed:true,request:review?.request}),
        ...((action==="cancel" || action==="check") && {request:review?.request})},signal);
      if (signal.aborted) return;
      if (action==="check") {
        if (typeof result.approved!=="boolean") throw new Error("invalid");
        setApproval(result.approved ? "approved" : "pending");
        return;
      }
      if (issuing) {
        if (action==="confirm" && result.pending===true) {
          setApproval("pending");
          return;
        }
        if (typeof result.code!=="string" || !/^[a-f0-9]{24}$/.test(result.code)) throw new Error("invalid");
        onDone(result.code);
        return;
      }
      if (action==="cancel") {close();return;}
      if (action==="preview") {
        const data:Review=result;
        if (!channel || (data.independent!==undefined && data.independent!==true) || !id.test(data.request) || !Number.isFinite(Date.parse(data.expires)) ||
          !Array.isArray(data.members) || !data.members.length || data.members.length>3 ||
          data.members.some(m=>!Object.hasOwn(roles,m.role) || m.role==="owner" ||
            typeof m.name!=="string" || !m.name || typeof m.enabled!=="boolean") ||
          !data.members.some(m=>m.role===user.actor && m.name===user.name && m.enabled)) throw new Error("invalid");
        setApproval("waiting");
        setReview({...data,provider:channel.provider,version:channel.version});
        return;
      }
      if (!valid(result)) throw new Error("invalid");
      if (action==="save") {
        if (result.allowed===rule?.allowed || result.revision!==rule!.revision+1) throw new Error("409");
        setSaved(true);
        setEditing(false);
      } else if (result.allowed && !owner) {
        const {channels:items}=await send(user,{action:"status"},signal,true);
        if (signal.aborted) return;
        if (!Array.isArray(items) || items.length!==2 ||
            items.some((v,i)=>v.provider!==(i?"Telegram":"Max") || typeof v.confirmed!=="boolean" ||
              v.confirmed && !id.test(v.version))) throw new Error("invalid");
        setChannels(items.filter(v=>v.confirmed));
      }
      setRule(result);
    } catch (e) {
      if (signal.aborted) return;
      const status=e instanceof Error ? e.message : "";
      if (issuing && !["400","403","409","429"].includes(status)) {
        onDone("");
        return;
      }
      if (status==="403") return onDenied();
      if (action==="check" && !["400","409"].includes(status)) {
        setApproval("waiting");
        setError("Не удалось проверить подтверждение. Повторите проверку, пока запрос действует.");
        return;
      }
      if (action==="save" && (status==="400" || status==="429")) {
        if (input.current) input.current.value="";
        setError(status==="400" ? "Код не подошёл. Введите код владельца ещё раз." :
          "Слишком много попыток. Попробуйте через минуту.");
        return;
      }
      setEditing(false);
      setRule(undefined);
      setReview(undefined);
      setChannels([]);
      setError(status==="409" ? "Запрос истёк или данные изменились. Проверьте условия заново." :
        "Нет ответа от клуба. Проверьте текущее правило.");
    } finally {
      if (!signal.aborted) {
        active.current=null;
        setBusy(false);
        if (issuing) onBusy(false);
      }
    }
  }

  return <dialog ref={panel} className={c.review+" "+s.reissue+" "+s.recovery} aria-labelledby="recover-title"
    onCancel={e=>{e.preventDefault();exit();}}>
    <h2 id="recover-title" ref={heading} tabIndex={-1}>{review ? "Заменить личный код?" : "Восстановление кода"}</h2>
    <p>{roles[user.actor]} · {user.name}</p>
    {busy && <p role="status">{review ? "Проверяем запрос…" : "Проверяем данные…"}</p>}
    {error && !review && <p className={s.error} id="recover-error" role="alert">{error}</p>}
    {saved && <p className={s.result} role="status">Правило клуба сохранено.</p>}
    {review ? <>
      <div className={s.summary}>{review.members.map(m=><p key={m.role}>
        <b>{roles[m.role]}</b>{m.name!==user.name && " · "+m.name}{!m.enabled && " · доступ приостановлен"}
      </p>)}</div>
      <p>Старый код перестанет действовать. Все сеансы этих ролей завершатся, включая этот. Занятия и график сохранятся.</p>
      <p>Тестовое подтверждение через {services[review.provider]} до {time.format(Date.parse(review.expires))} по Новосибирску.</p>
      {review.independent && !busy && (error ?
        <p ref={feedback} tabIndex={-1} className={s.error} role="alert">{error}</p> :
        approval==="waiting" ? <p>Подтвердите запрос в отдельном тестовом клиенте {services[review.provider]}. Затем проверьте его здесь.</p> :
        <p ref={feedback} tabIndex={-1} className={s.result} role="status">{approval==="approved"
          ? "Подтверждение получено. Теперь можно заменить код."
          : "Подтверждения пока нет. Код не изменился."}</p>)}
      <div className={s.policyActions}>
        <button disabled={busy} onClick={exit}>Отмена</button>
        {!review.independent ?
          <button disabled={busy} className={c.danger} onClick={()=>void run("simulate",review)}>
            Подтвердить в {services[review.provider]}
          </button> : approval==="approved" ?
          <button disabled={busy} className={c.danger} onClick={()=>void run("confirm",review)}>Заменить код</button> :
          <button disabled={busy} className={c.primary} onClick={()=>void run("check",review)}>Проверить подтверждение</button>}
      </div>
      {review.independent && approval!=="approved" &&
        <ClientRequest key={review.request} request={review.request} service={services[review.provider]}/>}
    </> : !rule ? !busy && <div className={s.policyActions}>
      <button onClick={exit}>Закрыть</button><button onClick={()=>void run("policy")}>Проверить правило</button>
    </div> : owner && editing ? <form className={s.form} onSubmit={e=>{e.preventDefault();void run("save");}}>
      <p>{rule.allowed ? "Текущие запросы сотрудников перестанут действовать. Вы сможете перевыпускать коды лично."
        : "Сотрудники смогут заменить код через ранее подтверждённый MAX или Telegram. Для профилей владельцев этот способ закрыт."}</p>
      <label htmlFor="recover-code">Ваш личный код владельца</label>
      <input id="recover-code" ref={input} type="password" autoComplete="off" autoCapitalize="none" maxLength={64}
        required readOnly={busy} aria-describedby={error?"recover-error":undefined}/>
      <div className={s.policyActions}>
        <button type="button" disabled={busy} onClick={exit}>Отмена</button>
        <button disabled={busy} className={c.primary}>{rule.allowed ? "Отключить" : "Разрешить"}</button>
      </div>
    </form> : <>
      <p>Владелец может выдать новый код после личной проверки сотрудника.</p>
      {owner ? <p>{rule.allowed ? "Сотрудникам также доступно восстановление через подтверждённый мессенджер."
        : "Сейчас код выдаёт только владелец."}</p> : rule.allowed && <p>{channels.length ?
          "Выберите подтверждённый профиль. В тестовом клубе сообщение не отправляется." :
          "У этой роли нет подтверждённого профиля. Обратитесь к владельцу клуба."}</p>}
      <div className={s.policyActions}>
        <button disabled={busy} onClick={exit}>Закрыть</button>
        {owner ? <button className={c.primary} onClick={()=>{setSaved(false);setEditing(true);}}>
          {rule.allowed ? "Отключить восстановление" : "Разрешить через мессенджер"}</button> :
          channels.map(item=><button key={item.provider} disabled={busy} onClick={()=>void run("preview",item)}>
            Через {services[item.provider]}</button>)}
      </div>
    </>}
  </dialog>;
}

// Outside the authenticated tree. No staff dashboard remains after self-revocation.
export function RecoveryResult({code,close}:{code:string;close:()=>void}) {
  const panel=useRef<HTMLDialogElement>(null);
  const title=useRef<HTMLHeadingElement>(null);
  const [shown,show]=useState(false);
  const [discard,ask]=useState(false);
  function finish() {
    show(false);
    if (!code) close();
    else ask(!discard);
  }
  useEffect(()=>{
    const dialog=panel.current!;
    dialog.showModal();
    const hide=()=>show(false);
    document.addEventListener("visibilitychange",hide);
    window.addEventListener("pagehide",hide);
    return ()=>{
      dialog.close();
      document.removeEventListener("visibilitychange",hide);
      window.removeEventListener("pagehide",hide);
    };
  },[]);
  useEffect(()=>{title.current?.focus();},[discard]);
  return <div className={c.club}>
    <dialog ref={panel} aria-labelledby="recovered-title" className={c.review+" "+s.reissue+" "+s.recovery}
      onCancel={e=>{e.preventDefault();finish();}}>
      <h2 id="recovered-title" tabIndex={-1} ref={title}>{!code ? "Ответ не получен" :
        discard ? "Закрыть и скрыть код?" : "Личный код заменён"}</h2>
      {!code ? <>
        <p>Код мог измениться. Проверьте прежний вход. Если он больше не работает, обратитесь к владельцу клуба.</p>
        <button onClick={close}>Ко входу</button>
      </> : discard ? <>
        <p>Посмотреть код повторно не получится. Если вы ещё не сохранили его, вернитесь к выдаче.</p>
        <div className={s.policyActions}>
          <button onClick={finish}>Вернуться к выдаче</button>
          <button className={c.primary} onClick={close}>Закрыть и скрыть</button>
        </div>
      </> : <>
        <p>Все прежние сеансы завершены. Сохраните новый код до закрытия окна.</p>
        {shown && <p className={s.credential} translate="no" dir="ltr">{code}</p>}
        <div className={s.policyActions}>
          <button aria-pressed={shown} onClick={()=>show(!shown)}>{shown?"Скрыть код":"Показать код"}</button>
          <button onClick={finish}>Ко входу</button>
        </div>
      </>}
    </dialog>
  </div>;
}
