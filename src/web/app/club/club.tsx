"use client";

import { StaffHeader, useStaff } from "./staff/access";
import { ReceiptFinder } from "./receipt-finder";

import { useEffect, useRef, useState } from "react";
import type { Actor, Booking, ClubNotice, Command, Provider } from "./contract";
import type { TransferComparison } from "./transfer-comparison";
import { actions, amount, initial, roles, selected, useCalendar, usePendingNavigation } from "./use-calendar";
import { useAccessChange } from "./access-change";
import { Payment, providers } from "./payment";
import { messages, readInbox } from "./inbox";
import { Poster, Wordmark } from "./club-art";
import { BookingCost, CoachWeek, day, Dates, period, price, Schedule } from "./club-schedule";
import s from "./club.module.css";

type Review = { command: Omit<Command, "key">; booking?: Booking };
const delivery = { delivered: "доставлено", failed: "отказ", unknown: "результат неизвестен" };

function Inbox({ source, actor, locked, refresh }: {
  source?: ClubNotice[]; actor: Actor; locked: boolean; refresh?: () => void;
}) {
  const { entries: notices, incomplete } = readInbox(source);
  return <>
    {incomplete && <div className={s.warning} data-inbox-warning="">
      <p role="status">Уведомления загрузились не полностью.</p>
      {refresh && <button type="button" disabled={locked} onClick={refresh}>Обновить уведомления</button>}
    </div>}
    {notices.length > 0 && <details className={s.inbox} data-club-inbox="">
      <summary tabIndex={0}>Уведомления клуба · {notices.length}</summary>
      <a tabIndex={0} href={"/club/channels?role=" + actor}>Настроить каналы уведомлений</a>
      <p>Последние события по времени Новосибирска. Актуальный статус доступен в карточке записи или игры.</p>
      <ol>
        {notices.map((n, i) => {
          const path = n.kind === "court_offer" ? "wait" :
            ["decision","hold","seat_offer","game_cancelled","refund_requested"].includes(n.kind) ? "play" : null;
          return <li key={n.created + i}>
            <div>
              <time dateTime={n.created}>{day(n.created.slice(0,10))} · {n.created.slice(11,16)}</time>
              <strong>{messages[n.kind]}</strong>
              {n.deliveries === null && <span>Статус доставки недоступен</span>}
              {!!n.deliveries?.length && <span>Имитация · {n.deliveries.map(d =>
                (d.channel === "telegram" ? "Telegram" : "MAX") + " · " + delivery[d.outcome]).join(" → ")}</span>}
              <span>Корт {n.court} · {day(n.date)} · {period(n.start)}</span>
            </div>
            {path ? <a tabIndex={0} href={"/club/" + path} onClick={() => {
              try { sessionStorage.setItem("migo." + path + ".recipient", actor); } catch { /* use role selector */ }
            }}>{path === "wait" ? "К очереди" : "К играм"}</a> : <a tabIndex={0} href="#records">К записям</a>}
          </li>;
        })}
      </ol>
    </details>}
  </>;
}
const statuses = {
  confirmed: "Подтверждена", cancelled: "Отменена", attended: "Посещение отмечено", maintenance: "Ремонт",
};
const payments: Record<Booking["payment"], string> = {
  unpaid: "Без оплаты", paid: "Оплачено", requested: "Запрошен полный возврат",
  refunded: "Полный возврат подтверждён", review: "Возврат на проверке",
};
const paymentOptions = { ...payments, requested: "Возврат запрошен", refunded: "Возврат завершён" };
function paymentOf(booking: Booking) {
  return booking.game || booking.repair || booking.status === "maintenance" ? undefined : booking.payment;
}
const requests = {
  book: "Бронирование", move: "Перенос", cancel: "Отмена", repair: "Ремонт",
  attend: "Отметка о посещении", pay: "Тестовая оплата",
};

function RequestSummary({ command, booking }: { command: Command; booking?: Booking }) {
  const original = booking && booking.id === command.id && booking.version === command.version ? booking : undefined;
  const date = command.date ?? original?.date;
  const start = command.start ?? original?.start;
  const court = command.court ?? original?.court;
  const cost = command.price ?? original?.price;
  return <strong>
    {requests[command.action]}{original && <> № {original.number}</>}
    {booking && !original && !command.date && " · исходная версия записи изменилась"}
    {typeof date === "string" && typeof start === "string" && typeof court === "number" &&
      Number.isFinite(Date.parse(date)) && <> · {day(date)}, {start} · Корт {court}</>}
    {typeof cost === "number" && cost > 0 && <> · {price(cost)}</>}
  </strong>;
}

