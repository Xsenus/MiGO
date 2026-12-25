"use client";

import { StaffHeader, useStaff } from "../staff/access";
import { clubFetch } from "../contract";

import { useEffect, useRef, useState, type FormEvent } from "react";
import { Wordmark } from "../club-art";
import { day, period, price } from "../club-schedule";
import { requestClub, type Calendar, type Provider } from "../contract";
import { useAccessChange } from "../access-change";
import { Payment } from "../payment";
import { roles, usePendingNavigation } from "../use-calendar";
import { LineCard, NewLine, QueueFields, names, stamp, readPolicy,
  type Accept, type Actor, type Line, type Player, type Policy } from "./queue";
import c from "../club.module.css";
import s from "./play.module.css";

type Rules = { minimum: number; capacity: number; fee: number; cutoffMinutes: number; seats: Policy };
type Game = {
  id: string; revision: number; date: string; start: string; court: number; coach: boolean;
  terms: Rules; phase: "open" | "decision" | "running" | "cancelled" | "started"; deadline: string;
  count: number; waitingCount: number; registered: boolean; waiting: boolean; canRejoin: boolean;
  reserved: boolean; offer?: { id: string; until: string }; nominees?: Player[]; participants?: Player[]; refunds: number;
  refunded: number;
};
type Action = "create" | "join" | "leave" | "withdraw" | "decline" | "accept" | "wait" | "hold" | "cancel" | "invite";
type Choice = { action: Action; id?: string; revision?: number; offer?: string; nominee?: Player; fee?: number; provider?: Provider;
  terms?: Rules; policy?: Policy; date?: string; start?: string; court?: number; coach?: boolean; shortWindow?: boolean } | Accept;
type Pending = { actor: Actor; run: string; command: Choice & { key: string } };
type Board = { run: string; providers?: Provider[]; board: (Game | Line)[]; changed: string | null; key: string | null };
const phases = { open: "Набор открыт", decision: "Ждём решения", running: "Игра состоится",
  cancelled: "Отменена", started: "Набор завершён" };
const messages = { busy: "Время или место уже занято. Обновите список.", denied: "Доступ ограничен. Подтвердите профиль в разделе «Вход» или смените роль.",
  stale: "Условия изменились или время истекло. Обновите список и проверьте условия.",
  invalid: "Проверьте время, минимум участников и параметры очереди.", reset: "Стенд перезапущен. Обновите список.",
  limit: "Слишком много игр для одной выборки." };

function NewGame({ calendar, apply }: { calendar: Calendar; apply: (choice: Choice) => void }) {
  const [date, setDate] = useState(calendar.days[1]);
  const [court, setCourt] = useState(1);
  const [requestedCoach, setCoach] = useState(false);
  const coach = requestedCoach && calendar.coachAvailable !== false;
  const slots = calendar.slots.filter(t => t.date === date && t.court === court && (coach ? t.withCoach : t.available));
  function submit(e: FormEvent<HTMLFormElement>) {
    e.preventDefault();
    const form = new FormData(e.currentTarget);
    const number = (key: string) => Number(form.get(key));
    const terms: Rules = { minimum: number("minimum"), capacity: number("capacity"), fee: number("rubles") * 100,
      cutoffMinutes: number("cutoff") || 1, seats: readPolicy(form) };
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
      <label className={s.check}><input type="checkbox" disabled={calendar.coachAvailable === false} checked={coach}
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
    <QueueFields/>
    <p>При недоборе запись остановится до вашего решения.</p>
    <button className={s.primary} type="submit" disabled={!slots.length}>Создать игру</button>
  </form>;
}

function Match({ game: g, actor, apply, options }: {
  game: Game; actor: Actor; apply: (choice: Choice) => void; options: Provider[];
}) {
  const [method, select] = useState<Provider>();
  const provider = g.terms.fee ? (method && options.includes(method) ? method : options[0]) : undefined;
  const disabled = !!g.terms.fee && !provider;
  const { terms, phase } = g;
  const active = phase === "open" || phase === "running";
  const available = g.count < terms.capacity && !g.reserved && !g.waitingCount;
  const act = (action: Action, fields?: Partial<Exclude<Choice, Accept>>) =>
    apply({ action, id: g.id, revision: g.revision, ...fields });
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
    {g.refunded > 0 && <p><strong>Возвращено {price(g.refunded)}</strong> · тестовая операция</p>}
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
      {terms.fee > 0 && !g.registered && (g.offer || (!g.waiting && available)) &&
        <Payment options={options} value={provider} choose={select}/>}
      {g.registered ? <><b>Вы в игре</b><button onClick={() => act("leave")}>Выйти из игры</button></> :
        g.offer ? <><b>Ваше место до {stamp(g.offer.until)}</b>
          <button disabled={disabled} className={s.primary} onClick={() => act("accept", { offer: g.offer!.id, fee: terms.fee, provider })}>Принять приглашение</button>
          <button onClick={() => act("decline", { offer: g.offer!.id })}>Отказаться</button></> :
        g.waiting ? <><b>Вы в очереди</b><button onClick={() => act("withdraw")}>Выйти из очереди</button></> :
        available ? <button disabled={disabled} className={s.primary} onClick={() => act("join", { fee: terms.fee, provider })}>
          {terms.fee ? "Записаться за " + price(terms.fee) : "Записаться бесплатно"}</button> :
        g.canRejoin ? <button onClick={() => act("wait")}>Встать в очередь</button> : <span>Повторная заявка закрыта</span>}
    </div>}
  </article>;
}

