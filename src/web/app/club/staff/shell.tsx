"use client";

import { useEffect, useRef, useState } from "react";
import { usePathname } from "next/navigation";
import { Poster, Wordmark } from "../club-art";
import { clubFetch } from "../contract";
import { roles, StaffContext, type Staff } from "./access";
import c from "../club.module.css";
import s from "./staff.module.css";

type Member = { person: number; role: Staff["actor"]; name: string; enabled: boolean; revision: number; self: boolean };
const home = "/club/staff";
const publicPaths = ["/club", "/club/play", "/club/wait", "/club/login", "/club/channels"];
const sections = {
  owner: [["Тарифы кортов", "/club/tariffs"], ["Загрузка кортов", "/club/reports"],
    ["Люди клуба", "/club/people"], ["Настройки клуба", "/club/settings"], ["Уведомления", "/club/channels"]],
  admin: [["Расписание", "/club"], ["Люди клуба", "/club/people"], ["Тарифы кортов", "/club/tariffs"],
    ["Открытые игры", "/club/play"], ["Очередь на корт", "/club/wait"], ["Уведомления", "/club/channels"]],
  coach: [["Мои тренировки", "/club"]],
  finance: [["Сверка платежей", "/club/reports"]],
};

async function send(body: object, signal?: AbortSignal) {
  const response = await clubFetch("/club/staff/data", {
    method: "POST", cache: "no-store", redirect: "error", headers: { "Content-Type": "application/json" },
    body: JSON.stringify(body), signal: signal ? AbortSignal.any([signal, AbortSignal.timeout(10000)]) : AbortSignal.timeout(10000),
  });
  if (!response.ok) throw new Error(String(response.status));
  return response.json();
}

function Login({ onLogin, message }: { onLogin: (user: Staff) => void; message: string }) {
  const [notice, setNotice] = useState(message);
  const retryFocus = useRef(false);
  const [busy, setBusy] = useState(false);
  const input = useRef<HTMLInputElement>(null);
  useEffect(() => { if (retryFocus.current && !busy) input.current?.select(); }, [notice, busy]);

  async function enter() {
    if (!input.current || busy) return;
    const code = input.current.value.trim();
    setBusy(true);
    setNotice("");
    try {
      const account = await send({ action: "login", code });
      onLogin(account);
    } catch (error) {
      const status = error instanceof Error ? error.message : "";
      setNotice(status === "403" ? "Код не подошёл или доступ приостановлен. Проверьте код и повторите вход."
        : status === "429" ? "Слишком много попыток. Попробуйте через минуту."
        : "Нет ответа от клуба. Проверьте соединение и повторите вход.");
      retryFocus.current = true;
    } finally { setBusy(false); }
  }

  return <div className={c.club}>
    <a className={c.skip} href="#staff-code">К личному коду</a>
    <header className={c.top}>
      <div className={c.brand}><Wordmark/><span>Тестовый клуб</span></div>
      <a href="/club/login">Вход для игрока</a>
    </header>
    <main className={s.login}>
      <Poster staff/>
      <form className={s.form} onSubmit={event => { event.preventDefault(); void enter(); }} aria-busy={busy}>
        <h2>Вход для сотрудников</h2>
        <p>Скопируйте свой код из файла доступа к этому запуску клуба.</p>
        <label htmlFor="staff-code">Личный код</label>
        <input id="staff-code" name="code" ref={input} type="password" autoComplete="off" autoCapitalize="none"
          spellCheck={false} required readOnly={busy} maxLength={64} aria-describedby="login-note"/>
        <div id="login-note" role="alert" className={s.error}>{notice}</div>
        <button type="submit" className={c.primary} disabled={busy}>{busy ? "Проверяем…" : "Войти"}</button>
        <small>Сеанс действует 30 минут. На общем устройстве выйдите из кабинета после работы.</small>
      </form>
    </main>
  </div>;
}

function Team() {
  const [members, setMembers] = useState<Member[]>();
  const [confirm, setConfirm] = useState<Member>();
  const [notice, setNotice] = useState("");
  const [busy, setBusy] = useState(true);
  const action = useRef<HTMLButtonElement | null>(null);
  const cancel = useRef<HTMLButtonElement>(null);
  const result = useRef<HTMLParagraphElement>(null);
  useEffect(() => {
    if (confirm) cancel.current?.focus();
    else if (notice) result.current?.focus();
    else action.current?.focus();
  }, [confirm, notice]);

  async function load(member?: Member, signal?: AbortSignal) {
    setBusy(true);
    setNotice("");
    try {
      const data = await send(member ? { action: "access", role: member.role, person: member.person,
        revision: member.revision, enabled: !member.enabled } : { action: "team" }, signal);
      if (signal?.aborted) return;
      setMembers(data.members);
      if (member) setNotice(member.name + (member.enabled ? " · Доступ приостановлен. Все сеансы завершены."
        : " · Доступ восстановлен. Нужно войти заново."));
    } catch {
      if (!signal?.aborted) {
        setMembers(undefined);
        setNotice("Не удалось подтвердить состояние доступа. Обновите список перед следующим действием.");
      }
    } finally {
      if (!signal?.aborted) { setBusy(false); setConfirm(undefined); }
    }
  }

  useEffect(() => {
    const controller = new AbortController();
    void load(undefined, controller.signal);
    return () => controller.abort();
  }, []);

  return <section className={s.team} aria-labelledby="team-heading" aria-busy={busy}>
    <h2 id="team-heading">Сотрудники</h2>
    <p ref={result} tabIndex={-1} role="status">{busy ? "Проверяем доступ…" : notice}</p>
    {!members && !busy && <button onClick={() => void load()}>Обновить список</button>}
    {members && <ul>{members.map(member => <li key={member.person + member.role}>
      <div><b>{member.name}{member.self ? " · Вы" : ""}</b><span>{roles[member.role]}</span></div>
      <strong className={member.enabled ? s.active : s.paused}>{member.enabled ? "Есть доступ" : "Приостановлен"}</strong>
      {confirm === member && <div className={s.confirm}>
        <p>{member.enabled ? "Завершить все сеансы сотрудника и приостановить доступ?"
          : "Восстановить доступ по личному коду? Старые сеансы останутся закрыты."}</p>
        <button ref={cancel} disabled={busy} onClick={() => setConfirm(undefined)}>Отмена</button>
        <button className={member.enabled ? c.danger : c.primary} disabled={busy}
          onClick={() => void load(member)}>{member.enabled ? "Завершить сеансы" : "Вернуть доступ"}</button>
      </div>}
      {!member.self && <button style={confirm === member ? { display: "none" } : undefined}
        disabled={busy || !!confirm} aria-label={
        (member.enabled ? "Приостановить доступ" : "Восстановить доступ") + " · " + member.name}
        onClick={event => { action.current = event.currentTarget; setNotice(""); setConfirm(member); }}>
        {member.enabled ? "Приостановить" : "Восстановить"}
      </button>}
    </li>)}</ul>}
  </section>;
}

