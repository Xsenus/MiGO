"use client";

import { createContext, useCallback, useContext, useEffect, useRef, useState } from "react";
import { clubFetch } from "../contract";
import { roles, type Staff } from "./access";
import { ChannelOptions } from "./device";
import c from "../club.module.css";
import s from "./staff.module.css";

type Settings = { revision:number; rules:string[]; temporary:boolean; independent?:true };
const channels = { Max:"MAX", Telegram:"Telegram" };
const modes = { off:"Выключен", code:"С личным кодом", linked:"Без повтора кода" };
const providers = Object.keys(channels) as (keyof typeof channels)[];
const actors = Object.keys(roles) as Staff["actor"][];
const pairs = actors.flatMap(actor=>providers.map(provider=>({
  key:provider+"/"+actor, label:channels[provider]+" · "+roles[actor],
})));
const equal = (a:string[], b:string[]) => a.length===b.length && a.every(rule=>b.includes(rule));

function mode(rules:string[], key:string) {
  return (rules.find(rule=>rule.startsWith(key+"/"))?.split("/")[2] ?? "off") as keyof typeof modes;
}

async function settings(signal:AbortSignal, save?:{revision:number;rules:string[]}) {
  const response = await clubFetch("/club/staff/channel/settings",{
    method:"POST", cache:"no-store", redirect:"error", headers:{"Content-Type":"application/json"},
    signal:AbortSignal.any([signal,AbortSignal.timeout(10000)]),
    body:JSON.stringify(save ? {action:"save",...save} : {action:"options"}),
  });
  if (!response.ok) throw new Error(String(response.status));
  const result:Settings = await response.json();
  const {revision,rules,temporary} = result;
  if (!Number.isSafeInteger(revision) || revision<0 || typeof temporary!=="boolean" ||
      (result.independent!==undefined && result.independent!==true) ||
      !Array.isArray(rules) || rules.length>8 || rules.some(rule=>typeof rule!=="string" ||
        !/^(Max|Telegram)\/(owner|admin|coach|finance)\/(code|linked)$/.test(rule)) ||
      new Set(rules.map(rule=>rule.slice(0,rule.lastIndexOf("/")))).size!==rules.length ||
      (save && (!equal(save.rules,rules) || temporary || revision!==save.revision+1)))
    throw new Error("invalid");
  return result;
}

const Policy = createContext<{current?:Settings; publish:(next:Settings)=>void} | null>(null);

export function LoginPolicy({enabled,children}:{enabled:boolean;children:React.ReactNode}) {
  const [current,setCurrent] = useState<Settings>();
  const publish = useCallback((next:Settings)=>{
    setCurrent(previous=>previous && previous.revision>=next.revision ? previous : next);
  },[]);
  useEffect(()=>{
    if (!enabled) return;
    const controller = new AbortController();
    const refresh = async () => {
      if (document.hidden) return;
      try {
        const next = await settings(controller.signal);
        if (!controller.signal.aborted) publish(next);
      } catch { /* The personal code remains available. The owner can retry in the dialog. */ }
    };
    void refresh();
    window.addEventListener("focus",refresh);
    document.addEventListener("visibilitychange",refresh);
    return ()=>{
      controller.abort();
      window.removeEventListener("focus",refresh);
      document.removeEventListener("visibilitychange",refresh);
    };
  },[enabled,publish]);
  return <Policy.Provider value={enabled ? {current,publish} : null}>
    <ChannelOptions rules={current?.rules ?? []} independent={current?.independent===true}>{children}</ChannelOptions>
  </Policy.Provider>;
}

export function LoginSettings({onDenied,onOpen}:{onDenied:()=>void;onOpen:()=>void}) {
  const policy = useContext(Policy);
  const control = useRef<HTMLButtonElement>(null);
  const [open,setOpen] = useState(false);
  if (!policy || policy.current?.revision===0) return null;
  return <>
    <button ref={control} aria-haspopup="dialog" onClick={()=>{onOpen();setOpen(true);}}>Вход сотрудников</button>
    {open && <Editor publish={policy.publish} onDenied={onDenied} close={()=>{
      setOpen(false);
      control.current?.focus();
    }}/>}
  </>;
}

