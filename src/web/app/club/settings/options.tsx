"use client";

import { StaffHeader, useStaff } from "../staff/access";
import { clubFetch } from "../contract";

import { useEffect, useRef, useState } from "react";
import { accessChanged, useAccessChange } from "../access-change";
import { Wordmark } from "../club-art";
import { rememberCalendarRole } from "../use-calendar";
import { providers } from "../payment";
import c from "../club.module.css";
import s from "./options.module.css";

type Player = "player" | "guest";
type Choices = {
  email: boolean; sms: boolean; requireCode: boolean;
  localPay: boolean; yooKassa: boolean; tBank: boolean;
};
type State = { run: string; revision: number; choices: Choices; signedIn: Player | null;
  players?: Player[] | null; inbox?: string; challenge?: string };
type Action = "read" | "save" | "start" | "verify" | "cancel" | "logout";
const names = { player: "Саша", guest: "Женя" };
const errors = {
  wrong: "Код не подошёл. Сверьте шесть цифр и попробуйте ещё раз.",
  expired: "Код больше не действует. Получите новый.",
  denied: "Доступ ограничен. Обновите варианты входа.",
  stale: "Настройки уже изменились. Загрузите текущую версию и проверьте выбор.",
  reset: "Стенд перезапущен. Обновите страницу.",
  invalid: "Проверьте выбранные варианты и повторите попытку.",
  unavailable: "Стенд не ответил. Проверьте соединение и повторите попытку.",
};

function switchProfile(actor: Player) {
  rememberCalendarRole(actor);
  try {
    for (const page of ["play", "wait"]) sessionStorage.setItem("migo." + page + ".recipient", actor);
  } catch { /* The manual profile picker remains available when storage is disabled. */ }
}