function PriceChange({ label, before, now }: { label: "Корт" | "Тренер" | "Итого"; before: number; now: number }) {
  if (label === "Тренер" && before === 0 && now === 0) return <p>Тренер · по-прежнему без доплаты</p>;
  const show = (value: number) => label === "Тренер" && value === 0 ? "без доплаты" : price(value);
  return before === now
    ? <p>{label} без изменений · {show(now)}</p>
    : <p>{label} · было {show(before)}, теперь {show(now)}</p>;
}

function ReviewDialog({ review, coachName, options, close, submit }: {
  review: Review; coachName: string; options: Provider[]; close: () => void; submit: (command: Command) => void;
}) {
  const [method, select] = useState<Provider>();
  const provider = method && options.includes(method) ? method : options[0];
  const ref = useRef<HTMLDialogElement>(null);
  function dismiss() {
    // Close while mounted so the browser can restore focus to the triggering control.
    ref.current?.close();
    close();
  }
  const { command, booking } = review;
  const { action } = command;
  const date = command.date ?? booking?.date;
  const start = command.start ?? booking?.start;
  const total = command.price ?? booking?.price;
  const repair = action === "repair" || booking?.status === "maintenance";
  const label = action === "cancel" && repair ? "Снять ремонт" : actions[action];
  const customer = command.customer ? (command.customer === "player" ? "Саша" : "Женя") : booking?.player;

  useEffect(() => {
    const node = ref.current!;
    node.showModal();
    return () => node.close();
  }, []);

  return (
    <dialog ref={ref} aria-labelledby="review-title" className={s.review}
      onCancel={event => { event.preventDefault(); dismiss(); }}>
      <div className={s.line}>
        <h2 id="review-title">{action === "book" ? "Проверьте запись" : label}</h2>
        <button type="button" className={s.close} aria-label="Закрыть" onClick={dismiss}>×</button>
      </div>
      {booking && <p>Запись № {booking.number}
        {action === "move" && <> · Сейчас {day(booking.date)}, {period(booking.start)}, корт {booking.court}</>}
      </p>}
      <dl className={s.details}>
        <div><dt>Дата</dt><dd>{date && day(date)}</dd></div>
        <div><dt>Время клуба</dt><dd>{start && period(start)}</dd></div>
        <div><dt>Корт</dt><dd>Корт {command.court ?? booking?.court}</dd></div>
        <div><dt>Длительность</dt><dd>60 минут</dd></div>
        {customer && !repair && <div><dt>Игрок</dt><dd>{customer}</dd></div>}
        {!repair && <div><dt>Тренер</dt><dd>{(command.coach ?? booking?.coach) ? coachName : "Без тренера"}</dd></div>}
      </dl>
      {!repair && total != null && (command.expectedCourtPrice != null
        ? <BookingCost court={command.expectedCourtPrice} coach={total - command.expectedCourtPrice} total={total}/>
        : <div className={s.total}><span>Итого</span><strong>{price(total)}</strong></div>)}
      {action === "cancel" && <p>
        {repair ? "Корт снова появится в расписании." : "Время освободится для других игроков."}
        {booking?.payment === "paid" && (booking.fullRefund
          ? " Если до начала останется не менее 24 часов, клуб запросит полный тестовый возврат. Позже — ручная проверка."
          : " До начала менее 24 часов. Возврат потребует ручной проверки.")}
      </p>}
      {action === "repair" && <p>Это время станет недоступно для бронирования.</p>}
      {action === "attend" && <p>После отметки перенести или отменить запись не получится.</p>}
      <p className={s.note}>Тестовый клуб. Деньги не списываются.</p>
      {action === "pay" && <Payment options={options} value={provider} choose={select}/>}
      <button type="button" disabled={action === "pay" && !provider} className={action === "cancel" ? s.danger : s.primary}
        onClick={() => submit({ ...command, ...(action === "pay" && { provider }), key: crypto.randomUUID() })}>{label}</button>
      <button type="button" onClick={dismiss}>Вернуться к выбору</button>
    </dialog>
  );
}

