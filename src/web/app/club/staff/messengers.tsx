"use client";

import { useEffect, useLayoutEffect, useRef, useState } from "react";
import { clubFetch } from "../contract";
import { ClientRequest } from "./client-request";
import { ApproveDevice } from "./device";
import { roles, type Staff } from "./access";
import c from "../club.module.css";
import s from "./staff.module.css";

const services = { Max: "MAX", Telegram: "Telegram" };
type Channel = { provider: keyof typeof services; confirmed: boolean; intent: string | null;
  expires: string | null; version?: string | null; independent?: true };
type Policy = { allowed: boolean; revision: number };
type Action = "status" | "start" | "simulate" | "withdraw" | "remove" | "policy";
type Review = { action: "remove"; channel: Channel } | { action: "policy" };
const clubTime = new Intl.DateTimeFormat("ru-RU", {
  timeZone: "Asia/Novosibirsk", hour: "2-digit", minute: "2-digit", second: "2-digit",
});

function instructions(label: string) {
  return `Подтвердите привязку в тестовом клиенте ${label}. Затем проверьте её здесь.`;
}

export function Messengers({ user, onDenied, onOpen }: {
  user: Staff; onDenied: () => void; onOpen: () => void;
}) {
  const panel = useRef<HTMLDialogElement>(null);
  const title = useRef<HTMLHeadingElement>(null);
  const trigger = useRef<HTMLButtonElement>(null);
  const retry = useRef<HTMLButtonElement>(null);
  const result = useRef<HTMLParagraphElement>(null);
  const request = useRef<AbortController | null>(null);
  const [channels, setChannels] = useState<Channel[]>([]);
  const [policy, setPolicy] = useState<Policy>();
  const [review, setReview] = useState<Review>();
  const [codeError, setCodeError] = useState("");
  const input = useRef<HTMLInputElement>(null);
  const reviewTitle = useRef<HTMLHeadingElement>(null);
  const restore = useRef<string | null>(null);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<{ text: string; retryChannel?: Channel }>();
  const [notice, setNotice] = useState<{ text: string; provider?: Channel["provider"] }>();
  useEffect(() => {
    const revealFocus = () => {
      const active = document.activeElement;
      if (panel.current?.open && active instanceof HTMLElement && panel.current.contains(active))
        active.scrollIntoView({ block: "nearest", behavior: "instant" });
    };
    window.addEventListener("resize", revealFocus);
    return () => {
      request.current?.abort();
      window.removeEventListener("resize", revealFocus);
    };
  }, []);
  useLayoutEffect(() => {
    if (busy || !panel.current?.open) return;
    if (error) retry.current?.focus();
    else if (notice) result.current?.focus();
  }, [busy, error, notice]);

  useEffect(() => {
    if (!panel.current?.open) return;
    if (review?.action === "remove") input.current?.focus();
    else if (review) reviewTitle.current?.focus();
    else if (restore.current) document.getElementById(restore.current)?.focus();
  }, [review]);
  useEffect(() => {
    if (codeError && !busy) {
      input.current?.focus();
      input.current?.select();
    }
  }, [codeError, busy]);

  function begin(next: Review, source: HTMLButtonElement) {
    restore.current = source.id;
    setNotice(undefined);
    setCodeError("");
    setReview(next);
  }
  function cancel() {
    if (busy) return;
    if (input.current) input.current.value = "";
    setCodeError("");
    setReview(undefined);
  }
  async function send(action: Action, channel?: Channel) {
    if (request.current) return;
    const refresh = action === "status" && retry.current === document.activeElement;
    const controller = new AbortController();
    request.current = controller;
    setBusy(true);
    setCodeError("");
    setError(undefined);
    setNotice(undefined);
    try {
      const response = await clubFetch("/club/staff/links", {
        method: "POST", cache: "no-store", redirect: "error", headers: { "Content-Type": "application/json" },
        signal: AbortSignal.any([controller.signal, AbortSignal.timeout(10000)]),
        body: JSON.stringify({ actor: user.actor, action,
          ...(action !== "status" && { provider: channel?.provider, intent: channel?.intent ?? undefined }),
          request: action === "start" ? crypto.randomUUID() : undefined,
          ...(action === "policy" && policy && { revision: policy.revision, allowed: !policy.allowed }),
          ...(action === "remove" && policy && { revision: policy.revision, version: channel?.version,
            code: input.current?.value.trim() }),
        }),
      });
      if (controller.signal.aborted) return;
      if (response.status === 403) {
        if (input.current) input.current.value = "";
        panel.current?.close();
        onDenied();
        return;
      }
      if (action === "remove" && (response.status === 400 || response.status === 429)) {
        const refused = await response.json();
        if (controller.signal.aborted) return;
        if (refused.error === "wrong" || refused.error === "limit") {
          setCodeError(refused.error === "limit" ? "Слишком много попыток. Попробуйте через минуту."
            : "Код не подошёл. Введите личный код для этой роли.");
          return;
        }
      }
      if (!response.ok) throw new Error(String(response.status));
      const data = await response.json();
      const rows: Channel[] = data.channels;
      const rule: Policy | undefined = data.policy;
      if (controller.signal.aborted) return;
      if ((policy && !rule) || (rule && (!Number.isSafeInteger(rule.revision) || rule.revision < 1 ||
          typeof rule.allowed !== "boolean")) || !Array.isArray(rows) || rows.length !== 2 ||
          rows.some((r, i) => r.provider !== (i === 0 ? "Max" : "Telegram") || typeof r.confirmed !== "boolean" ||
            (r.independent !== undefined && (r.independent !== true || !r.intent)) ||
            (rule && (r.confirmed ? !r.version || typeof r.version !== "string" : r.version !== null)) ||
            (r.intent !== null && (r.confirmed || typeof r.intent !== "string" ||
              !r.expires || !Number.isFinite(Date.parse(r.expires)))))) throw new Error("status");
      restore.current = null;
      setReview(undefined);
      setPolicy(rule);
      setChannels(rows);
      if (action === "policy") {
        if (!rule || rule.allowed === policy?.allowed) throw new Error("409");
        setNotice({ text: rule.allowed ? "Сотрудники могут отключать мессенджеры по личному коду."
          : "Самостоятельное отключение запрещено для всего клуба." });
      } else if (channel) {
        const name = services[channel.provider];
        const latest = rows.find(row => row.provider === channel.provider)!;
        const provider = channel.provider;
        if (action === "remove") {
          if (latest.confirmed || latest.intent) throw new Error("409");
          setNotice({ text: `${name} отключён для этой роли.`, provider });
        } else if (latest.confirmed) setNotice({ text: `Тестовый профиль ${name} привязан.`, provider });
        else if (action === "withdraw" && !latest.intent) setNotice({ text: `Запрос для ${name} отменён.`, provider });
        else if (action === "status" && !latest.intent)
          setNotice({ text: `Запрос для ${name} истёк или отменён. Создайте новый запрос.`, provider });
        else if (action === "status" && latest.independent)
          setNotice({ text: `Подтверждения пока нет. ${instructions(name)}`, provider });
        else if (action === "start" && latest.intent)
          setNotice({ text: latest.independent ? instructions(name) : `Подтвердите привязку ${name} или отмените запрос.`, provider });
        else throw new Error("409");
      } else if (refresh) setNotice({ text: "Статус обновлён." });
    } catch (e) {
      if (controller.signal.aborted) return;
      restore.current = null;
      setReview(undefined);
      setChannels([]);
      setPolicy(undefined);
      setError({ retryChannel: action === "status" && channel?.independent ? channel : undefined,
        text: e instanceof Error && e.message === "409"
        ? action === "remove" || action === "policy" ? "Привязка или правило клуба изменились. Проверьте статус."
          : "Запрос уже изменился или истёк. Проверьте текущий статус."
        : "Нет ответа от клуба. Проверьте статус перед следующим действием." });
    } finally {
      if (request.current === controller) {
        request.current = null;
        setBusy(false);
      }
    }
  }

  function close() {
    request.current?.abort();
    request.current = null;
    restore.current = null;
    if (input.current) input.current.value = "";
    setReview(undefined);
    setPolicy(undefined);
    setCodeError("");
    panel.current?.close();
    trigger.current?.focus();
  }

  const message = notice && <p role="status" tabIndex={-1} ref={result} className={s.result}>{notice.text}</p>;
  return <>
    <button className={s.change} ref={trigger} aria-haspopup="dialog" onClick={() => {
      onOpen();
      setChannels([]);
      panel.current?.showModal();
      title.current?.focus();
      void send("status");
    }}>Мессенджеры</button>
    <dialog ref={panel} className={c.review+" "+s.messengers} aria-labelledby="messenger-title"
      onCancel={event => { event.preventDefault(); if (review && !busy) cancel(); else close(); }}>
      <h2 tabIndex={-1} ref={title} id="messenger-title">Мессенджеры</h2>
      <p className={s.identity}><b>{roles[user.actor]}</b> · {user.name}</p>
      {review && policy ? <form className={s.form+" "+s.disconnect} aria-busy={busy}
        onSubmit={event => {
          event.preventDefault();
          void send(review.action, review.action === "remove" ? review.channel : undefined);
        }}>
        {review.action === "remove" ? <>
          <h3>Отключить {services[review.channel.provider]}?</h3>
          <p>Отключится только тестовый профиль для этой роли. Занятия и вход по коду сохранятся.
            Для повторной привязки понадобится новое подтверждение.</p>
          <label htmlFor="disconnect-code">Личный код</label>
          <input ref={input} type="password" id="disconnect-code" name="code" autoComplete="off" autoCapitalize="none"
            spellCheck={false} required readOnly={busy} maxLength={64} aria-describedby="disconnect-note"
            aria-invalid={!!codeError} onChange={() => setCodeError("")}/>
          <div className={s.error} id="disconnect-note" role="alert">{codeError}</div>
        </> : <>
          <h3 ref={reviewTitle} tabIndex={-1}>{policy.allowed ? "Запретить" : "Разрешить"} отключение в клубе?</h3>
          <p>{policy.allowed ? "Никто из сотрудников, включая владельца, не сможет сам отключить Telegram или MAX."
            : "Каждый сотрудник сможет отключить свой Telegram или MAX после повторного ввода личного кода."}
            {" "}Настройка действует для всех ролей. Текущие привязки сохранятся.</p>
        </>}
        <button type="submit" className={review.action === "remove" ? c.danger : c.primary} disabled={busy}>
          {busy ? "Сохраняем…" : review.action === "remove" ? "Подтвердить отключение"
            : policy.allowed ? "Запретить отключение" : "Разрешить отключение"}
        </button>
        <button type="button" disabled={busy} onClick={cancel}>Отмена</button>
      </form> : <>
        <p className={s.test}>Тестовый режим. Привязка действует только для этой роли. Реальные аккаунты и вход по коду не изменятся.</p>
        <div aria-busy={busy}>
          {channels.map(channel => {
            const label = services[channel.provider];
            return <section className={s.row} key={channel.provider} aria-label={label}>
              <div>
                <h3 translate="no">{label}</h3>
                {channel.confirmed ? <span className={s.active}>Профиль привязан</span>
                  : channel.intent ? <span className={s.paused}>Ждёт подтверждения до {clubTime.format(new Date(channel.expires!))} (НСК)</span>
                  : <span>Нет привязки</span>}
              </div>
              {channel.confirmed && policy?.allowed &&
                <button id={"disconnect-"+channel.provider} disabled={busy} aria-label={"Отключить "+label}
                  onClick={event => begin({ action: "remove", channel }, event.currentTarget)}>Отключить</button>}
              {channel.confirmed && channel.version && <ApproveDevice key={channel.version} actor={user.actor}
                provider={channel.provider} version={channel.version} blocked={busy} opened={() => setNotice(undefined)}
                refresh={() => void send("status")}/>}
              {notice?.provider === channel.provider ? message : channel.independent &&
                <p className={s.result}>{instructions(label)}</p>}
              {!channel.confirmed && (channel.intent ?
                <div className={s.rowActions}>
                  {channel.independent ?
                    <button disabled={busy} className={c.primary} aria-label={"Проверить привязку "+label}
                      onClick={() => void send("status", channel)}>Проверить привязку</button> :
                    <button disabled={busy} className={c.primary} onClick={() => void send("simulate", channel)}>
                      Подтвердить {label}
                    </button>}
                  <button disabled={busy} aria-label={"Отменить запрос для "+label}
                    onClick={() => void send("withdraw", channel)}>Отменить</button>
                </div> :
                <button disabled={busy} aria-label={"Привязать "+label}
                  onClick={() => void send("start", channel)}>Привязать</button>)}
              {channel.independent && channel.intent &&
                <ClientRequest key={channel.intent} request={channel.intent} service={label}/>}
            </section>;
          })}
        </div>
        {policy && user.actor === "owner" ? <div className={s.rule}>
          <h3>Правило клуба</h3>
          <p>{policy.allowed ? "Сотрудники могут отключать мессенджеры по личному коду."
            : "Самостоятельное отключение запрещено для всех ролей."}</p>
          <button id="channel-policy" disabled={busy} onClick={event => begin({ action: "policy" }, event.currentTarget)}>
            {policy.allowed ? "Запретить для всех" : "Разрешить для всех"}
          </button>
        </div> : policy && !policy.allowed && <p>Клуб запретил сотрудникам самостоятельно отключать мессенджеры.</p>}
        {busy && <p role="status">Проверяем статус…</p>}
        {!notice?.provider && message}
        {error && <p role="alert" className={s.error}>{error.text}</p>}
        <div className={s.footer}>
          {!channels.some(channel => channel.independent) &&
            <button ref={retry} disabled={busy} onClick={() => void send("status", error?.retryChannel)}>Проверить статус</button>}
          <button onClick={close}>Закрыть</button>
        </div>
      </>}
    </dialog>
  </>;
}
