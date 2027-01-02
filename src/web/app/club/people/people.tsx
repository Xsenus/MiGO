"use client";

import { StaffHeader, useStaff } from "../staff/access";
import { clubFetch, staffView } from "../contract";
import { cardJournal, type CardChange, type MissingChange } from "./card-recovery";
import { HistorySection, type DirectoryScope } from "./history-section";
import type { Visit, AccessEvent, Part } from "./history";

import { useEffect, useEffectEvent, useRef, useState } from "react";
import { Wordmark } from "../club-art";
import { accessChanged } from "../access-change";
import c from "../club.module.css";
import s from "./people.module.css";

const people = {
  player: ["Саша", "Игрок"], guest: ["Женя", "Игрок"], coach: ["Алексей", "Тренер"],
  admin: ["Марина", "Администратор"], finance: ["Ирина", "Финансы"], owner: ["Олег", "Владелец"],
};
const reasons = { request: "По просьбе игрока", inactive: "Игрок больше не посещает клуб",
  ended: "Работа в клубе завершена", restore: "Доступ восстановлен" };
const conflicts = {
  booking: ["Осталась действующая запись", "/club", "Расписание"],
  game: ["Есть место или очередь в открытой игре", "/club/play", "Открытые игры"],
  line: ["Есть очередь или приглашение на корт", "/club/wait", "Очередь на корт"],
};
const statuses = { confirmed: "Подтверждена", attended: "Посещение", cancelled: "Отменена" };
const filters = { all: "Все", active: "Активные", archive: "Архив" };
type Filter = keyof typeof filters;
type Subject = keyof typeof people;
type Role = "admin" | "owner";
type Reason = keyof typeof reasons;
type Card = {
  subject: Subject; archived: boolean; revision: number; canManage: boolean; blocker: keyof typeof conflicts | null;
  visits: Visit[]; events: AccessEvent[]; earlier?: Record<Part,string|null>;
};
type ResponseData = { run: string; cards: Card[]; result: "read" | "applied" | "duplicate" | "recorded" | "missing";
  cardPartition?: string | null; key?: string | null; outcome?: CardChange | null };
type Mutation = { actor: Role; action: "archive" | "restore"; key: string; revision: number;
  subject: Subject; reason: Reason; run: string };
type Feedback = { text: string; error?: boolean; retry?: Mutation; check?: boolean; waiting?: MissingChange };

class DirectoryFailure extends Error {}

async function directoryRequest(body: object, view?: string): Promise<ResponseData> {
  if (view !== staffView()) throw new DirectoryFailure("denied");
  const response = await clubFetch("/club/people/data", {
    method: "POST", cache: "no-store", redirect: "error", signal: AbortSignal.timeout(10000),
    headers: { "Content-Type": "application/json" }, body: JSON.stringify(body),
  });
  const result = await response.json();
  if (view !== staffView()) throw new DirectoryFailure("denied");
  if (response.status === 403) throw new DirectoryFailure("denied");
  if ((response.status === 409 || response.status === 400) && typeof result?.error === "string")
    throw new DirectoryFailure(result.error);
  if (!response.ok || !result?.run || !Array.isArray(result.cards) ||
      !result.cards.every((x:Card) => Object.hasOwn(people, x.subject))) throw new Error();
  return result;
}
const stamp = new Intl.DateTimeFormat("ru-RU", { timeZone: "Asia/Novosibirsk",
  day: "numeric", month: "short", year: "numeric", hour: "2-digit", minute: "2-digit" });

