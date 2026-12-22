"use client";

import { useEffect, useRef, useState, type FormEvent } from "react";
import { Wordmark } from "../club-art";
import { day, period, price } from "../club-schedule";
import { requestClub, type Calendar } from "../contract";
import { roles } from "../use-calendar";
import c from "../club.module.css";
import s from "./play.module.css";

type Player = "player" | "guest";
type Actor = Player | "admin";
type Rules = { minimum: number; capacity: number; fee: number; cutoffMinutes: number;
  seats: { order: "fifo" | "manual"; minutes: number; rejoin: boolean } };
type Game = {
  id: string; revision: number; date: string; start: string; court: number; coach: boolean;
  terms: Rules; phase: "open" | "decision" | "running" | "cancelled" | "started"; deadline: string;
  count: number; waitingCount: number; registered: boolean; waiting: boolean; canRejoin: boolean;
  reserved: boolean; offer?: { id: string; until: string }; nominees?: Player[]; participants?: Player[]; refunds: number;
};
type Action = "create" | "join" | "leave" | "withdraw" | "decline" | "accept" | "wait" | "hold" | "cancel" | "invite";
type Choice = { action: Action; id?: string; revision?: number; offer?: string; nominee?: Player; fee?: number;
  terms?: Rules; date?: string; start?: string; court?: number; coach?: boolean; shortWindow?: boolean };
type Pending = { actor: Actor; run: string; command: Choice & { key: string } };
type Board = { run: string; board: Game[]; changed: string | null; key: string | null };
const pendingName = "migo.play.pending";
const names = { player: "Саша", guest: "Женя" };
const phases = { open: "Набор открыт", decision: "Ждём решения", running: "Игра состоится",
  cancelled: "Отменена", started: "Набор завершён" };
const messages = { busy: "Время или место уже занято. Обновите список.", denied: "Роль не может выполнить это действие.",
  stale: "Состав изменился или время истекло. Обновите список и проверьте условия.",
  invalid: "Проверьте время, минимум участников и параметры очереди.", reset: "Стенд перезапущен. Обновите список.",
  limit: "Слишком много игр для одной выборки." };
const stamp = (value: string) => day(value.slice(0, 10)) + ", " + value.slice(11, 16);

function NewGame({ calendar, apply }: { calendar: Calendar; apply: (choice: Choice) => void }) {
  const [date, setDate] = useState(calendar.days[1]);
  const [court, setCourt] = useState(1);
  const [coach, setCoach] = useState(false);
  const slots = calendar.slots.filter(t => t.date === date && t.court === court && (coach ? t.withCoach : t.available));
  function submit(e: FormEvent<HTMLFormElement>) {
    e.preventDefault();
    const form = new FormData(e.currentTarget);
    const number = (key: string) => Number(form.get(key));
    const terms: Rules = { minimum: number("minimum"), capacity: number("capacity"), fee: number("rubles") * 100,
      cutoffMinutes: number("cutoff") || 1, seats: { order: form.get("order") === "manual" ? "manual" : "fifo",
        minutes: number("minutes"), rejoin: form.has("rejoin") } };
    apply({ action: "create", date, start: String(form.get("start")), court, coach, terms, shortWindow: !number("cutoff") });
  }
  return <form className={s.form} onSubmit={submit}>
    <h2>Новая игра</h2>
    <div className={s.fields}>
      <label>День<select value={date} onChange={e => setDate(e.target.value)}>
        {calendar.days.map(d => <option value={d} key={d}>{day(d)}</option>)}
      </select></label>
      <label>Корт<select value={court} onChange={e => setCourt(Number(e.target.value))}>
        {[1,2,3].map(n => <option key={n} value={n}>Корт {n}</option>)}
      </select></label>
      <label className={s.check}><input type="checkbox" checked={coach}
        onChange={e => setCoach(e.target.checked)}/>С тренером · {calendar.coachName}</label>
      <label className={s.wide}>Время клуба<select required name="start">
        {slots.length ? slots.map(t => <option key={t.start} value={t.start}>{period(t.start)}</option>) :
          <option value="">Нет свободного времени</option>}
      </select></label>
      <label>Минимум<input name="minimum" type="number" min="1" max="100" required defaultValue="2"/></label>
      <label>Всего мест<input name="capacity" type="number" min="1" max="100" required defaultValue="4"/></label>
      <label className={s.wide}>За место, ₽<input name="rubles" type="number" min="0" max="1000000" required defaultValue="500"/></label>
      <label className={s.wide}>Проверка состава<select name="cutoff" defaultValue="60">
        <option value="60">За час до игры</option><option value="120">За два часа</option>
        <option value="1440">За сутки</option><option value="0">Тест · через минуту</option>
      </select></label>
    </div>
    <h3>Очередь на место</h3>
    <div className={s.fields}>
      <label className={s.wide}>Кому предложить<select name="order">
        <option value="fifo">Первому в очереди</option><option value="manual">Выберет администратор</option>
      </select></label>
      <label className={s.wide}>Минут на ответ<input type="number" name="minutes" min="1" max="1440" defaultValue="15" required/></label>
      <label className={s.check}><input type="checkbox" name="rejoin" defaultChecked/>Разрешить повторную заявку</label>
    </div>
    <p>При недоборе запись остановится до вашего решения.</p>
    <button className={s.primary} type="submit" disabled={!slots.length}>Создать игру</button>
  </form>;
}