function Editor({publish,close,onDenied}:{
  publish:(next:Settings)=>void;close:()=>void;onDenied:()=>void;
}) {
  const dialog = useRef<HTMLDialogElement>(null);
  const title = useRef<HTMLHeadingElement>(null);
  const note = useRef<HTMLParagraphElement>(null);
  const request = useRef<AbortController | null>(null);
  const [original,setOriginal] = useState<Settings>();
  const [draft,setDraft] = useState<string[]>([]);
  const [conflict,setConflict] = useState<Settings>();
  const [review,setReview] = useState(false);
  const [busy,setBusy] = useState(true);
  const [notice,setNotice] = useState("");
  const [error,setError] = useState("");
  const [discard,setDiscard] = useState(false);
  const changes = pairs.filter(({key})=>mode(original?.rules ?? [],key)!==mode(draft,key));
  const dirty = Boolean(original && (changes.length || original.temporary));

  useEffect(()=>{
    const panel = dialog.current!;
    panel.showModal();
    title.current?.focus();
    const controller = new AbortController();
    request.current = controller;
    void settings(controller.signal).then(result=>{
      if (controller.signal.aborted) return;
      setOriginal(result);
      setDraft(result.rules);
      publish(result);
    }).catch(()=>{
      if (!controller.signal.aborted) setError("Не удалось загрузить правила входа. Повторите проверку.");
    }).finally(()=>{
      if (!controller.signal.aborted) { request.current=null; setBusy(false); }
    });
    return ()=>{ request.current?.abort(); panel.close(); };
  },[publish]);

  useEffect(()=>{
    title.current?.focus();
  },[review,discard]);

  useEffect(()=>{
    if (!busy && !discard && (error || notice)) note.current?.focus();
  },[busy,error,notice,discard]);

  useEffect(()=>{
    if (!changes.length) return;
    const warn = (event:BeforeUnloadEvent)=>{ event.preventDefault(); };
    window.addEventListener("beforeunload",warn);
    return ()=>window.removeEventListener("beforeunload",warn);
  },[changes.length]);

  function finish() {
    dialog.current?.close();
    close();
  }
  function exit() {
    if (busy) return;
    if (discard) { setDiscard(false); return; }
    if (changes.length) { setDiscard(true); return; }
    finish();
  }
  function apply(next:Settings, message:string) {
    setOriginal(next);
    setDraft(next.rules);
    setConflict(undefined);
    setReview(false);
    setError("");
    setNotice(message);
  }
  async function check(save=false) {
    if (request.current) return;
    const controller = new AbortController();
    request.current=controller;
    setBusy(true);
    setError("");
    setNotice("");
    try {
      const next = await settings(controller.signal,save && original ?
        {revision:original.revision,rules:draft} : undefined);
      if (controller.signal.aborted) return;
      publish(next);
      if (save) apply(next,"Настройки входа сохранены для всего клуба.");
      else if (!original) apply(next,"Настройки загружены.");
      else if (equal(next.rules,draft) && !next.temporary) apply(next,"Выбранные правила уже действуют.");
      else if (next.revision===original.revision) {
        setReview(false);
        setNotice("Изменения не сохранены. Проверьте свой выбор и повторите сохранение.");
      } else {
        setConflict(next);
        setReview(false);
        setError("Правила изменились в другом окне. Сравните их со своим выбором.");
      }
    } catch (reason) {
      if (controller.signal.aborted) return;
      if (reason instanceof Error && reason.message==="403") {
        dialog.current?.close();
        onDenied();
        return;
      }
      setError(reason instanceof Error && reason.message==="409"
        ? "Другой владелец уже изменил правила. Проверьте настройки перед повтором."
        : save ? "Ответ не получен. Проверьте, сохранились ли настройки."
        : "Нет ответа от клуба. Повторите проверку.");
    } finally {
      if (!controller.signal.aborted) { request.current=null; setBusy(false); }
    }
  }

  return <dialog ref={dialog} className={c.review+" "+s.loginPolicy} aria-labelledby="entry-heading"
    onCancel={event=>{event.preventDefault();exit();}}>
    <h2 id="entry-heading" ref={title} tabIndex={-1}>{discard ? "Закрыть без сохранения?"
      : review ? "Проверьте правила входа" : "Вход сотрудников"}</h2>
    {discard ? <>
      <p>Ваши изменения в этом окне будут потеряны.</p>
      <div className={s.policyActions}>
        <button onClick={()=>setDiscard(false)}>Продолжить настройку</button>
        <button onClick={finish}>Закрыть без сохранения</button>
      </div>
    </> : <>
      {original && !review && <>
        <p>Вход по личному коду доступен всем. Для входа через мессенджер нужна подтверждённая привязка к выбранной роли.</p>
        {original.temporary && <p className={s.temporary}>Сейчас правила заданы при запуске. Сохраните их, чтобы они действовали при следующих запусках.</p>}
        <div className={s.policyGrid}>
          {actors.map(actor=><fieldset key={actor} disabled={busy || !!error}>
            <legend>{roles[actor]}</legend>
            {providers.map(provider=>{
              const key = provider+"/"+actor;
              return <label key={key}>{channels[provider]}
                <select name={provider+"-"+actor} aria-label={channels[provider]+" · "+roles[actor]}
                  value={mode(draft,key)} onChange={event=>{
                    const next = event.target.value;
                    setNotice("");
                    setDraft(all=>[...all.filter(rule=>!rule.startsWith(key+"/")),
                      ...(next==="off" ? [] : [key+"/"+next])]);
                  }}>
                  {Object.entries(modes).map(([id,label])=><option key={id} value={id}>{label}</option>)}
                </select>
              </label>;
            })}
          </fieldset>)}
        </div>
      </>}
      {original && review && <>
        <p>Правила применятся ко всему клубу. Открытые запросы входа придётся создать заново. Текущие сеансы и привязки сохранятся.</p>
        <ul className={s.policySummary}>
          {pairs.filter(({key})=>changes.some(change=>change.key===key) ||
            original.temporary && mode(draft,key)!=="off").map(({key,label})=>
            <li key={key}><b>{label}</b>
              <span>{mode(original.rules,key)!==mode(draft,key) && modes[mode(original.rules,key)]+" → "}
                {modes[mode(draft,key)]}</span></li>)}
        </ul>
        {!draft.length && <p>Для всех ролей останется только личный код.</p>}
      </>}
      {(notice || error) && <p role={error ? "alert" : "status"} tabIndex={-1} ref={note}
        className={error ? s.error : s.active}>{error || notice}</p>}
      {conflict && <ul className={s.policySummary}>
        {pairs.filter(({key})=>mode(conflict.rules,key)!==mode(draft,key)).map(({key,label})=>
          <li key={key}><b>{label}</b>
            <span>В клубе — {modes[mode(conflict.rules,key)]}. Ваш выбор — {modes[mode(draft,key)]}.</span>
          </li>)}
      </ul>}
      <div className={s.policyActions}>
        {busy ? <p role="status">{review ? "Сохраняем настройки…" : "Проверяем настройки…"}</p> :
          conflict ? <>
            <button onClick={()=>apply(conflict,"Загружены действующие правила клуба.")}>Принять правила клуба</button>
            <button className={c.primary} onClick={()=>{
              const edited = (rule:string)=>changes.some(({key})=>rule.startsWith(key+"/"));
              setDraft([...conflict.rules.filter(rule=>!edited(rule)), ...draft.filter(edited)]);
              setOriginal(conflict);
              setConflict(undefined);
              setError("");
              setNotice("Ваши изменения добавлены к новым правилам. Проверьте их перед сохранением.");
            }}>Совместить изменения</button>
          </> : error ? <>
            <button onClick={exit}>Закрыть</button>
            <button className={c.primary} onClick={()=>void check()}>Проверить настройки</button>
          </> : review ? <>
            <button onClick={()=>setReview(false)}>К настройкам</button>
            <button className={c.primary} onClick={()=>void check(true)}>Сохранить правила</button>
          </> : <>
            <button onClick={exit}>Закрыть</button>
            <button className={c.primary} disabled={!dirty} onClick={()=>{setNotice("");setReview(true);}}>
              Проверить изменения
            </button>
          </>}
      </div>
    </>}
  </dialog>;
}