export default function StaffShell({ children }: { children: React.ReactNode }) {
  const path = usePathname();
  const [user, setUser] = useState<Staff | null>();
  const [notice, setNotice] = useState("");
  const [offline, setOffline] = useState(false);
  const [busy, setBusy] = useState(false);
  const heading = useRef<HTMLHeadingElement>(null);
  const justSignedIn = useRef(false);
  const broadcast = useRef<BroadcastChannel | null>(null);
  const announce = () => broadcast.current?.postMessage("refresh");

  useEffect(() => {
    const controller = new AbortController();
    const { signal } = controller;
    async function check() {
      if (document.hidden && user !== undefined) return;
      try {
        const current: Staff = await send({ action: "current" }, signal);
        if (signal.aborted) return;
        if (user === undefined) setUser(current);
        else if (user?.view !== current.view) window.location.replace(home);
      } catch (error) {
        if (signal.aborted) return;
        if (error instanceof Error && error.message === "403") {
          if (user) setNotice("Сеанс завершён. Войдите снова.");
          setUser(null);
        } else setOffline(true);
      }
    }
    const refresh = () => { void check(); };
    const channel = "BroadcastChannel" in window ? new BroadcastChannel("migo.staff") : null;
    broadcast.current = channel;
    if (channel) channel.onmessage = refresh;
    if (user === undefined) refresh();
    const timer = user ? window.setInterval(refresh, 30000) : undefined;
    const restore = (event: PageTransitionEvent) => { if (event.persisted) refresh(); };
    window.addEventListener("pageshow", restore);
    document.addEventListener("visibilitychange", refresh);
    return () => {
      controller.abort();
      window.clearInterval(timer);
      broadcast.current = null;
      channel?.close();
      window.removeEventListener("pageshow", restore);
      document.removeEventListener("visibilitychange", refresh);
    };
  }, [user]);

  useEffect(() => { if (user && justSignedIn.current) heading.current?.focus(); }, [user]);

  async function logout() {
    setBusy(true);
    try {
      await send({ action: "logout" });
      announce();
      setUser(null);
      setNotice("");
    } catch { setNotice("Не удалось подтвердить выход. Повторите попытку."); }
    finally { setBusy(false); }
  }

  if (offline || user === undefined) return <div className={c.club}>
    <main className={c.main}><p role="status">{offline ? "Не удалось проверить доступ." : "Проверяем доступ…"}</p>
      {offline && <button onClick={() => window.location.reload()}>Повторить</button>}</main>
  </div>;

  if (!user && (!publicPaths.includes(path) || notice)) return <Login message={notice}
    onLogin={account => { justSignedIn.current = true; setNotice(""); setUser(account); announce(); }}/>;

  const available = user ? sections[user.actor].some(([, url]) => url === path) : true;
  return <StaffContext.Provider value={user}>
    <div data-staff-view={user?.view}>
      {user && !available ? <div className={c.club}>
        <a className={c.skip} href="#staff-sections">К разделам клуба</a>
        <header className={c.top}>
          <div className={c.brand}><Wordmark/><span>Тестовый клуб</span></div>
          <button onClick={() => void logout()} disabled={busy}>{busy ? "Выходим…" : "Выйти"}</button>
        </header>
        <main className={s.dashboard}>
          <div className={s.intro}>
            <p>{roles[user.actor]} · Новосибирск</p>
            <h1 tabIndex={-1} ref={heading}>{user.name}</h1>
            {notice && <p role="alert">{notice}</p>}
          </div>
          <nav id="staff-sections" tabIndex={-1} className={s.links} aria-label="Разделы клуба">
            {sections[user.actor].map(([label, url]) => <a key={url} href={url}>{label}<span aria-hidden="true">↗</span></a>)}
          </nav>
          {user.actor === "owner" && <Team/>}
        </main>
      </div> : children}
    </div>
  </StaffContext.Provider>;
}