export default function Play({ courts = false }: { courts?: boolean }) {
  const staff = useStaff();
  const pendingName = (courts ? "migo.wait.pending" : "migo.play.pending") + (staff?.view ?? "");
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
  const restore = useRef<HTMLElement | null>(null);
  const [missing, setMissing] = useState(false);
  const keepPage = volatile && !!pending;
  usePendingNavigation(keepPage);

  useAccessChange(kind => {
    if (actor === "admin" && kind === "access") return;
    seq.current++;
    writing.current = false;
    setBusy(false);
    setMissing(false);
    setData(undefined);
    setCalendar(undefined);
    setNotice("");
    setError(kind === "directory" ? "Состав клуба изменился. Обновите список." : "Условия входа изменились. Проверьте профиль и обновите список.");
  });

  function clearPending() {
    setPending(undefined);
    try { sessionStorage.removeItem(pendingName); } catch { setVolatile(true); }
  }

  async function load(role: Actor, attempt?: Pending, lookup = false) {
    if (writing.current) return;
    const serial = ++seq.current;
    restore.current = document.activeElement instanceof HTMLElement ? document.activeElement : null;
    setMissing(false);
    setActor(role);
    setBusy(true);
    setError("");
    setNotice("");
    if (role !== actor) { setCalendar(undefined); setData(undefined); }
    if (attempt && !lookup) {
      writing.current = true;
      setPending(attempt);
      try { sessionStorage.setItem(pendingName, JSON.stringify(attempt)); } catch { setVolatile(true); }
    }
    let booked = "";
    try {
      if (courts && attempt?.command.action === "book") {
        const reply = await requestClub(role, { run: attempt.run, command: attempt.command }, lookup);
        if (seq.current !== serial) return;
        if (reply.unresolved) {
          setData(undefined);
          setCalendar(undefined);
          setError("Нет подтверждения операции. После восстановления доступа проверьте бронь.");
          return;
        }
        if (lookup && !reply.error && !reply.result) {
          setMissing(true);
          setError("Подтверждения пока нет. Можно повторить ту же заявку, пока приглашение действует.");
          return;
        }
        clearPending();
        setData(undefined);
        if (reply.error) {
          setError(messages[reply.error]);
          return;
        }
        const result = reply.result!;
        const current = reply.calendar?.bookings.find(b => b.id === result.id);
        booked = (current?.version === result.version ? "Бронь подтверждена" : "Бронь уже обработана, статус изменился")
          + " · № " + result.number + ". Проверьте расписание под ролью «" + roles[role] + "».";
        setNotice(booked);
      }
      const request = booked ? undefined : attempt;
      const response = await clubFetch(courts ? "/club/wait/data" : "/club/play/data", {
        method: "POST", cache: "no-store", redirect: "error", headers: { "Content-Type": "application/json" },
        body: JSON.stringify(request ?? { actor: role }), signal: AbortSignal.timeout(10000),
      });
      if (response.status >= 500) throw new Error();
      const next = await response.json();
      if (seq.current !== serial) return;
      if (!response.ok) {
        if (!Object.hasOwn(messages, next?.error)) throw new Error();
        setError(booked || messages[next.error as keyof typeof messages]);
        if (next.error === "denied" || next.error === "reset") { setData(undefined); setCalendar(undefined); }
      } else {
        if (!Array.isArray(next.board) || !next.run || next.key !== (request?.command.key ?? null) ||
            (request && (next.run !== request.run || !next.changed))) throw new Error();
        setData(next);
        if (request) setNotice("Изменения сохранены. Список обновлён.");
      }
      if (request && next.error !== "denied") clearPending();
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
      if (seq.current === serial) setError(booked ? booked + " Список очередей не обновился." :
        attempt?.command.action === "book" ? "Ответ не получен. Проверьте статус брони перед повтором." :
        attempt ? "Ответ не получен. Повтор выполнит действие, если оно ещё не прошло." :
        "Не удалось получить список. Проверьте соединение и повторите запрос.");
    } finally {
      if (seq.current === serial) { setBusy(false); writing.current = false; }
    }
  }

  useEffect(() => {
    let saved: Pending | undefined;
    let recipient: Actor = "player";
    try {
      const link = (courts ? "migo.wait" : "migo.play") + ".recipient";
      const fromInbox = sessionStorage.getItem(link);
      if (fromInbox === "guest" || staff === undefined && fromInbox === "admin") recipient = fromInbox;
      // Strict Mode can replay this effect. Keep the chosen test profile for this tab.
      const old = JSON.parse(sessionStorage.getItem(pendingName) ?? "null");
      if (old?.command?.key && old.run && ["admin", "player", "guest"].includes(old.actor)) saved = old;
    } catch { setVolatile(true); }
    if (staff?.actor === "admin") recipient = "admin";
    if (saved && (staff === undefined || saved.actor === recipient)) {
      setActor(saved.actor);
      setPending(saved);
      if (courts && saved.command.action === "book") void load(saved.actor, saved, true);
      else {
        setBusy(false);
        setError("Остался запрос без ответа. Повтор выполнит действие, если оно ещё не прошло.");
      }
    } else void load(recipient);
    return () => { seq.current++; };
  }, []);

  useEffect(() => {
    if (busy) return;
    if (notice || error) focus.current?.focus();
    else if (document.activeElement === document.body && restore.current?.isConnected) restore.current.focus();
    restore.current = null;
  }, [busy, notice, error]);

  function apply(choice: Choice) {
    if (!busy && data && !pending) void load(actor, { actor, run: data.run, command: { ...choice, key: crypto.randomUUID() } });
  }
  const verify = pending?.command.action === "book" && !missing;
  const title = courts ? "Очередь на корт" : "Открытые игры";
  return <div className={c.club}>
    {staff ? <StaffHeader user={staff}/> : <header className={c.top}>
      <div className={c.brand}><Wordmark/><span>Тестовый клуб</span></div>
      <label className={c.role}><span>Сменить роль</span>
        <select name="role" aria-label="Сменить роль" value={actor} disabled={busy || !!pending}
          onChange={e => void load(e.target.value as Actor)}>
          {(["player","guest","admin"] as const).filter(r => staff !== null || r !== "admin").map(r => <option value={r} key={r}>{roles[r]}</option>)}
        </select>
      </label>
      {keepPage && actor !== "admin" &&
        <a className={c.jump} href="/club/login" target="_blank" rel="noopener">Вход в новой вкладке</a>}
      {!keepPage && <nav className={s.links} aria-label="Разделы клуба">
        <a href="/club" className={c.jump}>Расписание</a>
        <a href="/club/login" className={c.jump}>Вход</a>
        <a href={courts ? "/club/play" : "/club/wait"} className={c.jump}>
          {courts ? "Открытые игры" : "Очередь на корт"}
        </a>
      </nav>}
    </header>}
    <main className={c.main} data-club-play={courts ? undefined : ""} data-club-wait={courts ? "" : undefined}>
      <div className={s.intro}>
        <div><h1>{title}</h1><p>Пиклбол · 60 минут · Время Новосибирска</p>
          {courts && <p>Обновите список, чтобы проверить приглашения. Корт закрепится за вами после подтверждения брони.</p>}
        </div>
        <button disabled={busy || !!pending} onClick={() => void load(actor)}>Обновить</button>
      </div>
      {volatile && <p className={c.warning}>Хранилище недоступно. Дождитесь ответа перед закрытием вкладки.</p>}
      {busy ? <p role="status" className={c.progress}>Обновляем список…</p> :
        (error || notice) && <div ref={focus} role="status" tabIndex={-1} className={error ? c.warning : c.success}>
          <p>{error || notice}</p>
          {error && <button onClick={() => void load(actor, pending, verify)}>
            {verify ? "Проверить бронь" : pending ? "Повторить запрос" : "Обновить список"}
          </button>}
        </div>}
      {data && <fieldset hidden={keepPage} className={s.layout} data-admin={actor === "admin"} disabled={busy || !!pending}
        aria-label={title} data-play-ready={courts ? undefined : ""} data-wait-ready={courts ? "" : undefined}>
        <div className={s.list}>
          {!data.board.length && courts && <div className={s.empty}>
            <h2>Очередей пока нет</h2>
            <p>Клуб может открыть очередь на занятый час. Вы сможете выбрать корт отдельно или вместе с тренером.</p>
            {actor !== "admin" && <button onClick={() => void load("admin")}>Настроить очередь</button>}
          </div>}
          {!data.board.length && !courts && <div className={s.empty}>
            <h2>Пока нет открытых игр</h2>
            <p>{actor === "admin" ? "Выберите свободный час и настройте набор. Игра появится в расписании клуба." :
              "Когда клуб откроет набор, здесь можно будет занять место или встать в очередь."}</p>
            {actor !== "admin" && <button onClick={() => void load("admin")}>Перейти к созданию игры</button>}
          </div>}
          {data.board.map(row => "policy" in row ? <LineCard key={row.id} line={row} actor={actor} apply={apply}/> :
            <Match options={data.providers ?? []} key={row.id} game={row} actor={actor} apply={apply}/>)}
        </div>
        {actor === "admin" && calendar && (courts ?
          <NewLine calendar={calendar} lines={data.board.filter(l => "policy" in l)} apply={apply}/> :
          <NewGame calendar={calendar} apply={apply}/>)}
      </fieldset>}
    </main>
    <footer className={c.footer}>Учебный клуб · Деньги не списываются</footer>
  </div>;
}