function BookingTime({ label, value }: { label: string; value: TransferComparison["before"] }) {
  return <div>
    <dt>{label}</dt>
    <dd>{day(value.date)} · <span className={s.when}>{period(value.start)} · Корт {value.court}</span></dd>
  </div>;
}

function BookingFinder({ bookings, reveal, chosenDay, blocked }: {
  bookings: Booking[]; reveal: (booking: Booking) => void; chosenDay?: string; blocked: boolean;
}) {
  const [query, setQuery] = useState("");
  const [submitted, submit] = useState(false);
  // Compare the entire reference as text. Leading zeroes are part of the number.
  const digits = submitted && query.trim().match(/^(?:№\s*)?(?:MG-)?([0-9]{4,19})$/i)?.[1];
  const matches = digits ? bookings.filter(row => row.number === "MG-" + digits) : [];
  const found = matches.length === 1 ? matches[0] : undefined;

  // Native toggle events can coalesce on a quick close and reopen.
  return <details className={s.finder}>
    <summary onClick={() => { setQuery(""); submit(false); }}>Найти по номеру</summary>
    <form role="search" aria-label="Поиск записи за неделю" onSubmit={event => {
      event.preventDefault();
      submit(true);
    }}>
      <label htmlFor="record-number">Номер записи</label>
      <span id="record-hint">За всю неделю · Например, MG-0042</span>
      <div className={s.line}>
        <input id="record-number" type="search" autoComplete="off" spellCheck={false}
          aria-describedby="record-hint" value={query} onChange={event => {
            setQuery(event.target.value);
            submit(false);
          }}/>
        <button type="submit">Найти</button>
      </div>
      <div aria-live="polite" aria-atomic="true">
        {submitted && (!digits ? <p>Введите полный номер, например MG-0042 или 0042.</p> :
          !matches.length ? <p>В текущем расписании такой записи нет. Проверьте номер или обновите расписание.</p> :
          !found ? <p>Номер встречается несколько раз. Обновите расписание.</p> : <>
            <strong>№ {found.number} · {statuses[found.status]}</strong>
            <p>{day(found.date)} · {period(found.start)} · Корт {found.court}</p>
            {chosenDay && chosenDay !== found.date && <p>Откроется другой день. Понадобится заново выбрать время.</p>}
            {!blocked && <a tabIndex={0} href={"#booking-" + found.id} onClick={() => reveal(found)}>К записи&nbsp;↓</a>}
          </>)}
      </div>
    </form>
  </details>;
}

function RecordWeek({ days, bookings, date, chosen, blocked, reveal }: {
  days: string[]; bookings: Booking[]; date?: string; chosen: boolean; blocked: boolean;
  reveal: (booking: Booking) => void;
}) {
  const byDay = new Map<string, { first: Booking; count: number }>();
  for (const booking of bookings) {
    const entry = byDay.get(booking.date);
    if (!entry) {
      byDay.set(booking.date, { first: booking, count: 1 });
      continue;
    }
    entry.count++;
    const { first } = entry;
    if (booking.start < first.start || (booking.start === first.start && booking.court < first.court))
      entry.first = booking;
  }
  const otherDays = bookings.some(b => b.date !== date);
  return <details className={s.recordWeek} data-record-week="">
    <summary>Записи за неделю · {bookings.length}</summary>
    {!bookings.length ? <p>За неделю нет записей по этим условиям.</p> : <>
      <p>{blocked ? "Переход к записям временно недоступен." :
        "Время ведёт к первой записи дня по выбранным фильтрам."}</p>
      {!blocked && chosen && otherDays && <p>При переходе на другой день понадобится заново выбрать время.</p>}
      <ol>
        {days.map(value => {
          const entry = byDay.get(value);
          const first = entry?.first;
          const label = first && first.start + " · Корт " + first.court;
          return <li key={value} aria-current={date === value ? "true" : undefined}>
            <div>
              <time dateTime={value}>{day(value)}</time>{date === value && " · Выбран"}
              <span>{entry ? "Записей · " + entry.count : "Нет записей"}</span>
            </div>
            {first && (blocked ? <span>{label}</span> :
              <a tabIndex={0} href={"#booking-" + first.id} aria-label={day(value) + " · " + label}
                onClick={() => reveal(first)}>{label}</a>)}
          </li>;
        })}
      </ol>
    </>}
  </details>;
}