export default function Options({ login }: { login: boolean }) {
  const staff = useStaff();
  const [data, setData] = useState<State>();
  const [draft, setDraft] = useState<Choices>();
  const [actor, setActor] = useState<Player>("player");
  const [channel, setChannel] = useState<"email" | "sms">("email");
  const [code, setCode] = useState("");
  const [busy, setBusy] = useState(true);
  const [feedback, setFeedback] = useState<{ text: string; error: boolean; reload?: boolean }>();
  const message = useRef<HTMLDivElement>(null);
  const digits = useRef<HTMLInputElement>(null);
  const saveKey = useRef<string | null>(null);
  const sequence = useRef(0);

  async function send(action: Action) {
    const id = ++sequence.current;
    setBusy(true);
    setFeedback(undefined);
    try {
      const response = await clubFetch("/club/settings/data", {
        method: "POST", cache: "no-store", redirect: "error", signal: AbortSignal.timeout(10000),
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify({ action, actor: login ? actor : "owner", run: data?.run, revision: data?.revision,
          ...(action === "save" && { key: saveKey.current ??= crypto.randomUUID(), choices: draft }),
          ...(action === "start" && { method: channel }),
          ...(action === "verify" && { challenge: data?.challenge, code }),
          ...(action === "cancel" && { challenge: data?.challenge }),
        }),
      });
      const value = await response.json();
      if (sequence.current !== id) return;
      if (!response.ok) {
        const error = value?.error;
        if (error === "wrong" || error === "expired") setCode("");
        if (error === "expired" && data) setData({ ...data, challenge: undefined, inbox: undefined });
        setFeedback({ error: true, text: Object.hasOwn(errors, error) ? errors[error as keyof typeof errors] : errors.unavailable,
          reload: ["stale", "reset", "denied"].includes(error) });
        return;
      }
      const result: State = value;
      if (!result.run || !result.choices || !result.revision || (action === "verify" && result.signedIn !== actor)) throw new Error();
      const old = data?.choices;
      if (action === "verify" || action === "logout" || (action === "save" && old &&
          (old.email !== result.choices.email || old.sms !== result.choices.sms || old.requireCode !== result.choices.requireCode)))
        accessChanged();
      if (result.players?.length && !result.players.includes(actor)) setActor(result.players[0]);
      setData({ ...result, players: result.players ?? data?.players });
      setDraft(result.choices);
      saveKey.current = null;
      setCode("");
      setChannel(result.choices[channel] ? channel : result.choices.email ? "email" : "sms");
      if (action === "save") setFeedback({ text: "Настройки сохранены. Версия " + result.revision + ".", error: false });
      if (action === "verify") {
        switchProfile(actor);
        setFeedback({ text: "Вход выполнен. Теперь можно выбрать время в расписании.", error: false });
      }
      if (action === "logout" || action === "cancel") {
        if (action === "logout") switchProfile("player");
        setFeedback({ text: action === "logout" ? "Сеанс завершён." : "Вход отменён. Код больше не действует.", error: false });
      }
    } catch {
      if (sequence.current === id) setFeedback({ text: errors.unavailable, error: true, reload: action !== "save" });
    } finally { if (sequence.current === id) setBusy(false); }
  }

  useEffect(() => {
    void send("read");
    return () => { sequence.current++; };
  }, []);
  useEffect(() => {
    if (busy) return;
    if (feedback) message.current?.focus();
    else if (data?.challenge) digits.current?.focus();
  }, [busy, feedback, data]);

  useAccessChange(() => { if (login) void send("read"); });

  function option(name: keyof Choices, title: string) {
    return <label className={s.item}>
      <input type="checkbox" checked={!!draft?.[name]} onChange={event => {
        if (!draft) return;
        saveKey.current = null;
        setFeedback(undefined);
        setDraft({ ...draft, [name]: event.target.checked });
      }}/>
      {title}
    </label>;
  }
  const dirty = draft && data && (Object.keys(draft) as (keyof Choices)[]).some(k => draft[k] !== data.choices[k]);
  const invalid = draft && !draft.email && !draft.sms;
  return <div className={c.club}>
    {staff ? <StaffHeader user={staff}/> : <header className={c.top}>
      <div className={c.brand}><Wordmark/><span>Тестовый клуб</span></div>
      <a className={c.jump} href="/club">Расписание</a>
      {!login && <a className={c.jump} href="/club/tariffs">Тарифы</a>}
      {!login && <a className={c.jump} href="/club/people?role=owner">Люди клуба</a>}
      <a className={c.jump} href={"/club/channels?role=" + (login ? data?.signedIn ?? actor : "owner")}>Уведомления</a>
      <a className={c.jump} href={login ? (staff === null ? "/club/staff" : "/club/settings") : "/club/login"}>{login ? (staff === null ? "Вход для сотрудников" : "Настройки") : "Вход"}</a>
    </header>}
    <main className={login ? s.login : s.settings} aria-busy={busy}>
      <div className={s.heading}>
        <p>{login ? "Профиль игрока" : "Владелец · тестовая роль"}</p>
        <h1>{login ? "Вход в клуб" : "Настройки клуба"}</h1>
      </div>
      {busy && !data && <p role="status">Загружаем настройки…</p>}
      {data && draft && <form data-options-ready="" onSubmit={event => {
        event.preventDefault();
        if (!busy) void send(!login ? "save" : data.challenge ? "verify" : "start");
      }}>
        {!login ? <>
          <div className={s.grid}>
            <fieldset disabled={busy}>
              <legend>Вход игроков</legend>
              <p>Оставьте хотя бы один способ получения кода.</p>
              {option("email", "Электронная почта")}
              {option("sms", "SMS")}
              {invalid && <p className={s.alert} role="alert">Выберите почту или SMS.</p>}
              {option("requireCode", "Требовать код при входе")}
              <p>При изменении входа игрокам придётся подтвердить профиль заново. Сотрудники используют тестовые роли.</p>
            </fieldset>
            <fieldset disabled={busy}>
              <legend>Оплата</legend>
              <p>Игрок выберет доступный способ при оплате брони или места в игре.</p>
              {option("localPay", providers.local)}
              {option("yooKassa", providers.yookassa)}
              {option("tBank", providers.tbank)}
              {!draft.localPay && !draft.yooKassa && !draft.tBank &&
                <p className={s.alert} role="status">Новые оплаты будут приостановлены.</p>}
              <p>Возвраты пройдут через исходного провайдера, даже если его отключить.</p>
            </fieldset>
          </div>
          <div className={s.actions}>
            <button type="submit" className={c.primary} disabled={busy || invalid || !dirty}>Сохранить настройки</button>
            <button type="button" disabled={busy || !dirty} onClick={() => {
              setDraft(data.choices); setFeedback({ text: "Изменения отменены.", error: false }); saveKey.current = null;
            }}>Отменить изменения</button>
            <span>Версия {data.revision}</span>
          </div>
        </> : data.signedIn && !data.challenge ? <section className={s.panel}>
          <h2>{names[data.signedIn]} · вы вошли</h2>
          <p>Сеанс действует до 30 минут. Чтобы войти под другим именем, выйдите из профиля.</p>
          <div className={s.actions}>
            <a className={c.primary} href="/club" onClick={() => switchProfile(data.signedIn!)}>К расписанию</a>
            <button disabled={busy} type="button" onClick={() => void send("logout")}>Выйти</button>
          </div>
        </section> : data.challenge ?
          <fieldset disabled={busy}>
            <legend>Подтвердите вход</legend>
            <p>{names[actor]} · {channel === "sms" ? "SMS" : "Электронная почта"}</p>
            <div className={s.inbox}>Тестовый код <strong data-demo-code="">{data.inbox}</strong></div>
            <label className={s.field}>Код из шести цифр
              <input ref={digits} value={code} inputMode="numeric" name="code" autoComplete="one-time-code"
                type="text" required pattern="[0-9]{6}" maxLength={6} onChange={event => setCode(event.target.value)}/>
            </label>
            <p>Код действует 2 минуты. Доступно 5 попыток.</p>
            <div className={s.actions}>
              <button type="submit" className={c.primary}>Войти</button>
              <button type="button" onClick={() => void send("start")}>Новый код</button>
              <button type="button" onClick={() => void send("cancel")}>Отмена</button>
            </div>
          </fieldset> :
          data.players?.length === 0 ? <section className={s.panel}>
            <h2>Нет активных игроков</h2>
            <p>Администратор может восстановить профиль в разделе «Люди клуба».</p>
            <button type="button" disabled={busy} onClick={() => void send("read")}>Обновить</button>
          </section> : <fieldset disabled={busy}>
            <legend>Способ входа</legend>
            <label className={s.field}>Тестовый игрок
              <select value={actor} onChange={event => setActor(event.target.value as Player)}>
                {(data.players ?? (["player", "guest"] as const)).map(id => <option value={id} key={id}>{names[id]}</option>)}
              </select>
            </label>
            {(["email", "sms"] as const).map(method => draft[method] && <label key={method} className={s.item}>
              <input type="radio" name="channel" checked={channel === method} onChange={() => setChannel(method)}/>
              {method === "sms" ? "SMS" : "Электронная почта"}
            </label>)}
            <p>{draft.requireCode ? "Для записи нужен код. Он появится на следующем экране." :
              "Вход по коду доступен по желанию. В расписании можно сразу выбрать тестовую роль."}</p>
            <div className={s.actions}><button type="submit" className={c.primary}>Получить код</button></div>
          </fieldset>}
      </form>}
      {feedback && <div ref={message} className={feedback.error ? c.warning : c.success} tabIndex={-1} role="status">
        {feedback.text} {(!data || feedback.reload) && <button type="button" disabled={busy} onClick={() => void send("read")}>
          {data ? "Загрузить текущую версию" : "Повторить"}</button>}
      </div>}
      <p className={s.note}>Локальный стенд · {login ? "Все профили вымышлены. Письма и SMS остаются внутри стенда." :
        "Все провайдеры работают в режиме имитации. Сообщения не отправляются, деньги не списываются."}</p>
    </main>
  </div>;
}
