"use client";

import { useContext, useEffect, useLayoutEffect, useRef, useState } from "react";
import { ChannelRules, DeviceLogin } from "./device";
import { usePathname } from "next/navigation";
import { Poster, Wordmark } from "../club-art";
import { clock } from "../club-schedule";
import { clubFetch } from "../contract";
import { Messengers } from "./messengers";
import { Recovery, RecoveryResult } from "./recovery";
import { Reissue } from "./reissue";
import { PersonalSessions } from "./sessions";
import { LoginSettings } from "./login-policy";
import { HistoryButton } from "./history";
import { roles, StaffContext, type Staff } from "./access";
import c from "../club.module.css";
import s from "./staff.module.css";

type Member = { person: number; role: Staff["actor"]; name: string; enabled: boolean; revision: number; self: boolean;
  hours?: number[]; scheduleVersion?: number };
const home = "/club/staff";
const newCodeLogin = "Код заменён. Войдите с новым личным кодом.";
const signedOutMessage = "Вы вышли из кабинета.";
const checkSessions = "Проверьте список входов. Откройте «Мои сеансы» заново.";
const checkSettings = "Проверьте правила входа. Откройте «Вход сотрудников» заново.";
const checkLinks = "Проверьте статус привязки. Откройте «Мессенджеры» заново.";
const publicPaths = ["/club", "/club/play", "/club/wait", "/club/login", "/club/channels"];
const sections = {
  owner: [["Тарифы кортов", "/club/tariffs"], ["Загрузка кортов", "/club/reports"],
    ["Начисления тренерам", "/club/coach-pay"],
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
  if (response.status === 409 && (await response.json()).error === "scheduled") throw new Error("scheduled");
  if (!response.ok) throw new Error(String(response.status));
  return response.json();
}

type Desk = "receipts" | "lessons";
const deskHints = {
  lessons: "Введите учебный код, чтобы выбрать занятие.",
  receipts: "Введите учебный код для доступа к своим квитанциям.",
};

function Login({ onLogin, message, desk }: {
  onLogin: (user: Staff) => void; message: string; desk?: Desk;
}) {
  const [notice, setNotice] = useState(message);
  const channelRules = useContext(ChannelRules);
  const [alternate, setAlternate] = useState(false);
  const [help, setHelp] = useState(false);
  const returnToCode = useRef(false);
  useEffect(() => {
    if (!alternate && returnToCode.current) {
      input.current?.focus();
      returnToCode.current = false;
    }
  }, [alternate]);
  const retryFocus = useRef(false);
  const assignment = useRef<HTMLSelectElement>(null);
  const [choices, setChoices] = useState<Staff["roles"]>();
  // Focus the new selector before a quick selection can move focus on to Submit.
  useLayoutEffect(() => { if (choices) assignment.current?.focus(); }, [choices]);
  const [busy, setBusy] = useState(false);
  const input = useRef<HTMLInputElement>(null);
  useEffect(() => { if (message) input.current?.focus(); }, [message]);
  useEffect(() => { if (retryFocus.current && !busy) input.current?.select(); }, [notice, busy]);

  function backToCode() {
    setHelp(false);
    input.current?.focus();
  }

  async function enter() {
    if (!input.current || busy) return;
    const code = input.current.value.trim();
    setBusy(true);
    setNotice("");
    try {
      const account = await send({ action: "login", code, assignment: assignment.current?.value || undefined });
      if (account.signedIn === false) {
        retryFocus.current = false;
        setChoices(account.roles);
        return;
      }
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
    <a className={c.skip} href={alternate ? "#device-title" : "#staff-code"}>{alternate ? "К подтверждению" : "К личному коду"}</a>
    <header className={c.top}>
      <div className={c.brand}><Wordmark/><span>Тестовый клуб</span></div>
      {!desk && <a href="/club/login">Вход для игрока</a>}
    </header>
    <main className={s.login}>
      <Poster staff multiVenue={!!desk} lessons={desk === "lessons"}/>
      {alternate ? <DeviceLogin onLogin={onLogin} back={() => {
        returnToCode.current = true;
        setAlternate(false);
      }}/> : <form className={s.form} method="post" action="/club/staff/data"
        onSubmit={event => { event.preventDefault(); void enter(); }} aria-busy={busy}>
        <h2>Вход для сотрудников</h2>
        <p id="staff-code-hint">{desk ? deskHints[desk] :
          "Введите последний выданный код. После замены код из файла доступа больше не действует."}</p>
        <label htmlFor="staff-code">Личный код</label>
        <input id="staff-code" name="code" ref={input} type="password" autoComplete="off" autoCapitalize="none"
          spellCheck={false} required readOnly={busy} maxLength={64} aria-describedby="staff-code-hint login-note"
          onChange={() => { setChoices(undefined); setNotice(""); }}/>
        {choices && <>
          <label htmlFor="login-assignment">Роль в клубе</label>
          <select ref={assignment} id="login-assignment" name="assignment" defaultValue="" required
            disabled={busy} aria-describedby="login-note">
            <option value="" disabled>Выберите роль</option>
            {choices.map(role => <option key={role} value={role}>{roles[role]}</option>)}
          </select>
        </>}
        {notice === newCodeLogin || notice === signedOutMessage
          ? <div id="login-note" role="status" className={s.codeUpdated}>{notice}</div>
          : <div id="login-note" role="alert" className={s.error}>{notice}</div>}
        <button type="submit" className={c.primary} disabled={busy}>{busy ? "Проверяем…" : "Войти"}</button>
        {channelRules.length>0 && <button type="button" disabled={busy} onClick={() => {
          setChoices(undefined);
          setNotice("");
          setHelp(false);
          setAlternate(true);
        }}>Войти через мессенджер</button>}
        {!desk && <div className={s.codeHelp} onKeyDown={event => {
          if (help && event.key === "Escape") { event.preventDefault(); backToCode(); }
        }}>
          <button type="button" aria-expanded={help} aria-controls="staff-help" disabled={busy}
            onClick={() => setHelp(!help)}>Потеряли код?</button>
          <div id="staff-help" hidden={!help}>
            <p>Обратитесь лично к владельцу клуба. После проверки он сможет выдать вам новый код. Не отправляйте коды в чат.</p>
            <p>Если на другом устройстве открыт кабинет и клуб разрешил восстановление, выберите там «Восстановить код» и ранее подтверждённый MAX или Telegram.</p>
            <p>Для профиля владельца оба способа недоступны.</p>
            <button type="button" disabled={busy} onClick={backToCode}>К вводу кода</button>
          </div>
        </div>}
        <small>Сеанс действует 30 минут. На общем устройстве выйдите из кабинета после работы.</small>
      </form>}
    </main>
  </div>;
}

function ChangeRole({ user, onChange }: { user: Staff; onChange: (account: Staff) => void }) {
  const dialog = useRef<HTMLDialogElement>(null);
  const input = useRef<HTMLInputElement>(null);
  const [notice, setNotice] = useState("");
  const [busy, setBusy] = useState(false);
  const [uncertain, setUncertain] = useState(false);
  const [opened, setOpened] = useState<Staff["roles"]>();
  const trigger = useRef<HTMLButtonElement>(null);
  const confirm = useRef<HTMLButtonElement>(null);
  // Finish checking the previous render before the first click can open
  // the dialog. A late mount effect would still see an empty role snapshot.
  useLayoutEffect(() => {
    if (busy) return;
    if (uncertain) { confirm.current?.focus(); return; }
    // A changed roster invalidates an idle draft only. A submitted switch
    // must keep its original target and recovery state until resolved.
    if (dialog.current?.open && opened?.join() !== user.roles?.join()) {
      dialog.current.close();
      (trigger.current ?? document.getElementById("staff-sections"))?.focus();
    } else if (notice) input.current?.select();
  }, [notice, busy, uncertain, opened, user.roles]);

  async function submit(form: HTMLFormElement) {
    if (busy) return;
    if (uncertain) { window.location.reload(); return; }
    const assignment = new FormData(form).get("assignment");
    setBusy(true);
    setNotice("");
    try {
      const account: Staff = await send({ action: "switch", assignment, code: input.current!.value.trim() });
      dialog.current?.close();
      onChange(account);
    } catch (error) {
      const status = error instanceof Error ? error.message : "";
      if (status === "403") setNotice("Роль недоступна или код не подошёл. Проверьте код и повторите попытку.");
      else if (status === "429") setNotice("Слишком много попыток. Попробуйте через минуту.");
      else {
        setUncertain(true);
        setNotice("Не удалось подтвердить смену роли. Обновите кабинет, чтобы проверить текущую роль.");
      }
    } finally { setBusy(false); }
  }

  return <>
    {user.roles && <button ref={trigger} className={s.change} aria-haspopup="dialog" onClick={() => {
      setNotice("");
      setOpened(user.roles);
      input.current?.form?.reset();
      dialog.current?.showModal();
    }}>Сменить роль</button>}
    <dialog ref={dialog} className={c.review} aria-labelledby="change-title"
      onCancel={event => { if (busy || uncertain) event.preventDefault(); }}
      onClose={event => {
        // A queued close event may arrive after an immediate keyboard reopen.
        if (event.currentTarget.open) return;
        setOpened(undefined);
        if (input.current) input.current.value = "";
      }}>
      <h2 id="change-title">Смена роли</h2>
      <p>{user.name} · {roles[user.actor]}</p>
      <form className={s.form} aria-busy={busy} onSubmit={event => {
        event.preventDefault();
        void submit(event.currentTarget);
      }}>
        <label htmlFor="next-assignment">Новая роль</label>
        <select id="next-assignment" name="assignment" disabled={busy || uncertain}>
          {(opened ?? user.roles)?.filter(role => role !== user.actor).map(role =>
            <option key={role} value={role}>{roles[role]}</option>)}
        </select>
        <label htmlFor="change-code">Личный код</label>
        <input ref={input} id="change-code" type="password" autoComplete="off" autoCapitalize="none"
          spellCheck={false} name="code" required maxLength={64} readOnly={busy || uncertain} aria-describedby="change-note"/>
        <small>В этом браузере роль изменится во всех вкладках. На других устройствах она сохранится.</small>
        <div id="change-note" className={s.error} role="alert">{notice}</div>
        <button ref={confirm} type="submit" className={c.primary} disabled={busy}>
          {busy ? "Проверяем…" : uncertain ? "Обновить кабинет" : "Подтвердить смену"}
        </button>
        {!uncertain && <button type="button" disabled={busy} onClick={() => dialog.current?.close()}>Отмена</button>}
      </form>
    </dialog>
  </>;
}

const weekdays = ["Понедельник", "Вторник", "Среда", "Четверг", "Пятница", "Суббота", "Воскресенье"];
const fromHours = Array.from({ length: 12 }, (_, i) => i + 9);

function SavedWeek({ hours }: { hours: number[] }) {
  return <>
    <p>Доступ тренера приостановлен. Время Новосибирска.</p>
    <dl className={s.savedWeek}>
      {weekdays.map((day, i) => {
        const from = hours[i * 2], until = hours[i * 2 + 1];
        return <div key={day}>
          <dt>{day}</dt>
          <dd>{from ? clock(from) + "–" + clock(until) : "Выходной"}</dd>
        </div>;
      })}
    </dl>
  </>;
}

function CoachWeek({ member, close }: { member: Member; close: (members?: Member[], refreshed?: boolean) => void }) {
  const [hours, setHours] = useState(member.hours!);
  const [notice, setNotice] = useState("");
  const [reload, setReload] = useState(false);
  const [busy, setBusy] = useState(false);
  const ref = useRef<HTMLDialogElement>(null);
  const message = useRef<HTMLParagraphElement>(null);
  useEffect(() => {
    const node = ref.current!;
    node.showModal();
    return () => node.close();
  }, []);
  useEffect(() => { if (notice) message.current?.focus(); }, [notice]);
  function dismiss(rows?: Member[]) {
    ref.current?.close();
    close(rows, reload);
  }
  function change(index: number, from: number, until: number) {
    const next = hours.slice();
    next[index] = from;
    next[index + 1] = from ? Math.max(from + 1, until || 21) : 0;
    setHours(next);
    setNotice("");
  }
  async function save() {
    if (busy || !member.enabled) return;
    setNotice("");
    setBusy(true);
    try {
      const data = await send(reload ? { action: "team" } : { action: "hours", role: member.role,
        person: member.person, revision: member.scheduleVersion, hours });
      dismiss(data.members);
    } catch (error) {
      const problem = error instanceof Error ? error.message : "";
      if (problem === "409") {
        setReload(true);
        setNotice("График изменился или сотрудник отключён. Обновите список и откройте график заново.");
      } else if (problem === "scheduled") {
        setNotice("На это время уже есть запись. Оставьте часы занятия в графике или сначала перенесите его.");
      } else setNotice("Не удалось подтвердить график. Проверьте соединение и повторите попытку.");
    } finally { setBusy(false); }
  }
  return <dialog ref={ref} className={c.review + " " + s.editor} aria-labelledby="week-title"
    onCancel={event => { event.preventDefault(); if (!busy) dismiss(); }}>
    <div className={c.line}>
      <h2 id="week-title">{member.enabled ? "Рабочая неделя" : "Сохранённый график"}</h2>
      <button className={c.close} aria-label="Закрыть" disabled={busy} onClick={() => dismiss()}>×</button>
    </div>
    <p><b>{member.name}</b></p>
    {!member.enabled ? <SavedWeek hours={hours}/> : <>
      <p>Время Новосибирска. График повторяется каждую неделю.</p>
      <div className={s.week}>
        {weekdays.map((day, i) => {
          const index = i * 2, from = hours[index], until = hours[index + 1];
          return <div key={day}>
            <b>{day}</b>
            <select name={"from-" + i} aria-label={day + " · Начало"} disabled={busy || reload} value={from}
              onChange={event => change(index, Number(event.target.value), until)}>
              <option value={0}>Выходной</option>
              {fromHours.map(h => <option key={h} value={h}>{clock(h)}</option>)}
            </select>
            {from > 0 && <select name={"until-" + i} aria-label={day + " · Конец"} disabled={busy || reload} value={until}
              onChange={event => change(index, from, Number(event.target.value))}>
              {fromHours.filter(h => h >= from).map(h => <option key={h} value={h+1}>{clock(h+1)}</option>)}
            </select>}
          </div>;
        })}
      </div>
      <p role="alert" tabIndex={-1} ref={message} className={s.error}>{notice}</p>
      <div className={c.operations}>
        <button disabled={busy} onClick={() => dismiss()}>Отмена</button>
        <button className={c.primary} disabled={busy || !reload && hours.every((h,i) => h === member.hours![i])}
          onClick={() => void save()}>{busy ? "Проверяем…" : reload ? "Обновить список" : "Сохранить график"}</button>
      </div>
    </>}
  </dialog>;
}

function Team({reissue,onDenied,user}:{reissue:boolean;onDenied:()=>void;user:Staff}) {
  const [reset,setReset] = useState<Member>();
  const [editing, setEditing] = useState<Member>();
  const [members, setMembers] = useState<Member[]>();
  const [query, setQuery] = useState("");
  const [role, setRole] = useState("");
  const [access, setAccess] = useState("");
  const search = useRef<HTMLInputElement>(null);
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
      if (member) setNotice(member.name + " · " + roles[member.role] + (member.enabled ? " · Доступ приостановлен. Все сеансы завершены."
        : " · Доступ восстановлен. Нужно войти заново."));
      else if (!signal) setNotice("Список сотрудников обновлён.");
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

  function filter(name: string, assignment: string, status: string) {
    action.current = null;
    setNotice("");
    setQuery(name);
    setRole(assignment);
    setAccess(status);
  }

  const words = query.toLowerCase().trim().split(/\s+/);
  const visible = members?.filter(member =>
    (!role || member.role === role) &&
    (!access || member.enabled === (access === "active")) &&
    words.every(word => member.name.toLowerCase().includes(word)));
  const locked = busy || !!confirm;

  return <section className={s.team} aria-labelledby="team-heading" aria-busy={busy}>
    <h2 id="team-heading">Сотрудники</h2>
    <p ref={result} tabIndex={-1} role="status">{busy ? "Проверяем доступ…" : notice}</p>
    {!members && !busy && <button onClick={() => void load()}>Обновить список</button>}
    {members && visible && <>
      <div className={s.teamFilters} role="search" aria-label="Поиск сотрудников">
        <label>Имя или фамилия
          <input ref={search} type="search" autoComplete="off" disabled={locked} value={query}
            onChange={event => filter(event.target.value, role, access)}/>
        </label>
        <label>Роль
          <select value={role} disabled={locked} onChange={event => filter(query, event.target.value, access)}>
            <option value="">Все роли</option>
            {Object.entries(roles).map(([id, label]) => <option key={id} value={id}>{label}</option>)}
          </select>
        </label>
        <label>Доступ
          <select value={access} disabled={locked} onChange={event => filter(query, role, event.target.value)}>
            <option value="">Любой</option>
            <option value="active">Есть доступ</option>
            <option value="paused">Приостановлен</option>
          </select>
        </label>
        <button type="button" disabled={locked || !(query || role || access)}
          onClick={() => { filter("", "", ""); search.current?.focus(); }}>Сбросить</button>
      </div>
      <p className={s.teamCount} aria-live="polite" aria-atomic="true">
        {visible.length ? `Назначения · ${visible.length} из ${members.length}` : "Совпадений нет. Измените условия поиска."}
      </p>
    </>}
    {members && !!visible?.length && <ul>{visible.map(member => <li key={member.person + member.role}>
      <div><b>{member.name}{member.self ? " · Вы" : ""}</b><span>{roles[member.role]}</span>
        {reissue && !member.self && member.enabled && member.role!=="owner" &&
          <button type="button" className={s.edit} disabled={busy || !!confirm} aria-haspopup="dialog"
            aria-label={"Перевыпустить код · "+member.name+" · "+roles[member.role]}
            onClick={event=>{action.current=event.currentTarget;setReset(member);}}>
            Перевыпустить код
          </button>}
        {member.role === "coach" && member.hours && <button className={s.edit} disabled={locked}
          aria-label={(member.enabled ? "Рабочий график · " : "Сохранённый график · ") + member.name} aria-haspopup="dialog"
          onClick={event => { action.current = event.currentTarget; setNotice(""); setEditing(member); }}>
          {member.enabled ? "Рабочий график" : "Сохранённый график"}
        </button>}
        <HistoryButton key={user.view} user={user} member={member} disabled={locked}/>
      </div>
      <strong className={member.enabled ? s.active : s.paused}>{member.enabled ? "Есть доступ" : "Приостановлен"}</strong>
      {confirm === member && <div className={s.confirm}>
        <p>{member.enabled ? `Завершить сеансы в роли «${roles[member.role]}» и приостановить этот доступ?`
          : `Восстановить доступ в роли «${roles[member.role]}»? Старые сеансы останутся закрыты.`}</p>
        <button ref={cancel} disabled={busy} onClick={() => setConfirm(undefined)}>Отмена</button>
        <button className={member.enabled ? c.danger : c.primary} disabled={busy}
          onClick={() => void load(member)}>{member.enabled ? "Завершить сеансы" : "Вернуть доступ"}</button>
      </div>}
      {!member.self && <button style={confirm === member ? { display: "none" } : undefined}
        disabled={busy || !!confirm} aria-label={
        (member.enabled ? "Приостановить доступ" : "Восстановить доступ") + " · " + member.name +
          (members.some(other => other !== member && other.name === member.name) ? " · " + roles[member.role] : "")}
        onClick={event => { action.current = event.currentTarget; setNotice(""); setConfirm(member); }}>
        {member.enabled ? "Приостановить" : "Восстановить"}
      </button>}
    </li>)}</ul>}
    {reset && <Reissue member={reset} onDenied={onDenied} close={()=>{
      setReset(undefined);
      action.current?.focus();
    }}/>}
    {editing && <CoachWeek member={editing} close={(rows, refreshed) => {
      if (rows) {
        setMembers(rows);
        setNotice(refreshed ? "Список сотрудников обновлён." : editing.name + " · График сохранён.");
      }
      setEditing(undefined);
      if (!rows) action.current?.focus();
    }}/>}
  </section>;
}

export default function StaffShell({ children, desk }: { children: React.ReactNode; desk?: Desk }) {
  const path = usePathname();
  const [user, setUser] = useState<Staff | null>();
  const [notice, setNotice] = useState("");
  const [offline, setOffline] = useState(false);
  const [busy, setBusy] = useState(false);
  const heading = useRef<HTMLHeadingElement>(null);
  const focusDashboard = useRef(false);
  const rechecking = useRef<{view:string; message:string} | null>(null);
  const replacing = useRef(false);
  const [replacement,setReplacement] = useState<string>();
  const broadcast = useRef<BroadcastChannel | null>(null);
  const announce = () => broadcast.current?.postMessage("refresh");

  useEffect(() => {
    const controller = new AbortController();
    const { signal } = controller;
    // A visibility check, a sibling tab and the timer can all overlap.
    // Even when the newest reply matches the page it supersedes older replies.
    let latest = 0;
    async function check() {
      if (replacing.current || (document.hidden && user !== undefined)) return;
      const reading = ++latest;
      try {
        const current: Staff = await send({ action: "current" }, signal);
        if (signal.aborted || reading !== latest || replacing.current) return;
        if (user === undefined) {
          if (rechecking.current) {
            const previous = rechecking.current;
            rechecking.current = null;
            setNotice(previous.view===current.view ? previous.message : "Кабинет изменился. Проверьте текущую роль.");
            focusDashboard.current = true;
          }
          setUser(current);
        } else if (user?.view !== current.view) window.location.replace(home);
        else if (user.roles?.join() !== current.roles?.join()) setUser(current);
      } catch (error) {
        if (signal.aborted || reading !== latest || replacing.current) return;
        if (error instanceof Error && error.message === "403") {
          if (user || rechecking.current) setNotice("Сеанс завершён. Войдите снова.");
          rechecking.current = null;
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

  // Set initial focus before paint so a quick first action keeps its target.
  useLayoutEffect(() => {
    if (user && focusDashboard.current) {
      heading.current?.focus();
      focusDashboard.current = false;
    }
  }, [user]);

  function recheckAccess(message: string) {
    // Drop the private view and draft first. A sibling tab may have switched
    // roles, so read the current assignment before deciding to show login.
    if (!user) return;
    rechecking.current = { view:user.view, message };
    setUser(undefined);
  }

  function signedIn(account: Staff) {
    focusDashboard.current = true;
    setNotice("");
    setUser(account);
    announce();
  }

  async function logout() {
    setBusy(true);
    try {
      await send({ action: "logout" });
      announce();
      setUser(null);
      setNotice(desk ? signedOutMessage : "");
    } catch { setNotice("Не удалось подтвердить выход. Повторите попытку."); }
    finally { setBusy(false); }
  }

  if (replacement!==undefined) return <RecoveryResult code={replacement} close={()=>{
    setReplacement(undefined);
    replacing.current=false;
    setNotice(replacement ? newCodeLogin : "Если код изменился, обратитесь к владельцу клуба.");
  }}/>;

  if (offline || user === undefined) return <div className={c.club}>
    <main className={c.main}><p role="status">{offline ? "Не удалось проверить доступ." : "Проверяем доступ…"}</p>
      {offline && <button onClick={() => window.location.reload()}>Повторить</button>}</main>
  </div>;

  if (!user && (desk || !publicPaths.includes(path) || notice)) return <Login message={notice} desk={desk}
    onLogin={signedIn}/>;

  const section = desk === "lessons" ? ["Выбор занятия", "/club/staff/lessons"] : ["Мои квитанции", "/club/staff/receipts"];
  const links = desk ? (user?.actor === "admin" ? [section] : []) :
    user ? sections[user.actor] : [];
  const available = links.some(([, url]) => url === path);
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
            <p>{roles[user.actor]} · {desk ? "Учебный клуб" : "Новосибирск"}</p>
            <h1 tabIndex={-1} ref={heading}>{user.name}</h1>
            <div className={s.personal}>
              <ChangeRole key={user.view} user={user} onChange={signedIn}/>
              {user.personalDevices && <PersonalSessions key={"sessions-"+user.view} user={user}
                onDenied={()=>recheckAccess(checkSessions)} onOpen={()=>{ if (notice===checkSessions) setNotice(""); }}/>}
              {user.simulatedChannels && <Messengers key={"links-"+user.view} user={user} onDenied={()=>recheckAccess(checkLinks)}
                onOpen={() => { if (notice === checkLinks) setNotice(""); }}/>}
              {user.staffRecovery && <Recovery key={"recovery-"+user.view} user={user}
                onDenied={()=>recheckAccess("Проверьте доступ и правила восстановления кода.")}
                onBusy={active=>{replacing.current=active;}}
                onDone={code=>{
                  announce();
                  setUser(null);
                  setReplacement(code);
                }}/>}
              {!desk && <HistoryButton key={"history-"+user.view} user={user}/>}
              {user.actor==="owner" && user.simulatedChannels && <LoginSettings key={"policy-"+user.view}
                onDenied={()=>recheckAccess(checkSettings)} onOpen={()=>{ if (notice===checkSettings) setNotice(""); }}/>}
            </div>
            {notice && <p role="alert">{notice}</p>}
          </div>
          <nav id="staff-sections" tabIndex={-1} className={s.links} aria-label="Разделы клуба">
            {links.map(([label, url]) => <a key={url} href={url}>{label}<span aria-hidden="true">↗</span></a>)}
          </nav>
          {user.actor === "owner" && <Team user={user} reissue={!!user.staffReissue}
            onDenied={()=>recheckAccess("Проверьте состояние сотрудника перед повторным перевыпуском кода.")}/>}
        </main>
      </div> : children}
    </div>
  </StaffContext.Provider>;
}
