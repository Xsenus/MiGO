"use client";

import { StaffHeader, useStaff } from "../staff/access";

import { useEffect, useEffectEvent, useId, useLayoutEffect, useRef, useState, type FormEvent } from "react";
import { Wordmark } from "../club-art";
import { BookingCost, day, period, price } from "../club-schedule";
import { clientMode, clubFetch, requestClub, validClientPartition, type Calendar, type Provider, type ReceiptPrice } from "../contract";
import { requestInvitation, type InvitationCheck } from "./invitation";
import { readCreation, readQueueResult } from "./journal";
import { decisionStore, DecisionStorageError, isCreation, isLineCreation, sameCreation, sameLine } from "./decision";
import { useAccessChange } from "../access-change";
import { Payment, providers } from "../payment";
import { publicCalendarRole, rememberCalendarRole, roles, usePendingNavigation } from "../use-calendar";
import { LineCard, NewLine, QueueFields, invitationCost, names, stamp, readPolicy,
  type Accept, type Actor, type Line, type Player, type Policy } from "./queue";
import c from "../club.module.css";
import s from "./play.module.css";

type Rules = { minimum: number; capacity: number; fee: number; cutoffMinutes: number; seats: Policy };
type Game = {
  id: string; revision: number; date: string; start: string; court: number; coach: boolean; coachId?: number | null;
  terms: Rules; phase: "open" | "decision" | "running" | "cancelled" | "started"; deadline: string;
  count: number; waitingCount: number; registered: boolean; waiting: boolean; canRejoin: boolean;
  reserved: boolean; offer?: { id: string; until: string }; nominees?: Player[]; participants?: Player[]; refunds: number;
  refunded: number; canHold?: boolean; outdated?: true;
};
type Action = "create" | "join" | "leave" | "withdraw" | "decline" | "accept" | "wait" | "hold" | "cancel" | "invite";
type Choice = { action: Action; id?: string; revision?: number; offer?: string; nominee?: Player; fee?: number; provider?: Provider;
  terms?: Rules; policy?: Policy; date?: string; start?: string; court?: number; coach?: boolean; coachId?: number; shortWindow?: boolean } | Accept;
type Pending = { actor: Actor; run: string; command: Choice & { key: string }; clientPartition?: string | null; decision?: true;
  slot?: { date: string; start: string; court: number } };
type Board = { run: string; clientPartition?: string | null; providers?: Provider[]; board: (Game | Line)[]; changed: string | null; key: string | null;
  previous?: string | null; next?: string | null; from?: string | null };
const phases = { open: "Набор открыт", decision: "Ждём решения", running: "Игра состоится",
  cancelled: "Отменена", started: "Набор завершён" };
const messages = { busy: "Время или место уже занято. Обновите список.", denied: "Доступ ограничен. Подтвердите профиль в разделе «Вход» или смените роль.",
  stale: "Условия изменились или время истекло. Обновите список и проверьте условия.",
  invalid: "Проверьте время, минимум участников и параметры очереди.", reset: "Стенд перезапущен. Обновите список.",
  limit: "Слишком много игр для одной выборки." };

function RequestPrice({ command }: { command: Pending["command"] }) {
  const amount = command.action === "book" ? command.price :
    command.action === "join" || command.action === "accept" ? command.fee : undefined;
  if (amount == null || !Number.isSafeInteger(amount) || amount < 0) return null;
  if (command.action === "book" && command.coach) {
    const cost = invitationCost(amount, command.expectedCourtPrice);
    if (cost) return <div className={s.offerCost}><BookingCost {...cost}/></div>;
  }
  return <div>{amount === 0 ? "Бесплатно" : price(amount) + (command.action === "book" ? " за час" : " за место")}</div>;
}

function CreationSummary({ command }: { command: Pending["command"] }) {
  if (isLineCreation(command)) {
    const { order, minutes, rejoin } = command.policy;
    return <div>{command.coach ? "С тренером" : "Без тренера"} · На ответ {minutes} мин
      <div>{order === "manual" ? "Приглашает администратор" : "По порядку заявки"} · {rejoin
        ? "Можно вернуться" : "Без повторной заявки"}</div>
    </div>;
  }
  if (!isCreation(command)) return null;
  const trainer = !command.coach ? "Без тренера" : command.coachId ? "С выбранным тренером" : "Любой свободный тренер";
  const { fee, minimum, capacity } = command.terms;
  return <div>
    {trainer} · {fee ? price(fee) + " за место" : "Бесплатно"}
    <div>Минимум {minimum} · Всего мест {capacity}</div>
  </div>;
}

function RequestSlot({ slot, command }: Pending) {
  // Older tabs may only have a command. Never infer a slot from the current list.
  const { date, start, court } = slot ?? command;
  if (typeof date !== "string" || !/^\d{4}-\d\d-\d\d$/.test(date) || !Number.isFinite(Date.parse(date)) ||
      typeof start !== "string" || !/^(09|1\d|20):00$/.test(start) || court == null || ![1,2,3].includes(court))
    return null;
  return <div>{day(date)} · {period(start)} · Корт {court}</div>;
}