function Confirm({ card, cancel, submit }: { card: Card; cancel: () => void; submit: (reason: Reason) => void }) {
  const ref = useRef<HTMLDialogElement>(null);
  const player = card.subject === "player" || card.subject === "guest";
  const [reason, setReason] = useState<Reason>(card.archived ? "restore" : player ? "request" : "ended");
  useEffect(() => {
    const dialog = ref.current!;
    dialog.showModal();
    return () => dialog.close();
  }, []);
  return <dialog ref={ref} className={c.review} aria-labelledby="confirm-title" aria-describedby="impact"
    onCancel={event => { event.preventDefault(); cancel(); }}>
    <div className={c.line}>
      <h2 id="confirm-title">{card.archived ? "Восстановить профиль?" : "Перенести в архив?"}</h2>
      <button className={c.close} aria-label="Закрыть" onClick={cancel}>×</button>
    </div>
    <p><strong>{people[card.subject].join(" · ")}</strong></p>
    <p id="impact">{card.archived ? "Профиль снова появится в клубе. Для входа по коду понадобится новый код." :
      "Доступ в клуб закроется. История записей, оплат и возвратов сохранится. Профиль можно восстановить."}</p>
    {!card.archived && (player ? <label className={s.reason}>Причина
      <select name="reason" value={reason} onChange={event => setReason(event.target.value as Reason)}>
        <option value="request">{reasons.request}</option><option value="inactive">{reasons.inactive}</option>
      </select>
    </label> : <p>{reasons.ended}</p>)}
    <button className={card.archived ? c.primary : c.danger} onClick={() => submit(reason)}>
      {card.archived ? "Восстановить" : "Перенести в архив"}</button>
    <button onClick={cancel}>Отмена</button>
  </dialog>;
}

function Details({ card, locked, edit, ...scope }: DirectoryScope & { card: Card; edit?: () => void }) {
  const [name, role] = people[card.subject];
  const conflict = card.blocker && conflicts[card.blocker];
  const books = ["player", "guest", "coach"].includes(card.subject);
  return <>
    <div className={s.person}>
      <span className={s.avatar} aria-hidden="true">{name[0]}</span>
      <div><h2>{name}</h2><p>{role} · Версия {card.revision}</p></div>
      <span className={s.state} data-archived={card.archived}>{card.archived ? "В архиве" : "Активен"}</span>
    </div>
    <div className={s.controls}>
      {conflict ? <p>{conflict[0]}. {card.canManage && "Архивация пока недоступна."}{" "}
        <a href={conflict[1]}>{conflict[2]} →</a></p> :
        !card.canManage ? <p>{card.subject === "coach" ? "Управлять профилем может владелец." :
          "Для работы клуба этот профиль должен оставаться активным."}</p> :
        <>
          <p>{card.archived ? "Вход закрыт. История сохранена." : "Доступ в клуб открыт."}</p>
          <button disabled={locked || !edit} aria-haspopup="dialog" onClick={edit} className={card.archived ? c.primary : undefined}>
            {card.archived ? "Восстановить профиль" : "В архив"}</button>
        </>}
    </div>
    {books && <HistorySection {...scope} locked={locked} card={card} part="visits"
      render={v => "number" in v && <li key={v.number}>
        <div><strong>{v.game ? "Открытая игра" : "Бронь"} · Корт {v.court}</strong>
          <time dateTime={v.starts}>{stamp.format(new Date(v.starts))} ·{" "}
            <span className={s.reference} translate="no">MG-{String(v.number).padStart(4, "0")}</span></time></div>
        <span>{statuses[v.status]}</span>
      </li>}/>}
    <HistorySection {...scope} locked={locked} card={card} part="events"
      render={e => "revision" in e && <li key={e.revision}>
        <div><strong>{e.reason !== "restore" && "В архиве · "}{reasons[e.reason]}</strong>
          <time dateTime={e.at}>{stamp.format(new Date(e.at))} · {people[e.actor][1]}</time></div>
        <span>Версия {e.revision}</span>
      </li>}/>
    <p className={s.note}>Время Новосибирска · {books ? "До 5 записей и 6 изменений" : "До 6 изменений"} на странице</p>
  </>;
}