function Match({ game: g, actor, apply }: { game: Game; actor: Actor; apply: (choice: Choice) => void }) {
  const { terms, phase } = g;
  const active = phase === "open" || phase === "running";
  const available = g.count < terms.capacity && !g.reserved && !g.waitingCount;
  const act = (action: Action, fields?: Partial<Choice>) => apply({ action, id: g.id, revision: g.revision, ...fields });
  const confirm = useRef<HTMLDialogElement>(null);
  return <article className={s.game} data-phase={phase}>
    <div className={c.line}><h2>{day(g.date)} · {period(g.start)}</h2><strong className={s.phase}>{phases[phase]}</strong></div>
    <p>Корт {g.court} · {g.coach ? "С тренером" : "Без тренера"} · {terms.fee ? price(terms.fee) + " за место" : "Бесплатно"}</p>
    <div className={s.capacity}>
      <span>Записались <b>{g.count} из {terms.capacity}</b></span>
      <span>Минимум <b>{terms.minimum}</b></span><span>В очереди <b>{g.waitingCount}</b></span>
    </div>
    {phase === "open" && <p>Проверка состава {stamp(g.deadline)}</p>}
    {active && <p>{terms.seats.order === "fifo" ? "По порядку заявки" : "Приглашает администратор"} ·
      на ответ до {terms.seats.minutes} мин</p>}
    {g.participants?.length ? <p>Играют {g.participants.map(id => names[id]).join(", ")}</p> : null}
    {phase === "decision" && <p>Игроков меньше минимума. Запись приостановлена до решения администратора.</p>}
    {g.refunds > 0 && <p className={s.refund}>Запрошен возврат {price(g.refunds)}. Подтверждения ещё нет.</p>}
    {actor === "admin" ? <>
      {phase === "decision" && <div className={s.actions}>
        <button className={s.primary} onClick={() => act("hold")}>Провести игру</button>
        <button onClick={() => confirm.current?.showModal()}>Отменить игру</button>
        <dialog ref={confirm} className={c.review} aria-label="Отменить игру">
          <h2>Отменить игру?</h2>
          <p>Корт{g.coach ? " и тренер освободятся" : " освободится"}. Для всех оплаченных мест будет запрошен полный тестовый возврат.</p>
          <div className={s.actions}><button onClick={() => confirm.current?.close()}>Назад</button>
            <button onClick={() => { confirm.current?.close(); act("cancel"); }}>Подтвердить отмену</button></div>
        </dialog>
      </div>}
      {active && !g.reserved && g.count < terms.capacity && terms.seats.order === "manual" &&
        g.nominees?.map(id => <button key={id} onClick={() => act("invite", { nominee: id })}>Пригласить · {names[id]}</button>)}
      {active && g.reserved && <p>Место предложено одному из игроков. Ожидается ответ.</p>}
    </> : active && <div className={s.actions}>
      {g.registered ? <><b>Вы в игре</b><button onClick={() => act("leave")}>Выйти из игры</button></> :
        g.offer ? <><b>Ваше место до {stamp(g.offer.until)}</b>
          <button className={s.primary} onClick={() => act("accept", { offer: g.offer!.id, fee: terms.fee })}>Принять приглашение</button>
          <button onClick={() => act("decline", { offer: g.offer!.id })}>Отказаться</button></> :
        g.waiting ? <><b>Вы в очереди</b><button onClick={() => act("withdraw")}>Выйти из очереди</button></> :
        available ? <button className={s.primary} onClick={() => act("join", { fee: terms.fee })}>
          {terms.fee ? "Записаться за " + price(terms.fee) : "Записаться бесплатно"}</button> :
        g.canRejoin ? <button onClick={() => act("wait")}>Встать в очередь</button> : <span>Повторная заявка закрыта</span>}
    </div>}
  </article>;
}