function RequestSummary({ pending, courts }: { pending: Pending; courts: boolean }) {
  const { actor, command } = pending;
  const labels = {
    create: courts ? "Создание очереди" : "Создание игры",
    wait: courts ? "Заявка на корт" : "Ожидание места в игре",
    withdraw: courts ? "Выход из очереди на корт" : "Выход из очереди на место",
    decline: courts ? "Отказ от корта" : "Отказ от места в игре",
    invite: courts ? "Приглашение на корт" : "Приглашение на место",
    book: "Бронь корта по приглашению", join: "Запись на игру", accept: "Принятие места в игре",
    leave: "Выход из игры", hold: "Проведение игры", cancel: "Отмена игры",
  };
  if (!Object.hasOwn(labels, command.action)) return null;
  return <>
    <strong>{labels[command.action]} · {roles[actor]}</strong>
    {command.action === "invite" && command.nominee && <div>Игрок · {names[command.nominee]}</div>}
    <RequestSlot {...pending}/>
    <RequestPrice command={command}/>
    <CreationSummary command={command}/>
  </>;
}

function NewGame({ calendar, apply }: { calendar: Calendar; apply: (choice: Choice) => void }) {
  const [date, setDate] = useState(calendar.days[1]);
  const [court, setCourt] = useState(1);
  const [trainer, setTrainer] = useState("none");
  const [time, setTime] = useState("");
  const coaches = calendar.coaches;
  const personal = coaches != null;
  const coach = trainer !== "none" && (personal || calendar.coachAvailable !== false);
  const coachId = !coach || trainer === "auto" ? undefined : Number(trainer);
  const selected = coaches?.find(t => t.id === coachId);
  const unavailable = coach && (calendar.coachAvailable === false || (coachId != null && !selected?.enabled));
  const slots = unavailable ? [] : calendar.slots.filter(t => t.date === date && t.court === court &&
    (coach ? t.withCoach && (coachId == null || t.availableCoaches?.includes(coachId)) : t.available));
  const validTime = slots.some(t => t.start === time);
  // A refresh can remove a chosen time. Reopening it later must not select it again.
  if (personal && time && !validTime) setTime("");
  const hint = unavailable ? "Тренер недоступен. Измените выбор." :
    !slots.length ? "Нет свободного времени. Выберите другой день, корт или тренера." :
    selected ? selected.name + " · Только свободные часы в смене" :
    coach ? "Клуб назначит первого свободного тренера." : "";

  function submit(e: FormEvent<HTMLFormElement>) {
    e.preventDefault();
    const form = new FormData(e.currentTarget);
    const number = (key: string) => Number(form.get(key));
    const terms: Rules = { minimum: number("minimum"), capacity: number("capacity"), fee: number("rubles") * 100,
      cutoffMinutes: number("cutoff") || 1, seats: readPolicy(form) };
    const start = String(form.get("start"));
    if (!slots.some(t => t.start === start)) return;
    apply({ action: "create", date, start, court, coach, coachId, terms, shortWindow: !number("cutoff") });
  }
  return <form className={s.form} onSubmit={submit} autoComplete="off">
    <h2 id="new-game" tabIndex={-1}>Новая игра</h2>
    <div className={s.fields}>
      <label>День<select name="date" value={date} onChange={e => { setDate(e.target.value); setTime(""); }}>
        {!calendar.days.includes(date) && <option value={date} disabled>Выберите день</option>}
        {calendar.days.map(d => <option value={d} key={d}>{day(d)}</option>)}
      </select></label>
      <label>Корт<select name="court" value={court} onChange={e => { setCourt(Number(e.target.value)); setTime(""); }}>
        {[1,2,3].map(n => <option key={n} value={n}>Корт {n}</option>)}
      </select></label>
      {personal ? <>
        <label className={s.wide}>Тренер<select name="coachId" value={trainer} aria-describedby="play-trainer"
          onChange={e => { setTrainer(e.target.value); setTime(""); }}>
          <option value="none">Без тренера</option>
          <option value="auto" disabled={!calendar.coachAvailable}>Любой свободный</option>
          {coachId != null && !selected && <option value={trainer} disabled>Тренер недоступен</option>}
          {coaches.map(t => <option key={t.id} value={t.id} disabled={!t.enabled || !calendar.coachAvailable}>
            {t.name}{!t.enabled ? " · Недоступен" : ""}
          </option>)}
        </select></label>
        <p id="play-trainer" className={s.trainer} aria-live="polite">{hint}</p>
      </> : <label className={s.check}><input type="checkbox" disabled={calendar.coachAvailable === false}
        checked={coach} onChange={e => setTrainer(e.target.checked ? "auto" : "none")}/>С тренером · {calendar.coachName}</label>}
      <label className={s.wide}>Время клуба<select required name="start" disabled={!slots.length}
        value={personal ? validTime ? time : "" : undefined} onChange={e => setTime(e.target.value)}>
        {(personal || !slots.length) && <option value="">{slots.length ? "Выберите время" : "Нет свободного времени"}</option>}
        {slots.map(t => <option key={t.start} value={t.start}>{period(t.start)}</option>)}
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
    <button className={s.primary} type="submit" disabled={!slots.length || (personal && !validTime)}>Создать игру</button>
  </form>;
}