function Reservation({ booking, actor, blocked, move, review, coachName }: {
  coachName?: string;
  booking: Booking; actor: Actor; blocked: boolean; move: () => void; review: (item: Review) => void;
}) {
  const { status, id, version, payment } = booking;
  const repair = status === "maintenance";
  const locked = actor === "coach";
  const admin = actor === "admin";
  const open = (action: "cancel" | "attend" | "pay") => review({ booking, command: { action, id, version } });
  return (
    <article id={"booking-" + id} tabIndex={-1} className={s.record}>
      <div className={s.line}>
        <span>№ {booking.number}</span>
        <strong className={s.badge} data-status={status}>{statuses[status]}</strong>
      </div>
      <h3>{day(booking.date)} · {period(booking.start)}</h3>
      <p>Корт {booking.court}{!repair && <>
        {booking.player && " · " + booking.player}{booking.coach && !locked && " · " + (coachName ?? "С тренером")}
      </>}</p>
      {booking.game && admin && !blocked && <a href="/club/play">К открытым играм</a>}
      {!locked && paymentOf(booking) && <div className={s.line}>
        <span>{payments[payment]}{booking.provider && " · " + providers[booking.provider]}</span><strong>{price(booking.price)}</strong>
      </div>}
      {!locked && (booking.canChange || booking.canAttend) &&
        <div role="group" aria-label={"Действия с записью № " + booking.number} className={s.operations}>
          {booking.canChange && <>
            {!admin && status === "confirmed" && payment === "unpaid" &&
              <button type="button" disabled={blocked} onClick={() => open("pay")}>Оплатить</button>}
            {!repair && <button type="button" disabled={blocked} onClick={move}>Перенести</button>}
            <button type="button" disabled={blocked} className={s.cancel} onClick={() => open("cancel")}>
              {repair ? "Снять ремонт" : "Отменить"}
            </button>
          </>}
          {admin && booking.canAttend &&
            <button type="button" disabled={blocked} onClick={() => open("attend")}>Отметить посещение</button>}
        </div>}
    </article>
  );
}

export default function Club() {
  const staff = useStaff();
  return <CalendarPage key={staff?.view}/>;
}

function ConnectionNotice({ offline, refresh }: { offline: boolean; refresh: () => void }) {
  const message = useRef<HTMLDivElement>(null);
  useEffect(() => {
    // The trigger for a dismissed review may now be disabled. Leave active edits alone.
    if (document.activeElement === document.body) message.current?.focus();
  }, [offline]);
  return <div ref={message} className={s.warning} role="status" tabIndex={-1}>
    {offline ? "Нет сети. Данные могут устареть. После подключения обновите расписание." : <>
      <span>Связь восстановлена. Перед подтверждением проверьте расписание.</span>
      <button type="button" onClick={refresh}>Сверить расписание</button>
    </>}
  </div>;
}

