"use client";

import { StaffHeader, useStaff } from "../staff/access";
import { clubFetch } from "../contract";
import { NoticeDesk } from "./notice-desk";

import { useEffect, useRef, useState } from "react";
import { useAccessChange } from "../access-change";
import { Wordmark } from "../club-art";
import c from "../club.module.css";
import s from "../settings/options.module.css";

const roles = { player: "Игрок · Саша", guest: "Игрок · Женя", admin: "Администратор", owner: "Владелец" };
const channels = { telegram: "Telegram", max: "MAX" };
const outcomes = { off: "Отключён", delivered: "Доставлено", failed: "Отказ", unknown: "Результат неизвестен" };
type Role = keyof typeof roles;
type Channel = keyof typeof channels;
type Mode = keyof typeof outcomes | "allow";
type Plan = Record<Channel, Mode> & { preferred: Channel; revision: number; cardVersion: number };
type State = { run: string; plan: Plan; available: Record<Channel, boolean> };
type Notice = { text: string; action?: "refresh" | "retry" | "login" };

export default function Channels({ initial: suggested }: { initial: Role }) {
  const staff = useStaff();
  const initial = staff?.actor === "admin" || staff?.actor === "owner" ? staff.actor
    : staff === null && suggested !== "guest" ? "player" : suggested;
  const [actor, setActor] = useState(initial);
  const [data, setData] = useState<State>();
  const [draft, setDraft] = useState<Plan>();
  const [notice, setNotice] = useState<Notice>();
  const [busy, setBusy] = useState(true);
  const request = useRef(0);
  const feedback = useRef<HTMLDivElement>(null);
  const saveKey = useRef<string | null>(null);
  const owner = actor === "owner";
  const dirty = draft && data && (draft.telegram !== data.plan.telegram || draft.max !== data.plan.max ||
    draft.preferred !== data.plan.preferred);
  const disabled = busy || !!notice?.action;

  async function send(role: Role, save = false, refresh = false) {
    const id = ++request.current;
    setBusy(true);
    setNotice(undefined);
    try {
      const response = await clubFetch("/club/channels/data", {
        method: "POST", cache: "no-store", redirect: "error", signal: AbortSignal.timeout(10000),
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify(save ?
          { action: "save", actor: role, run: data?.run, key: saveKey.current ??= crypto.randomUUID(), ...draft } :
          { action: "read", actor: role }),
      });
      const value = await response.json();
      if (id !== request.current) return;
      if (response.status === 403) {
        setData(undefined); setDraft(undefined); saveKey.current = null;
        setNotice({ action: "login", text: "Доступ ограничен. Проверьте профиль и условия входа." });
        return;
      }
      if (response.status === 409 || response.status === 400) {
        saveKey.current = null;
        setNotice({ action: "refresh", text: "Не удалось сохранить выбор. Загрузите текущие настройки и проверьте их." });
        return;
      }
      const result: State = value;
      if (!response.ok || !result.run || !result.plan?.revision || !result.available) throw new Error();
      saveKey.current = null;
      setData(result);
      setDraft(result.plan);
      if (save) setNotice({text: "Запрос обработан. Текущая версия " + result.plan.revision + "."});
      else if (refresh) setNotice({text: "Настройки обновлены."});
    } catch {
      if (id === request.current) setNotice({ action: save ? "retry" : "refresh",
        text: save ? "Ответ потерян. Повторите тот же запрос для проверки." : "Не удалось загрузить настройки." });
    } finally { if (id === request.current) setBusy(false); }
  }

  useEffect(() => {
    void send(initial);
    return () => { request.current++; };
  }, [initial]);
  useEffect(() => { if (!busy && notice) feedback.current?.focus(); }, [busy, notice]);
  useAccessChange(kind => {
    if (owner || (actor === "admin" && kind === "access")) return;
    request.current++;
    saveKey.current = null;
    setBusy(false); setData(undefined); setDraft(undefined);
    setNotice({action: "refresh", text: "Доступ изменился. Обновите настройки профиля."});
  });

  function change(plan: Plan) {
    setDraft(plan);
    setNotice(undefined);
    saveKey.current = null;
  }

  return <div className={c.club}>
    <a className={c.skip} href="#preferences">К настройкам</a>
    {staff ? <StaffHeader user={staff}/> : <header className={c.top}>
      <div className={c.brand}><Wordmark/><span>Тестовый клуб</span></div>
      <label className={c.role}><span>Сменить роль</span>
        <select name="role" aria-label="Сменить роль" value={actor} disabled={busy || !!dirty}
          onChange={event => {
            const next = event.target.value as Role;
            setActor(next); setData(undefined); setDraft(undefined); void send(next);
          }}>
          {Object.entries(roles).filter(([id]) => staff !== null || id === "player" || id === "guest").map(([id, name]) => <option value={id} key={id}>{name}</option>)}
        </select>
      </label>
      <a className={c.jump} href="/club">Расписание</a>
      <a className={c.jump} href={owner ? "/club/settings" : "/club/login"}>{owner ? "Настройки клуба" : "Вход"}</a>
    </header>}
    <main className={s.channels} aria-busy={busy} id="preferences" tabIndex={-1}>
      <div className={s.heading}>
        <p>{owner ? "Параметры клуба" : roles[actor]}</p>
        <h1>Каналы уведомлений</h1>
      </div>
      <p className={s.disclaimer}>Сообщения остаются в MiGO. Telegram и MAX работают в режиме имитации.</p>
      {busy && !data && <p role="status">Загружаем настройки…</p>}
      {draft && data && <form data-channels-ready="" onSubmit={event => {
        event.preventDefault();
        if (dirty && !disabled) void send(actor, true);
      }}>
        <div className={s.grid}><fieldset disabled={disabled}>
          <legend>{owner ? "Ответы каналов" : staff?.actor === "admin" ? "Разрешения для администраторов" : "Мои разрешения"}</legend>
          {staff?.actor === "admin" && <p>Эта настройка общая для администраторов площадки.</p>}
          <p>{owner ? "Выберите тестовый ответ каждого канала для новых уведомлений." :
            "Включите каналы, в которые можно дублировать сообщения о записях, играх и возвратах."}</p>
          {(Object.keys(channels) as Channel[]).map(id => owner ?
            <label key={id} className={s.field}>{channels[id]}
              <select name={id} value={draft[id]} onChange={event => change({...draft, [id]: event.target.value})}>
                {Object.entries(outcomes).map(([key, title]) => <option key={key} value={key}>{title}</option>)}
              </select>
            </label> :
            <label key={id} className={s.item}>
              <input name={id} type="checkbox" checked={draft[id] === "allow"}
                disabled={!data.available[id] && draft[id] !== "allow"}
                onChange={event => change({...draft, [id]: event.target.checked ? "allow" : "off"})}/>
              {channels[id]}{!data.available[id] && " · отключён клубом"}
            </label>
          )}
          {!owner && draft.telegram === "allow" && draft.max === "allow" && <label className={s.field}>
            Сначала отправить в
            <select name="preferred" value={draft.preferred} onChange={event =>
              change({...draft, preferred: event.target.value as Channel})}>
              <option value="telegram">Telegram</option><option value="max">MAX</option>
            </select>
          </label>}
          <p>Резервный канал используется только при подтверждённом отказе. Если результат неизвестен, повторной отправки нет.</p>
        </fieldset></div>
        <div className={s.actions}>
          <button type="submit" className={c.primary} disabled={!dirty || disabled}>{busy ? "Сохраняем…" : "Сохранить"}</button>
          {dirty && <button type="button" disabled={disabled} onClick={() => { change(data.plan); setNotice({text: "Изменения отменены."}); }}>Отменить изменения</button>}
          {!dirty && <button type="button" disabled={disabled} onClick={() => void send(actor, false, true)}>Обновить</button>}
          <span>Версия {data.plan.revision}</span>
        </div>
      </form>}
      {notice && <div ref={feedback} role="status" tabIndex={-1} className={notice.action ? c.warning : c.success}>
        {notice.text}
        {notice.action && <button type="button" disabled={busy} onClick={() => void send(actor, notice.action === "retry", true)}>
          {notice.action === "retry" ? "Повторить запрос" : "Загрузить заново"}</button>}
      </div>}
      <p className={s.note}>Результаты видны в расписании. Нажмите «Обновить» и раскройте «Уведомления клуба».</p>
      {staff && (staff.actor === "owner" || staff.actor === "admin") &&
        <NoticeDesk key={staff.view} actor={staff.actor} view={staff.view}/>}
    </main>
  </div>;
}