function Match({ game: g, actor, apply, options, trainer }: {
  trainer?: string;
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
  const offerId = useId();
  const offerContext = offerId + "-time " + offerId + "-rate " + offerId + "-until";
  if (g.outdated) return <article className={s.game}>
    <h2>{day(g.date)} · {period(g.start)}</h2>
    <p>Корт {g.court} · Данные игры устарели. Обновите список.</p>
  </article>;
  return <article className={s.game} data-phase={phase}>
    <div className={c.line}><h2 id={offerId+"-time"}>{day(g.date)} · {period(g.start)}</h2><strong className={s.phase}>{phases[phase]}</strong></div>
    <div>
      <p id={offerId+"-rate"}>Корт {g.court} · {terms.fee ? price(terms.fee) + " за место" : "Бесплатно"}</p>
      <p>{g.coach ? trainer ? "Тренер · " + trainer : "С тренером" : "Без тренера"}</p>
    </div>
    <div className={s.capacity}>
      <span>Записались <b>{g.count} из {terms.capacity}</b></span>
      <span>Минимум <b>{terms.minimum}</b></span><span>В очереди <b>{g.waitingCount}</b></span>
    </div>
    {phase === "open" && <p>Проверка состава {stamp(g.deadline)}</p>}
    {active && <p>{terms.seats.order === "fifo" ? "По порядку заявки" : "Приглашает администратор"} ·
      на ответ до {terms.seats.minutes} мин</p>}
    {g.participants?.length ? <p>Играют {g.participants.map(id => names[id]).join(", ")}</p> : null}
    {phase === "decision" && <>
      <p>Игроков меньше минимума. Запись приостановлена до решения администратора.</p>
      {actor !== "admin" && <strong>{g.registered
        ? "Ваша запись сохранена."
        : "Место не подтверждено. Прежние приглашения больше не действуют."}</strong>}
    </>}
    {g.refunds > 0 && <p className={s.refund}>Запрошен возврат {price(g.refunds)}. Подтверждения ещё нет.</p>}
    {g.refunded > 0 && <p><strong>Возвращено {price(g.refunded)}</strong> · тестовая операция</p>}
    {actor === "admin" ? <>
      {phase === "decision" && g.canHold !== true && <p>{g.canHold === false
        ? "Время начала уже наступило. Можно только отменить игру."
        : "Обновите список, чтобы проверить, можно ли провести игру."}</p>}
      {phase === "decision" && <div className={s.actions}>
        {g.canHold === true && <button className={s.primary} onClick={() => act("hold")}>Провести игру</button>}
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
        g.offer ? <><b id={offerId+"-until"}>Ваше место до {stamp(g.offer.until)}</b>
          <button aria-describedby={offerContext} disabled={disabled} className={s.primary} onClick={() => act("accept", { offer: g.offer!.id, fee: terms.fee, provider })}>Принять приглашение</button>
          <button aria-describedby={offerContext} onClick={() => act("decline", { offer: g.offer!.id })}>Отказаться</button></> :
        g.waiting ? <><b>Вы в очереди</b><button onClick={() => act("withdraw")}>Выйти из очереди</button></> :
        available ? <button disabled={disabled} className={s.primary} onClick={() => act("join", { fee: terms.fee, provider })}>
          {terms.fee ? "Записаться за " + price(terms.fee) : "Записаться бесплатно"}</button> :
        g.canRejoin ? <button onClick={() => act("wait")}>Встать в очередь</button> : <span>Повторная заявка закрыта</span>}
    </div>}
  </article>;
}

function GamePages({ data, move, bottom = false }: { data: Board; move: (from: string) => void; bottom?: boolean }) {
  const count = data.board.length;
  if ((!data.previous && !data.next) || (bottom && count < 3)) return null;
  const first = data.board[0];
  const last = data.board[count - 1];
  if (!("terms" in first) || !("terms" in last)) return null;
  const form = new Intl.PluralRules("ru-RU").select(count);
  const noun = form === "one" ? "игра" : form === "few" ? "игры" : "игр";
  const span = first.date === last.date ? day(first.date) : day(first.date) + " – " + day(last.date);
  return <nav className={s.pages} aria-label={bottom ? "Страницы после списка игр" : "Страницы открытых игр"}>
    <p>{span} · {count} {noun}</p>
    <div className={s.actions}>
      {data.previous && <button type="button" onClick={() => move(data.previous!)}>Предыдущие игры</button>}
      {data.next && <button type="button" onClick={() => move(data.next!)}>Следующие игры</button>}
    </div>
  </nav>;
}

function usePlayFocus(busy: boolean, notice: string, error: string) {
  const focus = useRef<HTMLDivElement>(null);
  const refresh = useRef<HTMLButtonElement>(null);
  const restore = useRef<HTMLElement | null>(null);

  // Focus the restored notice before the first keyboard action can target a link.
  useLayoutEffect(() => {
    if (busy) return;
    if (notice || error) {
      // WebKit can leave the viewport at the old card or dialog opener.
      focus.current?.focus({ preventScroll: true });
      focus.current?.scrollIntoView({ block: "nearest", behavior: "instant" });
    } else if (document.activeElement === document.body && restore.current) {
      // The retry button disappears on success. Keep the next action reachable.
      if (restore.current.isConnected) restore.current.focus();
      else refresh.current?.focus();
    }
    restore.current = null;
  }, [busy, notice, error]);
  return { focus, refresh, restore };
}

function decisionRecord({ actor, run, command, slot }: Pending, courts: boolean) {
  const queue = command.action === "invite" ? courts ? "court" : "seat" : undefined;
  return { actor, run, command, slot, queue };
}

function decisionResult({ command, slot }: Pending, courts: boolean) {
  if (command.action === "invite" && command.nominee && slot) {
    const target = courts ? "на корт" : "на место в игре";
    return "Клуб оформил приглашение " + target + ". " + names[command.nominee] + " · " +
      day(slot.date) + ", " + slot.start + " · Корт " + slot.court + ".";
  }
  if (command.action === "cancel") return "Клуб принял ваше решение отменить игру.";
  if (command.action === "hold") return "Клуб принял ваше решение провести игру.";
  return "Клуб выполнил заявку.";
}

export default function Play({ courts = false }: { courts?: boolean }) {
  const staff = useStaff();
  const decisions = staff?.actor === "admin"
    ? decisionStore(staff.calendarPartition, staff.view, undefined, courts ? "court" : "seat") : undefined;
  const pendingName = (courts ? "migo.wait.pending" : "migo.play.pending") + (staff?.view ?? "");
  const [actor, setActor] = useState<Actor>("player");
  const [data, setData] = useState<Board>();
  const [calendar, setCalendar] = useState<Calendar>();
  const [busy, setBusy] = useState(true);
  const [calendarStale, setCalendarStale] = useState(false);
  const [pending, setPending] = useState<Pending>();
  const [blocked, setBlocked] = useState(false);
  const [error, setError] = useState("");
  const [notice, setNotice] = useState("");
  const [volatile, setVolatile] = useState(false);
  const seq = useRef(0);
  const { focus, refresh, restore } = usePlayFocus(busy, notice, error);
  const writing = useRef(false);
  const [missing, setMissing] = useState<false | "retry" | { run: string }>(false);
  const [journalRun, setJournalRun] = useState<string>();
  const [recoveredPrice, setRecoveredPrice] = useState<ReceiptPrice>();
  const [failedMove, setFailedMove] = useState<string>();
  const keepPage = volatile && !!pending;
  const hideBoard = pending?.decision && (pending.command.action === "create" || pending.command.action === "invite");
  usePendingNavigation(keepPage);

  function checkAccess(request: Pending) {
    setBlocked(true);
    setData(undefined);
    setCalendar(undefined);
    setNotice("");
    setError(request.decision ? "Проверьте вход. Для сверки нужен прежний профиль администратора." : request.clientPartition
      ? "Запрос сделан после входа по коду. Войдите в прежний профиль и проверьте вход."
      : "Запрос сделан без входа по коду. Выйдите из личного профиля и проверьте вход.");
  }

  useAccessChange(kind => {
    if (actor === "admin" && kind === "access") return;
    seq.current++;
    writing.current = false;
    setBusy(false);
    setMissing(false);
    setFailedMove(undefined);
    if (pending && (actor !== "admin" || pending.decision)) return checkAccess(pending);
    setData(undefined);
    setCalendar(undefined);
    setNotice("");
    setError(kind === "directory" ? "Состав клуба изменился. Обновите список." : "Условия входа изменились. Проверьте профиль и обновите список.");
  });

  function requestSlot(role: Actor, partition?: string | null) {
    if (partition) return pendingName + "." + role + "." + partition;
    return staff === null ? pendingName + "." + role : pendingName;
  }

  function readPending(role: Actor, partition?: string | null): Pending | undefined {
    try {
      const current = sessionStorage.getItem(requestSlot(role, partition));
      // Older public requests stay in place. Never use a shared slot after sign-in.
      const legacy = !partition && staff === null ? sessionStorage.getItem(pendingName) : null;
      const old = JSON.parse(current ?? legacy ?? "null");
      if (old?.command?.key && old.run && old.actor === role &&
          (old.clientPartition ?? null) === (partition ?? null)) return old;
    } catch { setVolatile(true); }
  }

  function clearPending(completed: Pending) {
    if (completed.decision) {
      if (!decisions) throw new DecisionStorageError();
      decisions.remove(decisionRecord(completed, courts));
    }
    setJournalRun(undefined);
    setPending(undefined);
    setBlocked(false);
    if (completed.decision) return;
    try {
      const key = requestSlot(completed.actor, completed.clientPartition);
      const saved = JSON.parse(sessionStorage.getItem(key) ?? "null");
      if (saved?.actor === completed.actor && saved.run === completed.run &&
          saved.command?.key === completed.command.key) sessionStorage.removeItem(key);
      if (staff === null && !completed.clientPartition) {
        const old = JSON.parse(sessionStorage.getItem(pendingName) ?? "null");
        if (old?.actor === completed.actor && old.run === completed.run && old.command?.key === completed.command.key)
          sessionStorage.removeItem(pendingName);
      }
    } catch { setVolatile(true); }
  }

  async function load(role: Actor, attempt?: Pending, lookup: InvitationCheck = false, move?: string): Promise<void> {
    if (writing.current) return;
    const checking = blocked && !attempt ? pending : undefined;
    const source = attempt ?? checking ?? (role === actor ? data : undefined);
    const expected = role !== "admin" && source ? source.clientPartition ?? null : undefined;
    const serial = ++seq.current;
    restore.current = document.activeElement instanceof HTMLElement ? document.activeElement : null;
    setMissing(false);
    setFailedMove(undefined);
    setActor(role);
    setBusy(true);
    setError("");
    setNotice("");
    setRecoveredPrice(undefined);
    if (role !== actor) { setCalendar(undefined); setData(undefined); }
    let booked = "";
    const refreshFailure = () => booked + (attempt?.decision && !courts ? " Список игр не обновился." : " Список очередей не обновился.");
    try {
      if (attempt && !lookup) {
        writing.current = true;
        if (attempt.decision) {
          if (!decisions) throw new DecisionStorageError();
          decisions.add(decisionRecord(attempt, courts));
          // A lost decision is only ever looked up, even on the original run.
          setJournalRun(attempt.run);
        } else {
          try { sessionStorage.setItem(requestSlot(role, expected), JSON.stringify(attempt)); } catch { setVolatile(true); }
        }
        setPending(attempt);
      }
      if (attempt && attempt.command.action !== "book" && lookup) {
        const partition = attempt.decision ? staff?.calendarPartition : expected;
        if (typeof lookup !== "object" || !partition || !attempt.decision && lookup.run === attempt.run) throw new Error();
        const result = await readQueueResult(courts, role, lookup.run, partition, attempt.command);
        if (seq.current !== serial) return;
        if (result === "denied" || result === "reset") {
          checkAccess(attempt);
          if (result === "reset") setError("Клуб снова перезапущен. Проверьте вход для новой сверки.");
          return;
        }
        if (result === "absent" && !lookup.finish) {
          setMissing({ run: lookup.run });
          setError("В журнале клуба нет этой заявки. При завершении сверки проверим ещё раз и уберём заявку из вкладки без повторной отправки.");
          return;
        }
        if (typeof result === "object" && "created" in result) {
          if (!attempt.decision || !isCreation(attempt.command) && !isLineCreation(attempt.command)) throw new Error();
          setData(undefined);
          setCalendar(undefined);
          const found = await readCreation(lookup.run, result.created, attempt.command, () => seq.current === serial);
          if (!found || seq.current !== serial) return;
          if (found === "reset" || found === "denied") return checkAccess(attempt);
          clearPending(attempt);
          setData(found.list);
          setCalendar(found.calendar);
          setCalendarStale(false);
          const { date, start, court } = attempt.command;
          const when = day(date) + ", " + start + " · Корт " + court + ". ";
          if (courts) {
            const bundle = attempt.command.coach ? "с тренером" : "без тренера";
            setNotice("Клуб открыл очередь на корт " + bundle + ". " + when + (found.past
              ? "Время уже наступило. Очередь больше не отображается." : found.hidden
              ? "Тренер недоступен. Очередь временно скрыта." : "Проверьте текущее состояние в списке."));
          } else setNotice("Клуб создал игру. " + when + (found.past
            ? "День игры уже прошёл. В текущем списке её нет." : "Проверьте текущее состояние в первой карточке."));
          return;
        }
        clearPending(attempt);
        if (attempt.decision) {
          // A verified decision releases the pending lock. Never re-enable the old game during a failed refresh.
          setData(undefined);
          setCalendar(undefined);
        }
        const terms = typeof result === "object"
          ? " Стоимость места при записи " + price(result.amount) + ". Тестовая оплата · " + providers[result.provider] + "."
          : "";
        booked = result === "absent" ? "Сверка завершена. В журнале нет этой заявки. Запрос не повторялся." :
          attempt.decision ? decisionResult(attempt, courts) :
          "Клуб выполнил заявку." + terms + " Проверьте текущее состояние в списке.";
        setNotice(attempt.decision && result !== "absent" ? booked + " Проверьте текущее состояние в списке." : booked);
      } else if (courts && attempt?.command.action === "book") {
        const checked = await requestInvitation(role, { run: attempt.run, command: attempt.command },
          lookup, expected, () => seq.current === serial);
        if (!checked || seq.current !== serial) return;
        const { reply, restarted, finish } = checked;
        if (reply.error === "denied") return checkAccess(attempt);
        if (reply.unresolved) {
          setData(undefined);
          setCalendar(undefined);
          setError("Нет подтверждения операции. После восстановления доступа проверьте бронь.");
          return;
        }
        if ((lookup || restarted) && !reply.error && !reply.result && !finish) {
          if (restarted && reply.run) {
            setData(undefined);
            setMissing({ run: reply.run });
            setError("После перезапуска квитанция не найдена. Сверьте расписание. Завершение сверки уберёт заявку из вкладки без повторной отправки.");
          } else {
            setMissing("retry");
            setError("Подтверждения пока нет. Можно повторить ту же заявку, пока приглашение действует.");
          }
          return;
        }
        clearPending(attempt);
        setData(undefined);
        if (reply.error) {
          setError(messages[reply.error]);
          return;
        }
        const result = reply.result;
        if (result) {
          const current = reply.calendar?.bookings.find(b => b.id === result.id);
          booked = (restarted ? "После перезапуска найдена квитанция. " : "") +
            (current?.version === result.version ? "Бронь подтверждена" : "Бронь уже обработана, статус изменился")
            + " · № " + result.number + ". Проверьте расписание под ролью «" + roles[role] + "».";
          if (restarted) setRecoveredPrice(reply.receiptPrice);
        } else booked = "Сверка завершена. Квитанция не найдена. Запрос не повторялся.";
        setNotice(booked);
      }
      const request = booked ? undefined : attempt;
      // The page is view state. A pending command survives navigation and reload without a cursor.
      const from = !courts && role === actor && data ? move ?? data.from : null;
      // The display snapshot is local to this tab and never participates in replay.
      const profile = { actor: role, ...clientMode(expected) };
      const body = request ? { ...profile, run: request.run, command: request.command } : profile;
      const response = await clubFetch(courts ? "/club/wait/data" : "/club/play/data", {
        method: "POST", cache: "no-store", redirect: "error", headers: { "Content-Type": "application/json" },
        body: JSON.stringify(from ? { ...body, from, run: request?.run ?? data?.run } : body), signal: AbortSignal.timeout(10000),
      });
      if (response.status >= 500) throw new Error();
      const next = await response.json();
      if (seq.current !== serial) return;
      if (!response.ok) {
        if (!Object.hasOwn(messages, next?.error)) throw new Error();
        if (checking) return checkAccess(checking);
        if (request?.decision && (next.error === "denied" || next.error === "reset")) return checkAccess(request);
        if (request && role !== "admin" && next.error === "denied") return checkAccess(request);
        if (request?.clientPartition && response.status === 409 && next.error === "reset") {
          checkAccess(request);
          setError("Клуб перезапущен. Проверьте вход для сверки заявки.");
          return;
        }
        const gameConflict = next.error === "busy" && request?.command.action === "create" &&
          request.command.coachId != null;
        setError(gameConflict ? "Корт или тренер уже заняты. Обновите список и выберите свободное время." :
          booked && attempt?.decision ? refreshFailure() : booked || messages[next.error as keyof typeof messages]);
        // A rejected command invalidates this card until a fresh board arrives.
        // A lost response instead keeps the original pending command for replay.
        const command = request?.command;
        if (!courts && response.status === 409 && next.error === "stale" && command && "id" in command && command.id) {
          setData(current => current && { ...current, board: current.board.map(row =>
            row.id === command.id && "terms" in row ? { ...row, outdated: true as const } : row) });
        }
        if (next.error === "denied" || next.error === "reset") {
          setData(undefined);
          setCalendar(undefined);
          setNotice("");
          setError(messages[next.error as "denied" | "reset"]);
        }
      } else {
        if ((next.clientPartition != null && (!validClientPartition(next.clientPartition) || role === "admin")) ||
            (expected !== undefined && (next.clientPartition ?? null) !== expected)) {
          if (checking) return checkAccess(checking);
          if (request && role !== "admin") return checkAccess(request);
          setData(undefined);
          setCalendar(undefined);
          setNotice("");
          setError(messages.denied);
          return;
        }
        if (!Array.isArray(next.board) || !next.run || next.key !== (request?.command.key ?? null) ||
            (from && next.run !== data?.run) ||
            ((next.previous || next.next) && !next.board.length) ||
            (request && (next.run !== request.run || !next.changed)) ||
            (request?.decision && request.command.action !== "create" &&
              (!("id" in request.command) || next.changed !== request.command.id))) throw new Error();
        const cmd = request?.command;
        if (cmd?.action === "create" && request?.decision) {
          const created = next.board.filter((g: Game) => g.id === next.changed);
          if (!validClientPartition(next.changed) || created.length !== 1 || !(courts
            ? isLineCreation(cmd) && sameLine(created[0], cmd)
            : isCreation(cmd) && sameCreation(created[0], cmd))) throw new Error("Unconfirmed creation");
        } else if (cmd?.action === "create" && cmd.coachId != null) {
          const created = next.board.filter((g: Game) => g.id === next.changed);
          if (created.length !== 1 || created[0].coachId !== cmd.coachId || created[0].coach !== true ||
              created[0].date !== cmd.date || created[0].start !== cmd.start || created[0].court !== cmd.court)
            throw new Error("Unconfirmed trainer assignment");
        }
        if (!attempt && !move && decisions) {
          const saved = checking ?? decisions.load();
          if (saved) return resume({ ...saved, decision: true }, next.run);
        } else if (!attempt && !move && role !== "admin") {
          const saved = checking ?? readPending(role, next.clientPartition);
          if (saved) return resume(saved, next.run);
        }
        setData(next);
        if (request) setNotice("Изменения сохранены. Список обновлён.");
        else if (move) setNotice(next.board[0]?.id === move
          ? "Игры с " + day(next.board[0].date) + ", " + next.board[0].start + "."
          : "Список изменился. Показано начало списка.");
      }
      if (request && next.error !== "denied") clearPending(request);
      if (role === "admin" && response.ok) {
        try {
          const current = await requestClub("admin");
          if (seq.current !== serial) return;
          if (current.run !== next.run || !current.calendar) {
            setData(undefined);
            setCalendar(undefined);
            setError(current.error === "denied" ? messages.denied : messages.reset);
            return;
          }
          setCalendar(current.calendar);
          setCalendarStale(false);
          if (!booked && !request && courts && error) setNotice("Список обновлён. Проверьте состояние очереди.");
          if (!booked && !request && !move && !courts && error) setNotice(!data || data.board.some(row => "terms" in row && row.outdated)
            ? "Список обновлён. Проверьте состояние игры."
            : "Список обновлён. Проверьте тренера и время игры.");
        } catch {
          if (seq.current === serial) {
            setCalendarStale(true);
            const result = booked ? booked + " " : request ? "Изменения сохранены. " : "";
            setError(result + "Не удалось обновить свободное время. Обновите список.");
          }
        }
      }
    } catch (reason) {
      if (seq.current === serial && reason instanceof DecisionStorageError) {
        setJournalRun(undefined);
        setPending(undefined);
        setBlocked(false);
        setData(undefined);
        setCalendar(undefined);
        setNotice("");
        setError("Не удалось сверить запись во вкладке. Проверьте хранилище браузера и обновите " +
          (courts ? "список очередей." : "список игр."));
      } else if (seq.current === serial && move) {
        setFailedMove(move);
        setError("Не удалось открыть страницу игр. Текущий список сохранён.");
      } else if (seq.current === serial) setError(booked ? refreshFailure() :
        lookup && attempt?.command.action !== "book" ? "Не удалось проверить заявку. Повторите сверку." :
        attempt?.decision ? "Ответ не получен. Проверьте заявку в журнале клуба." :
        attempt?.command.action === "book" ? "Ответ не получен. Проверьте статус брони перед повтором." :
        attempt ? "Ответ не получен. Повтор выполнит действие, если оно ещё не прошло." :
        "Не удалось получить список. Проверьте соединение и повторите запрос.");
    } finally {
      if (seq.current === serial) { setBusy(false); writing.current = false; }
    }
  }

  function resume(saved: Pending, observedRun?: string) {
    const journal = saved.decision || saved.clientPartition && saved.command.action !== "book" && observedRun !== saved.run
      ? observedRun : undefined;
    setJournalRun(journal);
    setBlocked(false);
    setActor(saved.actor);
    setPending(saved);
    setCalendar(undefined);
    setData(undefined);
    setNotice("");
    setFailedMove(undefined);
    setMissing(false);
    if (courts && saved.command.action === "book")
      void load(saved.actor, saved, observedRun ? { run: observedRun } : true);
    else if (journal) void load(saved.actor, saved, { run: journal });
    else {
      setBusy(false);
      setError("Остался запрос без ответа. Повтор выполнит действие, если оно ещё не прошло.");
    }
  }

  function openProfile(recipient: Actor) {
    // Client requests are only restored after the server identifies the current profile.
    const saved = recipient === "admin" && readPending(recipient);
    if (saved) resume(saved);
    else void load(recipient);
  }

  const restoreProfile = useEffectEvent(() => {
    let recipient: Actor = "player";
    if (staff === null) recipient = publicCalendarRole();
    else if (staff?.actor === "admin") recipient = "admin";
    else if (staff === undefined) {
      try {
        const link = (courts ? "migo.wait" : "migo.play") + ".recipient";
        const fromInbox = sessionStorage.getItem(link);
        if (fromInbox === "guest" || fromInbox === "admin") recipient = fromInbox;
        const previous = JSON.parse(sessionStorage.getItem(pendingName) ?? "null");
        if (previous?.command?.key && ["player", "guest", "admin"].includes(previous.actor)) recipient = previous.actor;
      } catch { setVolatile(true); }
    }
    openProfile(recipient);
  });

  useEffect(() => {
    restoreProfile();
    return () => { seq.current++; };
  }, []);

  function apply(choice: Choice) {
    if (busy || !data || pending) return;
    const row = "id" in choice && choice.id ? data.board.find(item => item.id === choice.id) : undefined;
    const slot = row ? { date: row.date, start: row.start, court: row.court } : undefined;
    void load(actor, { actor, run: data.run, command: { ...choice, key: crypto.randomUUID() }, slot,
      decision: decisions && (choice.action === "invite" || choice.action === "create" ||
        !courts && (choice.action === "hold" || choice.action === "cancel")) ? true : undefined,
      clientPartition: data.clientPartition });
  }
  const movePage = (from: string) => void load(actor, undefined, false, from);
  const verify = pending?.command.action === "book" && missing !== "retry";
  const previous = typeof missing === "object" ? missing : undefined;
  const title = courts ? "Очередь на корт" : "Открытые игры";
  return <div className={c.club}>
    {staff ? <StaffHeader user={staff}/> : <header className={c.top}>
      <div className={c.brand}><Wordmark/><span>Тестовый клуб</span></div>
      <label className={c.role}><span>Сменить роль</span>
        <select name="role" aria-label="Сменить роль" value={actor} disabled={busy || !!pending}
          onChange={e => {
            const role = e.target.value as Actor;
            if (staff === null && !rememberCalendarRole(role)) setVolatile(true);
            openProfile(role);
          }}>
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
          {courts && <p>{actor === "admin"
            ? "Обновите список, чтобы проверить приглашения. Игрок сам подтверждает бронь корта."
            : "Обновите список, чтобы проверить приглашения. Корт закрепится за вами после подтверждения брони."}</p>}
        </div>
        <div className={s.actions}>
          {!courts && actor === "admin" && !!data?.board.length && calendar && !busy && !pending &&
            <a className={c.jump} href="#new-game">К созданию игры</a>}
          <button ref={refresh} disabled={busy || !!pending} onClick={() => void load(actor)}>Обновить</button>
        </div>
      </div>
      {volatile && <p className={c.warning}>Хранилище недоступно. Дождитесь ответа перед закрытием вкладки.</p>}
      {busy ? <p role="status" className={c.progress}>Обновляем список…</p> :
        (error || notice) && <div ref={focus} role="status" tabIndex={-1} className={error ? c.warning : c.success}>
          {pending && !blocked ? <div className={c.request}>
            <RequestSummary pending={pending} courts={courts}/>
            <p>{error || notice}</p>
          </div> : notice && recoveredPrice ? <div className={c.request}>
            <p>{error || notice}</p>
            <strong>Стоимость по квитанции</strong>
            <BookingCost {...recoveredPrice}/>
          </div> : <p>{error || notice}</p>}
          {error && (blocked ? <button onClick={() => void load(actor)}>Проверить вход</button> :
          <button onClick={() => void load(actor, pending, previous ?? (journalRun ? { run: journalRun } : verify), failedMove)}>
            {failedMove ? "Повторить переход" : verify ? "Проверить бронь" : journalRun ? "Проверить заявку" :
              pending ? "Повторить запрос" : "Обновить список"}
          </button>)}
          {previous && pending && !blocked &&
            <button onClick={() => void load(actor, pending, { ...previous, finish: true })}>Завершить сверку</button>}
        </div>}
      {data && <fieldset hidden={keepPage || hideBoard} className={s.layout} data-admin={actor === "admin"} disabled={busy || !!pending || calendarStale && actor === "admin"}
        aria-label={title} data-play-ready={courts ? undefined : ""} data-wait-ready={courts ? "" : undefined}>
        <div className={s.list}>
          {!courts && <GamePages data={data} move={movePage}/>}
          {!data.board.length && courts && <div className={s.empty}>
            <h2>Очередей пока нет</h2>
            <p>Клуб может открыть очередь на занятый час. Вы сможете выбрать корт отдельно или вместе с тренером.</p>
            {staff === undefined && actor !== "admin" && <button onClick={() => void load("admin")}>Настроить очередь</button>}
          </div>}
          {!data.board.length && !courts && <div className={s.empty}>
            <h2>Пока нет открытых игр</h2>
            <p>{actor === "admin" ? "Выберите свободный час и настройте набор. Игра появится в расписании клуба." :
              "Когда клуб откроет набор, здесь можно будет занять место или встать в очередь."}</p>
            {staff === undefined && actor !== "admin" && <button onClick={() => void load("admin")}>Перейти к созданию игры</button>}
          </div>}
          {data.board.map(row => "policy" in row ? <LineCard key={row.id} line={row} actor={actor} apply={apply}/> :
            <Match trainer={actor === "admin" ? calendar?.coaches?.find(t => t.id === row.coachId)?.name : undefined}
              options={data.providers ?? []} key={row.id} game={row} actor={actor} apply={apply}/>)}
          {!courts && <GamePages data={data} move={movePage} bottom/>}
        </div>
        {actor === "admin" && calendar && (courts ?
          <NewLine calendar={calendar} lines={data.board.filter(l => "policy" in l)} apply={apply}/> :
          <NewGame calendar={calendar} apply={apply}/>)}
      </fieldset>}
    </main>
    <footer className={c.footer}>Учебный клуб · Деньги не списываются</footer>
  </div>;
}
