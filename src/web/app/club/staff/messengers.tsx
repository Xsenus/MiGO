"use client";

import { useEffect, useRef, useState } from "react";
import { clubFetch } from "../contract";
import { roles, type Staff } from "./access";
import c from "../club.module.css";
import s from "./staff.module.css";

const services = { Max: "MAX", Telegram: "Telegram" };
type Channel = { provider: keyof typeof services; confirmed: boolean; intent: string | null; expires: string | null };
type Action = "status" | "start" | "simulate" | "withdraw";
const clubTime = new Intl.DateTimeFormat("ru-RU", {
  timeZone: "Asia/Novosibirsk", hour: "2-digit", minute: "2-digit", second: "2-digit",
});

export function Messengers({ user }: { user: Staff }) {
  const panel = useRef<HTMLDialogElement>(null);
  const title = useRef<HTMLHeadingElement>(null);
  const trigger = useRef<HTMLButtonElement>(null);
  const retry = useRef<HTMLButtonElement>(null);
  const result = useRef<HTMLParagraphElement>(null);
  const request = useRef<AbortController | null>(null);
  const [channels, setChannels] = useState<Channel[]>([]);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState("");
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
  useEffect(() => {
    if (busy || !panel.current?.open) return;
    if (error) retry.current?.focus();
    else if (notice) result.current?.focus();
  }, [busy, error, notice]);

  async function send(action: Action, channel?: Channel) {
    if (request.current) return;
    const refresh = action === "status" && retry.current === document.activeElement;
    const controller = new AbortController();
    request.current = controller;
    setBusy(true);
    setError("");
    setNotice(undefined);
    try {
      const response = await clubFetch("/club/staff/links", {
        method: "POST", cache: "no-store", redirect: "error", headers: { "Content-Type": "application/json" },
        signal: AbortSignal.any([controller.signal, AbortSignal.timeout(10000)]),
        body: JSON.stringify({ actor: user.actor, action, provider: channel?.provider,
          request: action === "start" ? crypto.randomUUID() : undefined, intent: channel?.intent ?? undefined }),
      });
      if (controller.signal.aborted) return;
      if (response.status === 403) { window.location.reload(); return; }
      if (!response.ok) throw new Error(String(response.status));
      const rows: Channel[] = (await response.json()).channels;
      if (controller.signal.aborted) return;
      if (!Array.isArray(rows) || rows.length !== 2 ||
          rows.some((r, i) => r.provider !== (i === 0 ? "Max" : "Telegram") || typeof r.confirmed !== "boolean" ||
            (r.intent !== null && (r.confirmed || typeof r.intent !== "string" ||
              !r.expires || !Number.isFinite(Date.parse(r.expires)))))) throw new Error("status");
      setChannels(rows);
      if (channel) {
        const name = services[channel.provider];
        const latest = rows.find(row => row.provider === channel.provider)!;
        const provider = channel.provider;
        if (latest.confirmed) setNotice({ text: `Тестовый профиль ${name} привязан.`, provider });
        else if (action === "withdraw" && !latest.intent) setNotice({ text: `Запрос для ${name} отменён.`, provider });
        else if (action === "start" && latest.intent) setNotice({ text: `Подтвердите привязку ${name} или отмените запрос.`, provider });
        else throw new Error("409");
      } else if (refresh) setNotice({ text: "Статус обновлён." });
    } catch (e) {
      if (controller.signal.aborted) return;
      setChannels([]);
      setError(e instanceof Error && e.message === "409"
        ? "Запрос уже изменился или истёк. Проверьте текущий статус."
        : "Нет ответа от клуба. Проверьте статус перед следующим действием.");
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
    panel.current?.close();
    trigger.current?.focus();
  }

  const message = notice && <p role="status" tabIndex={-1} ref={result} className={s.result}>{notice.text}</p>;
  return <>
    <button className={s.change} ref={trigger} aria-haspopup="dialog" onClick={() => {
      setChannels([]);
      panel.current?.showModal();
      title.current?.focus();
      void send("status");
    }}>Мессенджеры</button>
    <dialog ref={panel} className={c.review+" "+s.messengers} aria-labelledby="messenger-title"
      onCancel={event => { event.preventDefault(); close(); }}>
      <h2 tabIndex={-1} ref={title} id="messenger-title">Мессенджеры</h2>
      <p className={s.identity}><b>{roles[user.actor]}</b> · {user.name}</p>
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
            {notice?.provider === channel.provider && message}
            {!channel.confirmed && (channel.intent ?
              <div className={s.rowActions}>
                <button disabled={busy} className={c.primary} onClick={() => void send("simulate", channel)}>
                  Подтвердить {label}
                </button>
                <button disabled={busy} aria-label={"Отменить запрос для "+label}
                  onClick={() => void send("withdraw", channel)}>Отменить</button>
              </div> :
              <button disabled={busy} aria-label={"Привязать "+label}
                onClick={() => void send("start", channel)}>Привязать</button>)}
          </section>;
        })}
      </div>
      {busy && <p role="status">Проверяем статус…</p>}
      {!notice?.provider && message}
      {error && <p role="alert" className={s.error}>{error}</p>}
      <div className={s.footer}>
        <button ref={retry} disabled={busy} onClick={() => void send("status")}>Проверить статус</button>
        <button onClick={close}>Закрыть</button>
      </div>
    </dialog>
  </>;
}