function CalendarPage() {
  const staff = useStaff();
  const [review, setReview] = useState<Review>();
  const club = useCalendar(() => setReview(undefined), !!review);
  const { actor, calendar, draft, change, pending, busy, offline, needsRefresh, notice } = club;
  const courtFilter = useRef<HTMLSelectElement>(null);
  const [court, filterCourt] = useState("");
  const [person, filterPerson] = useState("");
  const [status, filterStatus] = useState("");
  const [payment, filterPayment] = useState<Booking["payment"] | "">("");
  function resetFilters() { filterCourt(""); filterPerson(""); filterStatus(""); filterPayment(""); }
  const admin = actor === "admin";
  const trainer = actor === "coach";
  const player = !admin && !trainer;
  useAccessChange(kind => { if (player || kind === "directory") setReview(undefined); });
  const locked = busy || !!pending || offline || needsRefresh;
  const reading = busy && !pending && !club.checking;
  const keepPage = club.volatile && !!pending;
  usePendingNavigation(keepPage);
  const missingPlayer = admin && !draft.repair && !draft.move && calendar?.players?.length === 0;
  const slot = !missingPlayer && calendar ? selected(calendar, draft) : undefined;
  const moving = draft.move && calendar?.bookings.find(b => b.id === draft.move?.id);
  const total = slot && !draft.repair ? amount(slot, draft) : undefined;
  const wrongPrice = slot && moving?.payment === "paid" && total !== moving.price;
  const coachName = (id?: number | null) => calendar?.coaches?.find(t => t.id === id)?.name;
  const bookings = calendar?.bookings ?? [];
  const dayRecords = player ? bookings : bookings.filter(b => b.date === draft.date);
  const courts = admin && calendar ? [...new Set(calendar.slots.map(slot => slot.court))].sort((a, b) => a - b) : [];
  const selectedCourt = courts.includes(Number(court)) ? Number(court) : undefined;
  const selectedCoach = admin ? calendar?.coaches?.find(t => t.id === Number(person)) : undefined;
  const filtering = admin && !!(selectedCourt || selectedCoach || status || payment);
  const weekRecords = filtering ? bookings.filter(b => (!selectedCourt || b.court === selectedCourt) &&
    (!selectedCoach || b.coachId === selectedCoach.id) && (!status || b.status === status) &&
    (!payment || paymentOf(b) === payment)) : bookings;
  const records = filtering ? weekRecords.filter(b => b.date === draft.date) : dayRecords;
  const heading = player ? "Мои брони" : trainer ? "Мои тренировки" : "Записи на день";
  const target = notice?.id && calendar?.bookings.find(b => b.id === notice.id);

  function reveal(booking: Booking) {
    // The receipt can predate another administrator's move or a manual change of day.
    if (admin && booking.date !== draft.date) change({ ...draft, date: booking.date, start: undefined });
    if (!filtering) return;
    if (selectedCourt && booking.court !== selectedCourt) filterCourt("");
    if (selectedCoach && booking.coachId !== selectedCoach.id) filterPerson("");
    if (status && booking.status !== status) filterStatus("");
    if (payment && paymentOf(booking) !== payment) filterPayment("");
  }

  function check() {
    if (!slot || locked || wrongPrice) return;
    const time = { date: slot.date, start: slot.start, court: slot.court };
    const quote = { ...time, coach: draft.coach, coachId: draft.coachId, price: total,
      expectedCourtPrice: draft.coach ? slot.price : undefined };
    if (draft.repair && admin) setReview({ command: { ...time, action: "repair" } });
    else if (draft.move && moving) {
      setReview({ booking: moving, command: { ...quote, action: "move", id: moving.id, version: moving.version } });
    } else if (!draft.move) {
      setReview({ command: { ...quote, action: "book", customer: admin ? draft.customer : undefined } });
    }
  }

  return (
    <div className={s.club}>
      <a href="#club" className={s.skip}>К расписанию</a>
      {staff ? <StaffHeader user={staff}/> : <header className={s.top}>
        <div className={s.brand}><Wordmark/><span>Тестовый клуб</span></div>
        <label className={s.role}><span>Сменить роль</span>
          <select name="role" aria-label="Сменить роль" value={actor} disabled={busy || (club.volatile && !!pending)}
            onChange={event => {
              setReview(undefined);
              resetFilters();
              club.switchRole(event.target.value as Actor);
            }}>
            {Object.entries(roles).filter(([id]) => staff !== null || id === "player" || id === "guest").map(([id, name]) => <option key={id} value={id}>{name}</option>)}
          </select>
        </label>
        {keepPage && player && !calendar &&
          <a className={s.jump} tabIndex={0} href="/club/login" target="_blank" rel="noopener">Вход в новой вкладке</a>}
        {(calendar || reading) &&
          <a className={s.jump} tabIndex={calendar ? 0 : undefined} href={calendar ? "#records" : undefined}>{heading}</a>}
        {!keepPage && <>
          <a className={s.jump} tabIndex={0} href="/club/play">Открытые игры</a>
          <a className={s.jump} tabIndex={0} href="/club/wait">Очередь на корт</a>
          {admin && calendar && <a className={s.jump} tabIndex={0} href="/club/people">Люди клуба</a>}
          {staff === null ? <a className={s.jump} tabIndex={0} href="/club/staff">Вход для сотрудников</a> : <a className={s.jump} tabIndex={0} href="/club/reports">Отчёты</a>}
          <a className={s.jump} tabIndex={0} href="/club/login">Вход</a>
          {staff !== null && <a className={s.jump} tabIndex={0} href="/club/settings">Настройки</a>}
        </>}
      </header>}

      <main className={s.main} id="club" tabIndex={-1}>
        {club.volatile && <p className={s.warning} role="status">Браузер запретил сохранение. Не закрывайте вкладку до получения результата.</p>}
        {(offline || (needsRefresh && calendar && !pending && !busy && !notice?.error)) &&
          <ConnectionNotice offline={offline} refresh={club.refresh}/>}
        {busy ? !reading && <p className={s.progress} role="status">
          {club.checking ? "Проверяем результат…" : "Сохраняем изменения…"}
        </p> :
          pending || notice ? (
            <div className={pending || notice?.error ? s.warning : s.success} ref={club.feedback} tabIndex={-1} role="status">
              {pending ? <>
                <div className={s.request}>
                  {calendar && <RequestSummary command={pending.command}
                    booking={calendar.bookings.find(b => b.id === pending.command.id)}/>}
                  <p>{notice?.text ?? (club.missing
                    ? "Подтверждения пока нет. Можно проверить ещё раз или повторить тот же запрос."
                    : "Ответ не получен. Проверьте результат без повторной отправки.")}</p>
                </div>
                <button type="button" disabled={offline} onClick={club.checkPending}>Проверить результат</button>
                {club.missing === "retry" && <button type="button" disabled={offline} onClick={club.retry}>Повторить запрос</button>}
                {club.missing === "previous" && <button type="button" disabled={offline} onClick={club.finishCheck}>Завершить сверку</button>}
              </> : notice?.shifted && draft.date ? (
                <p>{notice.text} Показываем {day(draft.date)}.</p>
              ) : <>
                {notice?.previousPrice != null && slot && total != null ? <>
                  <div className={s.request}>
                    <strong>{notice.text}</strong>
                    {moving && <p>
                      <b>Текущая бронь</b> · {day(moving.date)} · <span className={s.when}>{period(moving.start)} · Корт {moving.court}</span>
                    </p>}
                    <p>{moving && <><b>Новое время</b> · </>}{day(slot.date)} ·{" "}
                      <span className={s.when}>{period(slot.start)} · Корт {slot.court}</span>
                      {" · "}{draft.coach ? coachName(draft.coachId) ?? calendar?.coachName : "Без тренера"}</p>
                    {notice.previousCourtPrice != null ? <>
                      <PriceChange label="Корт" before={notice.previousCourtPrice} now={slot.price}/>
                      <PriceChange label="Тренер" before={notice.previousPrice - notice.previousCourtPrice} now={total - slot.price}/>
                      <PriceChange label="Итого" before={notice.previousPrice} now={total}/>
                    </> : <p>Было {price(notice.previousPrice)} · Теперь {price(total)}</p>}
                    {wrongPrice && <p>Сумма должна совпадать с оплатой. Для переноса выберите время за {price(moving.price)}.</p>}
                  </div>
                  {!wrongPrice && <button type="button" disabled={locked} aria-haspopup="dialog" onClick={check}>
                    {notice.previousPrice === total ? "Проверить новые условия" : "Проверить новую цену"}
                  </button>}
                </> : notice?.error && target ? (
                  <div className={s.request}>
                    <strong>{notice.text}</strong>
                    <p>№ {target.number} · {statuses[target.status]}</p>
                    {notice.transfer ? <dl aria-label="Сравнение времени записи" className={s.timeComparison}>
                      <BookingTime label="Было" value={notice.transfer.before}/>
                      {notice.transfer.requested && <BookingTime label="Вы выбрали" value={notice.transfer.requested}/>}
                      <BookingTime label="Сейчас" value={target}/>
                    </dl> : <p>{day(target.date)} · {period(target.start)} · Корт {target.court}</p>}
                  </div>
                ) : target && notice?.receipt && (notice.rechecked || target.version !== notice.receipt.version) ? (
                  <div className={s.request}>
                    <strong>{notice.text}</strong>
                    {notice.receipt.price && <>
                      <p>Стоимость по исходной квитанции</p>
                      <BookingCost {...notice.receipt.price}/>
                    </>}
                    <p>{target.version === notice.receipt.version ? "Запись не изменилась." : "После этого запись изменили."}</p>
                    <p>Сейчас · {statuses[target.status]}</p>
                    <p>{day(target.date)} · <span className={s.when}>{period(target.start)} · Корт {target.court}</span></p>
                  </div>
                ) : notice?.receipt?.price && !notice.error ? (
                  <div className={s.request}>
                    <strong>{notice.text}</strong>
                    <BookingCost {...notice.receipt.price}/>
                  </div>
                ) : <p>{notice?.text}</p>}
                {target && <a tabIndex={0} href={"#booking-" + target.id} onClick={() => reveal(target)}>К записи&nbsp;↓</a>}
                {admin && notice?.receipt?.canRecheck ? <button type="button" disabled={offline} onClick={club.recheck}>
                  {notice.error ? "Повторить сверку" : "Сверить запись"}
                </button> : notice?.storage ? <button type="button" disabled={offline} onClick={club.restorePending}>
                  {notice.storage === "unavailable" ? "Проверить хранилище" : "Проверить сохранённую заявку"}
                </button> : notice?.error
                  ? <button type="button" disabled={offline} onClick={club.refresh}>Обновить расписание</button>
                  : !target && <p>Запись недоступна в текущем расписании.</p>}
              </>}
            </div>
          ) : null}
        {!keepPage && calendar && <Inbox key={actor} source={calendar.notices} actor={actor}
          locked={locked} refresh={notice?.error || pending ? undefined : club.refresh}/>}
        <div className={s.layout} data-view={player ? "player" : actor}>
          {player ? <Poster/> : <h1 className={s.staffTitle}>{trainer ? "Тренировки" : "Расписание"}</h1>}
          {reading && !calendar && <div className={s.loading}>
            <p className={s.progress} role="status">Обновляем расписание…</p>
          </div>}
          {calendar && <>
            <fieldset className={s.schedule} disabled={busy || !!pending} data-club-calendar=""
              aria-label="Расписание" aria-busy={busy}>
              {trainer && calendar.coaches?.length ? <>
                <h2 id="days" tabIndex={-1}>Мои смены</h2>
                <CoachWeek calendar={calendar} draft={draft} change={change}/>
              </> : <Dates calendar={calendar} draft={draft} change={change}/>}
              <div className={s.meta}>
                {reading ? <span role="status">Обновляем расписание…</span> :
                  <span>Время клуба · {calendar.zone === "Asia/Novosibirsk" ? "Новосибирск" : calendar.zone}</span>}
                <button type="button" disabled={offline} onClick={club.refresh}>
                  <svg width="16" height="16" viewBox="0 0 24 24" fill="none" stroke="currentColor"
                    strokeWidth="2" strokeLinecap="round" strokeLinejoin="round" aria-hidden="true">
                    <path d="M20 5v6h-6M4 19v-6h6M20 11a8 8 0 0 0-15-3M4 13a8 8 0 0 0 15 3"/>
                  </svg>Обновить
                </button>
              </div>
              {!trainer && <Schedule reveal={reveal} calendar={calendar} draft={draft} change={change}
                admin={admin} moving={moving} locked={locked}
                lostHour={notice?.lostLesson?.date === draft.date ? notice?.lostLesson?.start : undefined}/>}
            </fieldset>

            {!trainer && <div className={s.summaryArea}>
              <div className={s.summary} aria-label="Выбор" role="group" data-idle={!slot && !moving ? true : undefined}>
                <div aria-live="polite">
                  <span>{draft.date && day(draft.date)}{slot && " · Корт " + slot.court}</span>
                  <strong>{slot ? period(slot.start) : moving ? "Выберите новое время" : "Выберите время"}</strong>
                  {slot && <span>{draft.repair ? "Ремонт" : draft.coach ? coachName(draft.coachId) ?? "С тренером" : "Без тренера"}</span>}
                  {total != null && <b>{price(total)}</b>}
                  {wrongPrice && <span>Выберите время за {price(moving.price)}</span>}
                </div>
                <button type="button" className={s.primary} disabled={locked || !slot || wrongPrice}
                  aria-haspopup="dialog" onClick={check}>К проверке <span aria-hidden="true">→</span></button>
              </div>
            </div>}

            <div className={s.records} id="records" tabIndex={-1} role="region" aria-labelledby="record-heading">
              <div className={s.line}>
                <h2 id="record-heading">{heading}{trainer && draft.date && calendar.coaches && " · " + day(draft.date)}</h2>
                <a href="#days">К датам&nbsp;↑</a>
              </div>
              {admin && <BookingFinder bookings={calendar.bookings} reveal={reveal}
                chosenDay={draft.start ? draft.date : undefined} blocked={locked}/>}
              {admin && staff?.actor === "admin" && !pending && calendar.run && <ReceiptFinder
                key={calendar.run} view={staff.view} run={calendar.run} bookings={calendar.bookings}
                statuses={statuses} locked={locked} chosenDay={draft.start ? draft.date : undefined}
                reveal={reveal} refresh={club.refresh}/>}
              {(actor === "player" || actor === "guest") && !pending && calendar.run && calendar.clientPartition &&
                <ReceiptFinder key={calendar.run + actor + calendar.clientPartition}
                  client={{ actor, partition: calendar.clientPartition }} run={calendar.run} bookings={calendar.bookings}
                  statuses={statuses} locked={locked} reveal={reveal} refresh={club.refresh}/>}
              {admin && <div className={s.filters} role="group" aria-label="Фильтры записей">
                <label>Корт
                  <select ref={courtFilter} name="record-court" value={selectedCourt ?? ""}
                    onChange={event => filterCourt(event.target.value)}>
                    <option value="">Все корты</option>
                    {courts.map(id => <option key={id} value={id}>Корт {id}</option>)}
                  </select>
                </label>
                <label>Статус
                  <select name="record-status" value={status} onChange={event => filterStatus(event.target.value)}>
                    <option value="">Все статусы</option>
                    {Object.entries(statuses).map(([id, label]) => <option value={id} key={id}>{label}</option>)}
                  </select>
                </label>
                {calendar.coaches && <label>Тренер
                  <select name="record-coach" value={selectedCoach?.id ?? ""} onChange={event => filterPerson(event.target.value)}>
                    <option value="">Все записи</option>
                    {calendar.coaches.map(t => <option key={t.id} value={t.id}>{t.name}</option>)}
                  </select>
                </label>}
                <label>Оплата
                  <select name="record-payment" autoComplete="off" value={payment}
                    onChange={event => filterPayment(event.target.value as typeof payment)}>
                    <option value="">Все варианты</option>
                    {Object.entries(paymentOptions).map(([id, label]) => <option value={id} key={id}>{label}</option>)}
                  </select>
                </label>
              </div>}
              {admin && <div className={s.line}>
                <span role="status">{draft.date && day(draft.date)} · Найдено {records.length} из {dayRecords.length}
                  {payment && " · " + payments[payment]}
                  {selectedCoach && " · " + selectedCoach.name}</span>
                {filtering && <button type="button" onClick={() => {
                  resetFilters();
                  courtFilter.current?.focus();
                }}>Сбросить фильтры</button>}
              </div>}
              {admin && <RecordWeek days={calendar.days} bookings={weekRecords} date={draft.date}
                chosen={!!draft.start} blocked={locked} reveal={reveal}/>}
              {records.length === 0 ?
                <p className={s.empty}>{player ? "У вас пока нет броней. Выберите корт и время." : filtering && dayRecords.length ? "Нет записей по выбранным условиям." : "На этот день записей нет."}</p> :
                <div className={s.list}>
                  {records.map(booking => (
                    <Reservation key={booking.id} booking={booking} coachName={coachName(booking.coachId)} actor={actor} blocked={locked} review={setReview}
                      move={() => {
                        change({ ...initial, date: booking.date, coach: booking.coach, coachId: booking.coachId ?? undefined,
                          move: { id: booking.id, version: booking.version } });
                        document.getElementById("days")?.focus();
                      }}/>
                  ))}
                </div>}
            </div>
          </>}
        </div>
      </main>
      <footer className={s.footer}>Тестовые данные · Без реальных бронирований и списаний</footer>
      {review && calendar && <ReviewDialog review={review} options={calendar.providers ?? []}
        coachName={coachName(review.command.coachId ?? review.booking?.coachId) ?? calendar.coachName}
        close={() => setReview(undefined)} submit={command => {
          setReview(undefined);
          void club.submit(command);
        }}/>}
    </div>
  );
}
