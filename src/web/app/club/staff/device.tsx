"use client";

import { createContext, useContext, useEffect, useLayoutEffect, useRef, useState } from "react";
import { clubFetch } from "../contract";
import { roles, type Staff } from "./access";
import c from "../club.module.css";
import s from "./staff.module.css";

type Option = { provider: string; actor: Staff["actor"]; code: boolean; independent: boolean };
type Request = { number: string; expires: string; code: boolean };
export const ChannelRules = createContext<Option[]>([]);
const service = (provider: string) => provider === "Max" ? "MAX" : "Telegram";
const time = new Intl.DateTimeFormat("ru-RU", {
  timeZone:"Asia/Novosibirsk", hour:"2-digit", minute:"2-digit", second:"2-digit",
});

export function ChannelOptions({ rules, independent, children }: {
  rules: string[]; independent: boolean; children: React.ReactNode;
}) {
  const options = rules.map(rule => {
    const [provider,actor,mode] = rule.split("/");
    return { provider, actor:actor as Staff["actor"], code:mode === "code", independent };
  });
  return <ChannelRules.Provider value={options}>{children}</ChannelRules.Provider>;
}

async function send(operation: "request" | "approve" | "login", body: object, signal: AbortSignal, number?: string) {
  const response = await clubFetch("/club/staff/channel",{
    method:"POST", cache:"no-store", redirect:"error", body:JSON.stringify(body),
    signal:AbortSignal.any([signal,AbortSignal.timeout(10000)]),
    headers:{ "Content-Type":"application/json", "X-Club-Operation":operation,
      ...(number && { "X-Club-Pair":number }) },
  });
  const reply = await response.json();
  signal.throwIfAborted();
  if (!response.ok) throw new Error(response.status >= 500 ? "unavailable" : response.status===404 ? "not_found" : reply.error);
  return reply;
}

function useOperation() {
  const current = useRef<AbortController | null>(null);
  const [busy,setBusy] = useState(false);
  useEffect(() => () => current.current?.abort(),[]);
  async function run(action: (signal: AbortSignal) => Promise<void>, fail: (code:string) => void) {
    if (current.current) return;
    const controller = new AbortController();
    current.current = controller;
    setBusy(true);
    try { await action(controller.signal); }
    catch (e) { if (!controller.signal.aborted) fail(e instanceof Error ? e.message : "unavailable"); }
    finally {
      current.current = null;
      if (!controller.signal.aborted) setBusy(false);
    }
  }
  return { busy, run };
}

export function DeviceLogin({ onLogin, back }: { onLogin: (user:Staff) => void; back: () => void }) {
  // A background refresh must not change the selected role in a pending form.
  const current = useContext(ChannelRules);
  const [options] = useState(current);
  const [choice,choose] = useState(0);
  const { actor,provider,code,independent } = options[choice];
  const [pair,setPair] = useState<Request>();
  const [error,setError] = useState("");
  const [uncertain,setUncertain] = useState(false);
  const title = useRef<HTMLHeadingElement>(null);
  const notice = useRef<HTMLParagraphElement>(null);
  const input = useRef<HTMLInputElement>(null);
  const { busy,run } = useOperation();
  useLayoutEffect(() => { title.current?.focus(); }, [pair]);
  const changed = !uncertain && !busy && (current.length!==options.length || current.some((rule,i)=>
    rule.actor!==options[i].actor || rule.provider!==options[i].provider || rule.code!==options[i].code ||
    rule.independent!==options[i].independent));
  useLayoutEffect(() => { if (!busy && (error || changed)) notice.current?.focus(); }, [error,busy,changed]);

  function submit(cancel=false) {
    setError("");
    void run(async signal => {
      if (!pair || cancel) {
        const reply = await send("request",{actor,provider},signal,pair?.number);
        if (cancel) {
          if (reply.cancelled !== true) throw new Error("unavailable");
          back();
        } else {
          if (!/^[1-9]\d{7}$/.test(reply.number) || !Number.isFinite(Date.parse(reply.expires)) || reply.code!==code)
            throw new Error("unavailable");
          setPair(reply);
        }
        return;
      }
      const account = await send("login",{action:"login",assignment:actor,
        ...(code && {code:input.current?.value.trim()})},signal,pair.number);
      if (account.signedIn!==true || account.actor!==actor || !account.view) throw new Error("unavailable");
      onLogin(account);
    }, reason => {
      if (reason==="waiting") {
        setError(independent
          ? `Подтверждения пока нет. Проверьте номер в учебном клиенте ${service(provider)} и повторите вход.`
          : "Подтверждения пока нет. Введите номер в открытом кабинете и попробуйте войти снова.");
      } else if (reason==="limit" || reason==="stale" || reason==="denied" || reason==="not_found") {
        setPair(undefined);
        setError(reason==="limit" ? "Слишком много запросов. Повторите через минуту."
          : reason==="not_found" ? "Правила входа изменились. Вернитесь к личному коду."
          : !pair && independent ? `Вход через ${service(provider)} сейчас недоступен. Выберите другой способ или вернитесь к личному коду.`
          : !pair ? "Откройте второе окно в другом браузере или приватном режиме без активного входа."
          : reason==="denied" && code ? "Проверьте личный код и запросите новый номер."
          : "Запрос недействителен. Получите новый номер и подтвердите вход заново.");
      } else if (pair && !cancel) {
        setUncertain(true);
        setError("Ответ не получен. Проверьте, открылся ли кабинет.");
      } else setError("Нет ответа от клуба. Проверьте соединение и повторите действие.");
    });
  }

  if (changed) return <div className={s.form}>
    <h2 id="device-title">Вход через мессенджер</h2>
    <p role="alert" tabIndex={-1} ref={notice} className={s.error}>Клуб изменил правила входа. Выберите способ заново.</p>
    <button type="button" onClick={back}>Вернуться к личному коду</button>
  </div>;
  return <form className={s.form} aria-busy={busy} onSubmit={event => {
    event.preventDefault();
    if (uncertain) window.location.reload();
    else submit();
  }}>
    <h2 tabIndex={-1} ref={title} id="device-title">{pair ? "Подтвердите вход" : "Вход через мессенджер"}</h2>
    {!pair ? <>
      <p>{independent
        ? "Подтвердите вход в отдельном учебном клиенте. Профиль должен быть заранее привязан к выбранной роли."
        : "Тестовый вход. Нужен второй браузер с открытым кабинетом и привязанным учебным профилем."}</p>
      <label htmlFor="device-method">Мессенджер и роль</label>
      <select id="device-method" name="method" disabled={busy} value={choice}
        onChange={event => { choose(Number(event.target.value)); setError(""); }}>
        {options.map((item,i) => <option key={item.provider+item.actor} value={i}>
          {service(item.provider)} · {roles[item.actor]}
        </option>)}
      </select>
      <small>{code ? "После подтверждения понадобится личный код." : "Повторно вводить личный код не нужно."}</small>
    </> : <>
      <div className={s.pair}>
        <span>{service(provider)} · {roles[actor]}</span>
        <strong data-request-number="">{pair.number.slice(0,4)} {pair.number.slice(4)}</strong>
        <span>До {time.format(new Date(pair.expires))} (НСК)</span>
      </div>
      {independent
        ? <p>В учебном клиенте <span translate="no">{service(provider)}</span> укажите этот номер и подтвердите вход. Войдите в течение минуты после подтверждения, пока действует номер.</p>
        : <p>В другом браузере откройте «Мессенджеры» в кабинете для этой роли. Нажмите «Вход через {service(provider)}» и введите номер. Затем вернитесь сюда и войдите в течение минуты.</p>}
      {pair.code && !uncertain && <>
        <label htmlFor="device-code">Личный код</label>
        <input ref={input} id="device-code" name="code" type="password" autoComplete="off" autoCapitalize="none"
          spellCheck={false} required readOnly={busy} maxLength={64}/>
      </>}
    </>}
    {error && <p ref={notice} tabIndex={-1} role="alert" className={s.error}>{error}</p>}
    <button type="submit" className={c.primary} disabled={busy}>
      {busy ? "Проверяем…" : uncertain ? "Проверить вход" : pair ? "Войти в кабинет" : "Получить номер"}
    </button>
    {!uncertain && <button type="button" disabled={busy} onClick={() => pair ? submit(true) : back()}>
      {pair ? "Отменить запрос" : "Вернуться к личному коду"}
    </button>}
  </form>;
}

