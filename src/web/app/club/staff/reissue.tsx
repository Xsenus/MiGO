"use client";

import { useEffect, useLayoutEffect, useRef, useState } from "react";
import { clubFetch } from "../contract";
import { roles, type Staff } from "./access";
import c from "../club.module.css";
import s from "./staff.module.css";

type Member = { person:number; role:Staff["actor"]; name:string };
type Review = { members:(Member & {enabled:boolean})[]; version:string };

function valid(review:Review,chosen:Member) {
  return typeof review.version==="string" && /^[a-f0-9-]{36}$/.test(review.version) &&
    Array.isArray(review.members) && review.members.length>=1 && review.members.length<=4 &&
    review.members.every(r=>Object.hasOwn(roles,r.role) && Number.isSafeInteger(r.person) &&
      typeof r.enabled==="boolean" && typeof r.name==="string" && r.name.length>0) &&
    review.members.some(r=>r.person===chosen.person && r.role===chosen.role && r.name===chosen.name && r.enabled);
}

export function Reissue({member,close,onDenied}:{
  member:Member & {revision:number}; close:()=>void; onDenied:()=>void;
}) {
  const panel = useRef<HTMLDialogElement>(null);
  const title = useRef<HTMLHeadingElement>(null);
  const own = useRef<HTMLInputElement>(null);
  const confirmed = useRef<HTMLInputElement>(null);
  const running = useRef<AbortController | null>(null);
  const secret = useRef("");
  const [review,setReview] = useState<Review>();
  const [mode,setMode] = useState<"review"|"check"|"stale"|"issued"|"discard">("review");
  const [busy,setBusy] = useState(true);
  const [error,setError] = useState("");
  const [shown,show] = useState(false);
  const [wrong,setWrong] = useState(false);
  const done = mode==="issued" || mode==="discard";

  useEffect(()=>{
    const dialog = panel.current!;
    dialog.showModal();
    void send(false);
    const hide = ()=>{ if (document.hidden) show(false); };
    document.addEventListener("visibilitychange",hide);
    window.addEventListener("pagehide",hide);
    return ()=>{
      running.current?.abort();
      running.current=null;
      secret.current="";
      document.removeEventListener("visibilitychange",hide);
      window.removeEventListener("pagehide",hide);
      dialog.close();
    };
  },[]);

  // Set initial focus before the controls are available for keyboard input.
  useLayoutEffect(()=>{
    if (busy) return;
    if (wrong && own.current) own.current.focus();
    else {
      if (panel.current) panel.current.scrollTop=0;
      title.current?.focus();
    }
  },[mode,busy,wrong]);

  function finish() {
    secret.current="";
    panel.current?.close();
    close();
  }

  function exit() {
    if (running.current && review) return;
    show(false);
    if (mode==="issued") setMode("discard");
    else if (mode==="discard") setMode("issued");
    else finish();
  }

  async function send(issue:boolean) {
    if (running.current || (issue && (!review || mode!=="review" || !confirmed.current?.checked))) return;
    const controller = running.current = new AbortController();
    setBusy(true);
    setWrong(false);
    setError("");
    try {
      const reading = clubFetch("/club/staff/reissue",{
        method:"POST", cache:"no-store", redirect:"error", headers:{"Content-Type":"application/json"},
        signal:AbortSignal.any([controller.signal,AbortSignal.timeout(10000)]),
        body:JSON.stringify({person:member.person,role:member.role,revision:member.revision,...(issue
          ? {action:"issue",version:review!.version,verified:true,code:own.current!.value.trim()} : {action:"preview"})}),
      });
      if (own.current) own.current.value="";
      const response = await reading;
      if (!response.ok) throw new Error(String(response.status));
      const data = await response.json();
      if (controller.signal.aborted) return;
      if (issue) {
        if (typeof data?.code!=="string" || !/^[a-f0-9]{24}$/.test(data.code)) throw new Error("invalid");
        secret.current=data.code;
        setMode("issued");
      } else {
        if (!valid(data,member)) throw new Error("invalid");
        if (mode==="check") {
          setError(review?.version===data.version
            ? "Код не изменился. Для повторной попытки подтвердите проверку сотрудника заново."
            : "Данные изменились. Получить ранее выданный код повторно нельзя. Для нового кода снова проверьте сотрудника.");
        }
        setReview(data);
        setMode("review");
      }
    } catch (e) {
      if (controller.signal.aborted) return;
      const status = e instanceof Error ? e.message : "";
      if (status==="403") return onDenied();
      if (status==="409") {
        setMode("stale");
        setError("Состав ролей или код изменился, либо для этой записи перевыпуск недоступен. Закройте окно и проверьте список сотрудников.");
      } else if (issue && (status==="400" || status==="429")) {
        setWrong(true);
        setError(status==="429" ? "Слишком много попыток. Подождите минуту и попробуйте снова."
          : "Код владельца не подошёл. Введите его заново.");
      } else if (issue || mode==="check") {
        setMode("check");
        setError("Ответ не получен. Проверьте состояние кода перед новой попыткой.");
      } else setError("Список ролей не загрузился. Повторите запрос.");
    } finally {
      if (!controller.signal.aborted) { running.current=null; setBusy(false); }
    }
  }

  return <dialog ref={panel} className={c.review+" "+s.reissue} aria-labelledby="reissue-title"
    onCancel={event=>{event.preventDefault();exit();}}>
    <h2 id="reissue-title" ref={title} tabIndex={-1}>{mode==="discard" ? "Закрыть и скрыть код?" :
      done ? "Код перевыпущен" : mode==="check" ? "Проверка результата" : "Перевыпуск личного кода"}</h2>
    <p>{member.name}{(!review || mode!=="review") && " · "+roles[member.role]}</p>
    {mode==="discard" ? <>
      <p>Посмотреть этот код ещё раз не получится. Если вы его не сохранили, вернитесь к выдаче.</p>
      <div className={s.policyActions}>
        <button onClick={exit}>Вернуться к выдаче</button>
        <button onClick={finish}>Закрыть и скрыть</button>
      </div>
    </> : done ? <>
      <p role="status">Старый код больше не действует. Прежние сеансы сотрудника завершены.</p>
      <p>Передайте новый код сотруднику лично. После закрытия окна код больше не показывается.</p>
      {shown && <p className={s.credential} translate="no" dir="ltr">{secret.current}</p>}
      <div className={s.policyActions}>
        <button aria-pressed={shown} onClick={()=>show(!shown)}>{shown ? "Скрыть код" : "Показать код"}</button>
        <button onClick={exit}>Закрыть</button>
      </div>
    </> : mode==="review" && review ? <form className={s.form}
      onSubmit={event=>{event.preventDefault();void send(true);}}>
      <div className={s.summary}>
        {review.members.map(r=><p key={r.role}><b>{roles[r.role]}</b>{r.name!==member.name && " · "+r.name}{!r.enabled && " · доступ приостановлен"}</p>)}
      </div>
      <p>Старый код перестанет действовать. Все сеансы этих ролей завершатся. Расписание и занятия сохранятся.</p>
      <label className={s.verify}>
        <input ref={confirmed} type="checkbox" name="verified" required disabled={busy}/>
        Личность сотрудника и список ролей проверены
      </label>
      <label htmlFor="reissue-code">Ваш личный код владельца</label>
      <input id="reissue-code" ref={own} name="code" type="password" autoComplete="off" autoCapitalize="none"
        spellCheck={false} readOnly={busy} maxLength={64} required aria-describedby="reissue-error"/>
      <div role="alert" id="reissue-error" className={s.error}>{error}</div>
      <div className={s.policyActions}>
        <button type="button" disabled={busy} onClick={exit}>Отмена</button>
        <button type="submit" className={c.danger} disabled={busy}>{busy ? "Выпускаем…" : "Выдать новый код"}</button>
      </div>
    </form> : <>
      {busy && <p role="status">Проверяем данные…</p>}
      <p role="alert" className={s.error}>{error}</p>
      <div className={s.policyActions}>
        <button onClick={exit} disabled={busy && !!review}>Закрыть</button>
        {mode!=="stale" && error && <button disabled={busy} onClick={()=>void send(false)}>
          {mode==="check" ? "Проверить состояние" : "Повторить"}
        </button>}
      </div>
    </>}
  </dialog>;
}