export default function Play() {
  const [actor, setActor] = useState<Actor>("player");
  const [data, setData] = useState<Board>();
  const [calendar, setCalendar] = useState<Calendar>();
  const [busy, setBusy] = useState(true);
  const [pending, setPending] = useState<Pending>();
  const [error, setError] = useState("");
  const [notice, setNotice] = useState("");
  const [volatile, setVolatile] = useState(false);
  const seq = useRef(0);
  const focus = useRef<HTMLDivElement>(null);
  const writing = useRef(false);

  async function load(role: Actor, attempt?: Pending) {
    if (writing.current) return;
    const serial = ++seq.current;
    setActor(role);
    setBusy(true);
    setError("");
    setNotice("");
    if (role !== actor) { setCalendar(undefined); setData(undefined); }
    if (attempt) {
      writing.current = true;
      setPending(attempt);
      try { sessionStorage.setItem(pendingName, JSON.stringify(attempt)); } catch { setVolatile(true); }
    }
    try {
      const response = await fetch("/club/play/data", {
        method: "POST", cache: "no-store", redirect: "error", headers: { "Content-Type": "application/json" },
        body: JSON.stringify(attempt ?? { actor: role }), signal: AbortSignal.timeout(10000),
      });
      if (response.status >= 500) throw new Error();
      const next = await response.json();
      if (seq.current !== serial) return;
      if (!response.ok) {
        if (!Object.hasOwn(messages, next?.error)) throw new Error();
        setError(messages[next.error as keyof typeof messages]);
        if (next.error === "denied" || next.error === "reset") { setData(undefined); setCalendar(undefined); }
      } else {
        if (!Array.isArray(next.board) || !next.run || next.key !== (attempt?.command.key ?? null) ||
            (attempt && (next.run !== attempt.run || !next.changed))) throw new Error();
        setData(next);
        if (attempt) setNotice("Изменения сохранены. Список обновлён.");
      }
      if (attempt) {
        setPending(undefined);
        try { sessionStorage.removeItem(pendingName); } catch { setVolatile(true); }
      }
      if (role === "admin" && response.ok) {
        try {
          const current = await requestClub("admin");
          if (current.run !== next.run || !current.calendar) throw new Error();
          if (seq.current === serial) setCalendar(current.calendar);
        } catch {
          if (seq.current === serial) {
            setCalendar(undefined);
            setError("Не удалось обновить свободное время. Обновите список.");
          }
        }
      }
    } catch {
      if (seq.current === serial) setError(attempt ? "Ответ не получен. Повтор выполнит действие, если оно ещё не прошло." :
        "Не удалось получить игры. Проверьте соединение и повторите запрос.");
    } finally {
      if (seq.current === serial) { setBusy(false); writing.current = false; }
    }
  }

  useEffect(() => {
    let saved: Pending | undefined;
    try {
      const old = JSON.parse(sessionStorage.getItem(pendingName) ?? "null");
      if (old?.command?.key && old.run && ["admin", "player", "guest"].includes(old.actor)) saved = old;
    } catch { setVolatile(true); }
    if (saved) {
      setActor(saved.actor);
      setPending(saved);
      setBusy(false);
      setError("Остался запрос без ответа. Повтор выполнит действие, если оно ещё не прошло.");
    } else void load("player");
    return () => { seq.current++; };
  }, []);

  useEffect(() => {
    if (!busy && (notice || error)) focus.current?.focus();
  }, [busy, notice, error]);

  function apply(choice: Choice) {
    if (!busy && data && !pending) void load(actor, { actor, run: data.run, command: { ...choice, key: crypto.randomUUID() } });
  }
  return <div className={c.club}>
    <header className={c.top}>
      <div className={c.brand}><Wordmark/><span>Тестовый клуб</span></div>
      <label className={c.role}><span>Сменить роль</span>
        <select name="role" aria-label="Сменить роль" value={actor} disabled={busy || !!pending}
          onChange={e => void load(e.target.value as Actor)}>
          {(["player","guest","admin"] as const).map(r => <option value={r} key={r}>{roles[r]}</option>)}
        </select>
      </label>
      <a href="/club" className={c.jump}>Расписание</a>
    </header>
    <main className={c.main} data-club-play="">
      <div className={s.intro}>
        <div><h1>Открытые игры</h1><p>Пиклбол · 60 минут · Время Новосибирска</p></div>
        <button disabled={busy || !!pending} onClick={() => void load(actor)}>Обновить</button>
      </div>
      {volatile && <p className={c.warning}>Хранилище недоступно. Дождитесь ответа перед закрытием вкладки.</p>}
      {busy ? <p role="status" className={c.progress}>Обновляем игры…</p> :
        (error || notice) && <div ref={focus} role="status" tabIndex={-1} className={error ? c.warning : c.success}>
          <p>{error || notice}</p>
          {error && <button onClick={() => void load(actor, pending)}>{pending ? "Повторить запрос" : "Обновить список"}</button>}
        </div>}
      {data && <fieldset className={s.layout} data-admin={actor === "admin"} disabled={busy || !!pending}
        aria-label="Игры клуба" data-play-ready="">
        <div className={s.list}>
          {!data.board.length && <div className={s.empty}>
            <h2>Пока нет открытых игр</h2>
            <p>{actor === "admin" ? "Выберите свободный час и настройте набор. Игра появится в расписании клуба." :
              "Когда клуб откроет набор, здесь можно будет занять место или встать в очередь."}</p>
            {actor !== "admin" && <button onClick={() => void load("admin")}>Перейти к созданию игры</button>}
          </div>}
          {data.board.map(game => <Match key={game.id} game={game} actor={actor} apply={apply}/>)}
        </div>
        {actor === "admin" && calendar && <NewGame calendar={calendar} apply={apply}/>}
      </fieldset>}
    </main>
    <footer className={c.footer}>Учебная запись с имитацией оплаты · Деньги не списываются</footer>
  </div>;
}