export function ApproveDevice({ actor, provider, version, blocked, refresh, opened }: {
  actor: Staff["actor"]; provider:string; version:string; blocked:boolean; refresh:()=>void; opened:()=>void;
}) {
  const rule = useContext(ChannelRules).find(item => item.provider===provider && item.actor===actor);
  const { busy,run } = useOperation();
  const input = useRef<HTMLInputElement>(null);
  const result = useRef<HTMLParagraphElement>(null);
  const [notice,setNotice] = useState<{ ok:boolean; text:string }>();
  useEffect(() => {
    if (busy || !notice || !input.current?.closest("details")?.open) return;
    if (notice.ok) result.current?.focus();
    else input.current?.select();
  },[notice,busy]);
  if (!rule || rule.independent) return null;
  const label = service(provider);
  const id = "pair-"+provider;
  return <details className={s.approval} onToggle={event => {
    if (event.currentTarget.open) opened();
    else {
      if (input.current) input.current.value = "";
      setNotice(undefined);
    }
  }}>
    <summary>Вход через {label}</summary>
    <form className={s.form} aria-busy={busy} onSubmit={event => {
      event.preventDefault();
      const number = input.current?.value.replace(/\s/g,"") ?? "";
      if (!/^[1-9]\d{7}$/.test(number)) {
        setNotice({ok:false,text:"Введите восемь цифр из второго окна."});
        return;
      }
      setNotice(undefined);
      void run(async signal => {
        const reply = await send("approve",{actor,provider,version},signal,number);
        if (reply.signedIn!==false) throw new Error("unavailable");
        if (input.current) input.current.value = "";
        setNotice({ok:true,text:"Вход подтверждён. Завершите его в другом окне в течение минуты, пока действует номер."});
      }, reason => {
        if (reason==="denied") { refresh(); return; }
        setNotice({ok:false,text:reason==="stale" ? "Номер не подходит или уже использован. Сверьте номер, роль и канал."
          : "Нет ответа от клуба. Проверьте вход в другом окне перед повтором."});
      });
    }}>
      <p>Подтверждайте только свой запрос. В другом окне откроется роль «{roles[actor]}»{rule.code
        ? " после ввода личного кода." : " без ввода личного кода."}</p>
      <label htmlFor={id}>Номер запроса из другого окна</label>
      <input id={id} ref={input} inputMode="numeric" name="number" autoComplete="off" required
        maxLength={10} readOnly={busy || blocked} aria-invalid={notice?.ok===false}
        aria-describedby={notice ? id+"-note" : undefined} onChange={() => setNotice(undefined)}/>
      {notice && <p id={id+"-note"} ref={result} tabIndex={-1} role={notice.ok ? "status" : "alert"}
        className={notice.ok ? s.result : s.error}>{notice.text}</p>}
      <button type="submit" disabled={busy || blocked}>{busy ? "Проверяем…" : "Подтвердить вход"}</button>
    </form>
  </details>;
}