export default function People({ initialRole: suggested }: { initialRole: Role }) {
  const staff = useStaff();
  const initialRole = staff?.actor === "owner" || staff?.actor === "admin" ? staff.actor : suggested;
  const [role, setRole] = useState(initialRole);
  const [data, setData] = useState<ResponseData & { generation: number }>();
  const [busy, setBusy] = useState(true);
  const [feedback, setFeedback] = useState<Feedback>();
  const [filter, setFilter] = useState<Filter>("all");
  const [term, setTerm] = useState("");
  const [selected, setSelected] = useState<Subject>("player");
  const [confirm, setConfirm] = useState<Card>();
  const detail = useRef<HTMLElement>(null);
  const list = useRef<HTMLDivElement>(null);
  const search = useRef<HTMLInputElement>(null);
  const message = useRef<HTMLDivElement>(null);
  const sequence = useRef(0);
  const locked = busy || !!feedback?.error;

  async function send(actor: Role, command?: Mutation, initial = false, finish?: MissingChange) {
    const id = ++sequence.current;
    const view = staff?.view;
    let journal: ReturnType<typeof cardJournal> | undefined;
    let checking = false, storage = false;
    setBusy(true);
    setFeedback(undefined);
    try {
      if (staff && command) {
        if (!data?.cardPartition || data.run !== command.run) throw new DirectoryFailure("reset");
        storage = true;
        journal = cardJournal({run: data.run, cardPartition: data.cardPartition});
        journal.stage(command.key);
        storage = false;
      }
      const request = command ? { ...command, cardPartition: staff ? data?.cardPartition : undefined }
        : { actor, action: "read", track: staff ? true : undefined };
      let result = await directoryRequest(request, view);
      if (id !== sequence.current) return;
      if (command) {
        const card = result.cards.find(x => x.subject === command.subject);
        if (!card || result.run !== command.run || !["applied", "duplicate"].includes(result.result) ||
            !Number.isInteger(card.revision) || card.revision < command.revision + 1 ||
            (card.revision === command.revision + 1 && card.archived !== (command.action === "archive")) ||
            (staff && (result.key !== command.key || result.cardPartition !== data?.cardPartition))) throw new Error();
        journal?.clear(command.key);
        setSelected(card.subject);
        setFilter(old => old === "all" ? old : card.archived ? "archive" : "active");
        setFeedback({ text: people[card.subject][0] + (card.archived ? " · Профиль в архиве." : " · Профиль активен.") +
          (result.result === "duplicate" ? " Запрос уже обработан." : "") });
        if (result.result === "applied" || card.revision === command.revision + 1) accessChanged("directory");
      } else {
        if (result.result !== "read") throw new Error();
        if (staff && result.cardPartition) {
          const { run, cardPartition } = result;
          storage = true;
          journal = cardJournal({ run, cardPartition });
          const key = journal.load();
          storage = false;
          if (key) {
            checking = true;
            result = await directoryRequest({ actor, action: "lookup", run, cardPartition, key }, view);
            if (id !== sequence.current) return;
            const { waiting, record } = journal.resolve(key, result, finish);
            if (waiting) {
              setFeedback({ error: true, check: true, waiting, text:
                "В журнале пока нет вашего изменения. При завершении проверим ещё раз." });
            } else if (record) {
              const card = result.cards.find(x => x.subject === record.subject)!;
              if (card.revision === record.revision) accessChanged("directory");
              setSelected(record.subject);
              setTerm("");
              setFilter("all");
              const action = record.archived ? "Вы перенесли профиль в архив." : "Вы восстановили профиль.";
              const now = card.revision === record.revision ? "" :
                (card.archived ? " Сейчас профиль в архиве." : " Сейчас профиль активен.") + " Версия " + card.revision + ".";
              setFeedback({ text: people[record.subject][0] + " · " + action + " Версия " + record.revision + "." + now });
            } else setFeedback({ text: "Сверка завершена. В журнале нет вашего изменения. Проверьте карточку." });
          }
        }
        if (!checking && !initial) setFeedback({ text: "Список обновлён." });
      }
      setData({ ...result, generation: id });
    } catch (error) {
      if (id !== sequence.current) return;
      const code = error instanceof DirectoryFailure ? error.message : "";
      if (code === "denied" || code === "reset" || checking || storage) setData(undefined);
      if (storage) {
        setFeedback({ error:true, text: "Не удалось проверить сохранённый запрос вкладки. Новое изменение не отправлено. Проверьте доступ к хранилищу." });
      } else if (code && (code === "denied" || code === "reset" || !checking)) {
        const reason = Object.hasOwn(conflicts, code) ? conflicts[code as keyof typeof conflicts][0] :
          code === "stale" ? "Карточка уже изменилась" : code === "reset" ? "Стенд перезапущен" :
            code === "denied" ? "Доступ ограничен" : "Не удалось выполнить действие";
        if (command && journal && (Object.hasOwn(conflicts, code) || code === "stale" || code === "invalid")) {
          try { journal.clear(command.key); } catch { /* Re-read pending state on refresh. */ }
        }
        setFeedback({ error: true, text: reason + ". Обновите список перед следующим действием." });
      } else if (checking || (command && staff)) {
        setData(undefined);
        setFeedback({ error: true, check: true, text: checking ?
          "Не удалось проверить журнал. Повторите проверку." : "Ответ потерян. Проверьте изменение в журнале." });
      } else setFeedback({ error: true, retry: command,
        text: command ? "Ответ потерян. Повторите тот же запрос, чтобы проверить результат." :
          "Не удалось загрузить список. Проверьте соединение и попробуйте ещё раз." });
    } finally { if (id === sequence.current) setBusy(false); }
  }

  const openDirectory = useEffectEvent((actor: Role) => { void send(actor, undefined, true); });
  useEffect(() => {
    setRole(initialRole);
    setData(undefined);
    setConfirm(undefined);
    setTerm("");
    setFilter("all");
    setSelected("player");
    openDirectory(initialRole);
    return () => { sequence.current++; };
  }, [initialRole, staff?.view]);
  useEffect(() => {
    if (feedback && !busy) message.current?.focus();
  }, [feedback, busy]);

  const query = term.trim().toLocaleLowerCase("ru");
  const matches = data?.cards.filter(card => (filter === "all" || card.archived === (filter === "archive")) &&
    people[card.subject].join(" ").toLocaleLowerCase("ru").includes(query)) ?? [];
  const card = matches.find(x => x.subject === selected) ?? matches[0];

  return <div className={c.club}>
    <a href="#directory" className={c.skip}>К списку</a>
    {staff ? <StaffHeader user={staff}/> : <header className={c.top}>
      <div className={c.brand}><Wordmark/><span>Тестовый клуб</span></div>
      <label className={c.role}><span>Сменить роль</span>
        <select name="role" aria-label="Сменить роль" value={role} disabled={busy || !!feedback?.retry}
          onChange={event => {
            const next = event.target.value as Role;
            setRole(next); setData(undefined); setTerm(""); setFilter("all"); setSelected("player");
            void send(next);
          }}>
          <option value="admin">Администратор</option><option value="owner">Владелец</option>
        </select>
      </label>
      <a className={c.jump} href="/club">Расписание</a>
      {role === "owner" && <a className={c.jump} href="/club/settings">Настройки</a>}
    </header>}
    <main className={s.main} id="directory" tabIndex={-1} aria-busy={busy}>
      <div className={s.title}>
        <h1>Люди клуба</h1>
        <button disabled={busy || !!feedback?.retry} onClick={() => void send(role)}>
          <svg width="18" height="18" viewBox="0 0 24 24" fill="none" stroke="currentColor"
            strokeWidth="2" strokeLinecap="round" strokeLinejoin="round" aria-hidden="true">
            <path d="M20 5v6h-6M4 19v-6h6M20 11a8 8 0 0 0-14-4M4 13a8 8 0 0 0 14 4"/>
          </svg>{busy ? "Загрузка…" : "Обновить"}
        </button>
      </div>
      {feedback && <div role="status" tabIndex={-1} ref={message} className={feedback.error ? c.warning : c.success}>
        <span className={c.request}>{feedback.text}</span>
        {feedback.error && <button onClick={() => void send(role, feedback.retry)}>
          {feedback.check ? "Проверить изменение" : feedback.retry ? "Повторить запрос" : "Загрузить заново"}</button>}
        {feedback.waiting && <button onClick={() => void send(role, undefined, false, feedback.waiting)}>
          Завершить сверку</button>}
      </div>}
      {data && staff && !data.cardPartition && <p className={c.warning} role="status">
        Для изменения доступа обновите историю клиентов на копии клуба. Карточки доступны для просмотра.
      </p>}
      {data && <div className={s.grid} data-people-ready="">
        <div ref={list} className={s.list}>
          <div className={s.search}>
            <svg width="20" height="20" viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth="2"
              strokeLinecap="round" aria-hidden="true"><circle cx="10" cy="10" r="7"/><path d="m15 15 6 6"/></svg>
            <input ref={search} name="search" autoComplete="off" type="search" value={term}
              aria-label="Поиск по имени или роли" placeholder="Имя или роль…" onChange={e => setTerm(e.target.value)}/>
          </div>
          <div className={s.filters} role="group" aria-label="Статус доступа">
            {(Object.keys(filters) as Filter[]).map(id => <button key={id} aria-pressed={id === filter}
              onClick={() => setFilter(id)}>{filters[id]}</button>)}
          </div>
          <p className={s.count} aria-live="polite">Показано {matches.length} из {data.cards.length}</p>
          {matches.map(x => <button className={s.row} key={x.subject} aria-pressed={card === x}
            aria-controls="profile" onClick={() => {
              setSelected(x.subject);
              requestAnimationFrame(() => detail.current?.focus());
            }}>
            <span className={s.initial} aria-hidden="true">{people[x.subject][0][0]}</span>
            <span>{people[x.subject][0]}<small>{people[x.subject][1]}</small></span>
            {x.archived && <small>В архиве</small>}
            <span aria-hidden="true">›</span>
          </button>)}
          {!matches.length && <div className={s.none}>
            <p>{term ? "Никого не нашли." : filter === "archive" ? "Архив пуст." : "Нет активных профилей."}</p>
            <button onClick={() => { setTerm(""); setFilter("all"); search.current?.focus(); }}>Сбросить фильтры</button>
          </div>}
        </div>
        {card && <article ref={detail} className={s.detail} tabIndex={-1} id="profile"
          aria-label={"Карточка · " + people[card.subject][0]}>
          <button className={s.back} onClick={() => list.current?.querySelector<HTMLButtonElement>(
            "button[aria-controls=profile][aria-pressed=true]")?.focus()}>← К списку</button>
          <Details key={data.generation + card.subject} card={card} locked={locked}
            edit={staff && !data.cardPartition ? undefined : () => setConfirm(card)}
            actor={role} run={data.run} onLost={text => {
              setConfirm(undefined);
              setData(undefined);
              setFeedback({ error: true, text });
            }}/>
        </article>}
      </div>}
      <p className={s.note}>Локальный стенд · Все профили вымышлены</p>
      {confirm && data && <Confirm card={confirm} cancel={() => {
        setConfirm(undefined);
        requestAnimationFrame(() => detail.current?.querySelector<HTMLButtonElement>("[aria-haspopup=dialog]")?.focus());
      }} submit={reason => {
        setConfirm(undefined);
        void send(role, { key: crypto.randomUUID(), run: data.run, actor: role, subject: confirm.subject,
          revision: confirm.revision, reason, action: confirm.archived ? "restore" : "archive" });
      }}/>}
    </main>
  </div>;
}
