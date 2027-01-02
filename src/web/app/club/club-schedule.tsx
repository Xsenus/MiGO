import { useLayoutEffect, useRef, useState } from "react";
import type { Booking, Calendar, ReceiptPrice, Slot, Trainer } from "./contract";
import { amount, type Draft } from "./use-calendar";
import { available, coachHours, type coachOptions } from "./coach-options";
import s from "./club.module.css";

const rubles = new Intl.NumberFormat("ru-RU", {
  style: "currency", currency: "RUB", minimumFractionDigits: 0, maximumFractionDigits: 2,
});
const dayLabel = new Intl.DateTimeFormat("ru-RU", { day: "numeric", month: "long", timeZone: "UTC" });
const weekday = new Intl.DateTimeFormat("ru-RU", { weekday: "short", timeZone: "UTC" });
const month = new Intl.DateTimeFormat("ru-RU", { month: "long", year: "numeric", timeZone: "UTC" });
const shortMonth = new Intl.DateTimeFormat("ru-RU", { month: "short", timeZone: "UTC" });
const fullDate = new Intl.DateTimeFormat("ru-RU", {
  weekday: "short", day: "numeric", month: "long", year: "numeric", timeZone: "UTC",
});
export const day = (date: string) => dayLabel.format(new Date(date));
// Converting large integer amounts to binary fractions can change the last kopeck.
export const price = (kopecks: number) => rubles.format(Number.isSafeInteger(kopecks)
  ? `${kopecks}e-2` as `${number}` : kopecks / 100);
export const period = (start: string) => start + "–" + String(Number(start.slice(0, 2)) + 1).padStart(2, "0") + ":00";

export function BookingCost({ court, coach, total }: Pick<ReceiptPrice, "court" | "coach" | "total">) {
  return <dl className={s.costs} aria-label="Стоимость занятия">
    {coach != null && <>
      <div><dt>Аренда корта</dt><dd>{price(court)}</dd></div>
      <div><dt>Тренер</dt><dd>{coach === 0 ? "Без доплаты" : price(coach)}</dd></div>
    </>}
    <div className={coach == null ? undefined : s.costSum}>
      <dt>{coach == null ? "Корт без тренера" : "Итого"}</dt><dd>{price(total)}</dd>
    </div>
  </dl>;
}

export const clock = (value: number) => String(value).padStart(2, "0") + ":00";
export function shift(trainer: Trainer, date: string) {
  const offset = (new Date(date).getUTCDay() + 6) % 7 * 2;
  const from = trainer.hours[offset], until = trainer.hours[offset + 1];
  return from ? clock(from) + "–" + clock(until) : "Выходной";
}

export function CoachWeek({ calendar, draft, change }: Pick<Props, "calendar" | "draft" | "change">) {
  const trainer = calendar.coaches?.[0];
  if (!trainer) return null;
  return <section aria-label="Мои смены" className={s.shifts}>
    {calendar.days.map(date => {
      const lessons = calendar.bookings.filter(b => b.date === date && b.status !== "cancelled").length;
      return <button key={date} type="button" aria-pressed={draft.date === date}
        aria-current={date === calendar.days[0] ? "date" : undefined}
        onClick={() => change({ ...draft, date })}>
        <span>{weekday.format(new Date(date))}, {day(date)}</span>
        <b>{shift(trainer, date)}</b>
        <span>Занятий · {lessons}</span>
      </button>;
    })}
  </section>;
}

type Props = {
  calendar: Calendar;
  draft: Draft;
  change: (next: Draft) => void;
  admin: boolean;
  locked: boolean;
  lostHour?: string;
  moving?: Booking;
  reveal: (booking: Booking) => void;
};

export function Dates({ calendar, draft, change }: Pick<Props, "calendar" | "draft" | "change">) {
  const first = calendar.days[0], last = calendar.days[calendar.days.length - 1];
  const spansMonths = first.slice(0, 7) !== last.slice(0, 7);
  return (
    <>
      <div className={s.line}>
        <h2 id="days" tabIndex={-1}>День игры</h2>
        <span className={s.month}>
          <svg width="16" height="16" viewBox="0 0 24 24" fill="none" stroke="currentColor"
            strokeWidth="1.8" strokeLinecap="round" aria-hidden="true">
            <rect x="3" y="5" width="18" height="16" rx="3"/><path d="M7 3v4m10-4v4M3 10h18"/>
          </svg>
          <span>{month.format(new Date(first))}{spansMonths && " – " + month.format(new Date(last))}</span>
        </span>
      </div>
      <div className={s.days} role="radiogroup" aria-labelledby="days">
        {calendar.days.map(date => (
          <label key={date} className={s.day}>
            <input type="radio" name="date" checked={date === draft.date} value={date}
              aria-current={date === first ? "date" : undefined}
              aria-label={fullDate.format(new Date(date))}
              onChange={() => change({ ...draft, date, start: undefined })}/>
            <span>{weekday.format(new Date(date))}</span>
            <b>{Number(date.slice(-2))}</b>
            {spansMonths && <small>{shortMonth.format(new Date(date)).replace(/\.$/, "")}</small>}
          </label>
        ))}
      </div>
    </>
  );
}

function WeekOptions({ calendar, draft, change, moving }: Pick<Props, "calendar" | "draft" | "change" | "moving">) {
  const [court, setCourt] = useState("");
  const [hour, setHour] = useState("");
  const courts = [...new Set(calendar.slots.map(slot => slot.court))].sort((a, b) => a - b);
  const hours = [...new Set(calendar.slots.map(slot => slot.start))].sort();
  const courtFilter = courts.includes(Number(court)) ? court : "";
  const hourFilter = hours.includes(hour) ? hour : "";
  const panel = useRef<HTMLDetailsElement>(null);
  const focusSlot = useRef(false);
  useLayoutEffect(() => {
    if (!focusSlot.current || !panel.current) return;
    focusSlot.current = false;
    panel.current.open = false;
    panel.current.closest("[data-club-calendar]")?.querySelector<HTMLInputElement>('input[name="slot"]:checked')?.focus();
  }, [draft]);

  const options = new Map<string, { first: Slot; count: number }>();
  for (const slot of calendar.slots) {
    if ((courtFilter && slot.court !== Number(courtFilter)) || (hourFilter && slot.start !== hourFilter)) continue;
    if (slot.elapsed || !available(slot, draft, moving)) continue;
    if (moving?.payment === "paid" && amount(slot, draft) !== moving.price) continue;
    const entry = options.get(slot.date);
    if (!entry) {
      options.set(slot.date, { first: slot, count: 1 });
      continue;
    }
    entry.count++;
    const { first } = entry;
    if (slot.start < first.start || (slot.start === first.start && slot.court < first.court)) entry.first = slot;
  }

  function choose({ date, start, court }: Slot) {
    focusSlot.current = true;
    change({ ...draft, date, start, court });
  }

  return <details ref={panel} className={s.weekOptions} data-week-options="">
    <summary>Свободное время на неделю</summary>
    <div role="group" aria-label="Поиск свободного времени" className={s.weekFilters}>
      <label>Корт
        <select name="week-court" value={courtFilter} onChange={event => setCourt(event.target.value)}>
          <option value="">Все корты</option>
          {courts.map(id => <option key={id} value={id}>Корт {id}</option>)}
        </select>
      </label>
      <label>Начало
        <select name="week-hour" value={hourFilter} onChange={event => setHour(event.target.value)}>
          <option value="">Любое время</option>
          {hours.map(time => <option key={time} value={time}>{time}</option>)}
        </select>
      </label>
    </div>
    <p role="status">{options.size
      ? <>Дней со свободным временем · {options.size}. Показан первый час каждого дня. Корты считаются отдельно.</>
      : "На этой неделе нет подходящего времени."}
      {moving?.payment === "paid" && <> Для переноса подходят только варианты за {price(moving.price)}.</>}
    </p>
    <ol role="list">
      {calendar.days.map((date, index) => {
        const entry = options.get(date);
        const label = <time dateTime={date}>{index === 0 ? "Сегодня" : weekday.format(new Date(date))}, {day(date)}</time>;
        if (!entry) return <li key={date}><div>{label}<span>Нет свободных часов</span></div></li>;
        const { first, count } = entry;
        return <li key={date}>
          <button type="button" onClick={() => choose(first)}>
            {label}
            <span>Вариантов · {count}</span>
            <b>{period(first.start)} · Корт {first.court}</b>
            {!draft.repair && <strong>{price(amount(first, draft))}</strong>}
          </button>
        </li>;
      })}
    </ol>
  </details>;
}

function SlotCell({ slot, booking, draft, change, moving, reveal }: Pick<Props, "draft" | "change" | "moving" | "reveal"> & {
  slot: Slot; booking?: Booking;
}) {
  const name = "Корт " + slot.court;
  const label = slot.start + " · " + name;
  const time = <><b className={s.mobile}>{slot.start}</b><span className={s.mobile}>{name}</span></>;
  if (!available(slot, draft, moving)) {
    const reason = slot.elapsed ? "Время прошло" : slot.available ? draft.coachId ? "Недоступно" : "Тренер занят" : "Занято";
    return booking ? (
      <a className={s.occupied} onClick={() => reveal(booking)} href={"#booking-" + booking.id}>
        {time}<span className={s.desktopLabel}>{label} </span>
        <strong>{booking.status === "maintenance" ? "Ремонт" : booking.player}</strong>
        <span className={s.hiddenLabel}> № {booking.number}</span>
        <span aria-hidden="true">↗</span>
      </a>
    ) : <span className={s.busySlot}>{time}<span className={s.desktopLabel}>{label} </span><span>{reason}</span></span>;
  }
  const value = draft.repair ? "Свободно" : price(amount(slot, draft));
  return (
    <label className={s.slot}>
      <input type="radio" name="slot" value={slot.start + "-" + slot.court}
        checked={draft.start === slot.start && draft.court === slot.court}
        aria-label={label + " · " + value}
        onChange={() => change({ ...draft, start: slot.start, court: slot.court })}/>
      {time}<span className={s.value}>{value}</span><span className={s.tick} aria-hidden="true">✓</span>
    </label>
  );
}

const plural = new Intl.PluralRules("ru-RU");
function coachCount(count: number) {
  if (!count) return "нет вариантов";
  const form = plural.select(count);
  return count + " " + (form === "one" ? "тренер" : form === "few" ? "тренера" : "тренеров");
}

function CoachCourts({ options, choose }: {
  options: ReturnType<typeof coachOptions>; choose: (slot: Slot, coachId: number) => void;
}) {
  return options.map(({ trainer, courts }) => (
    <div className={s.coachRow} role="group" key={trainer.id} aria-label={trainer.name}>
      <strong>{trainer.name}</strong>
      <div className={s.coachCourts}>
        {courts.map(slot =>
          <button type="button" key={slot.court} onClick={() => choose(slot, trainer.id)}>
            <span>Корт {slot.court}</span><b>{price(slot.coachedPrice)}</b>
            <span className={s.hiddenLabel}> · {slot.start} · {trainer.name}</span>
          </button>)}
      </div>
    </div>
  ));
}

function CoachSearch({ day, moving, choose, setFilter }: {
  day: ReturnType<typeof coachHours>; moving?: Booking; setFilter: (value: string) => void;
  choose: (slot: Slot, coachId: number) => void;
}) {
  const { hours, results, start, options } = day;
  if (!hours.length) return <p role="status">День завершён. Выберите другую дату.</p>;
  return <>
    <label className={s.coachHour}>Время занятия
      <select name="lesson-time" value={hours.includes(start) ? start : ""} onChange={event => setFilter(event.target.value)}>
        {!hours.includes(start) && <option value="" disabled>Выберите время</option>}
        {hours.map(time => <option key={time} value={time}>
          {period(time)} · {coachCount(results.get(time)?.length ?? 0)}
        </option>)}
      </select>
    </label>
    <p role="status">{options.length
      ? <>Свободных тренеров · {options.length}. В цену входят корт и тренер.</>
      : "Нет подходящих занятий. Выберите другое время или дату."}
      {moving?.payment === "paid" && <> Для переноса подходят только варианты за {price(moving.price)}.</>}
    </p>
    <CoachCourts options={options} choose={choose}/>
  </>;
}

function CoachOptions({ slots, trainers, draft, change, moving, date, locked, lostHour }: Pick<Props,
  "draft" | "change" | "moving" | "locked" | "lostHour"> & {
  slots: Slot[]; trainers: Trainer[]; date: string;
}) {
  const panel = useRef<HTMLDetailsElement>(null);
  const picked = useRef(false);
  const [expanded, setExpanded] = useState(false);
  const [filter, setFilter] = useState("");
  const search = coachHours(expanded && !locked ? slots : [], trainers, date,
    filter || draft.start || lostHour, moving);
  useLayoutEffect(() => {
    if (!picked.current || !panel.current) return;
    picked.current = false;
    const target = panel.current.closest("[data-club-calendar]")?.querySelector<HTMLInputElement>('input[name="slot"]:checked');
    panel.current.open = false;
    target?.focus({ preventScroll: true });
    target?.closest("label")?.scrollIntoView({ block: "center" });
  }, [draft]);

  function choose(slot: Slot, coachId: number) {
    picked.current = true;
    change({ ...draft, coach: true, coachId, date: slot.date, start: slot.start, court: slot.court });
  }

  return <details className={s.coachOptions} ref={panel} data-coach-options="" onToggle={event => {
    setExpanded(event.currentTarget.open);
    if (!event.currentTarget.open) setFilter("");
  }}>
    <summary>Свободные тренеры · <time dateTime={date}>{day(date)}</time></summary>
    {!expanded ? null : locked ? <p role="status">Для подбора тренера обновите расписание.</p> :
      <CoachSearch day={search} moving={moving} choose={choose} setFilter={setFilter}/>}
  </details>;
}

export function Schedule({ calendar, draft, change, admin, moving, reveal, locked, lostHour }: Props) {
  const slots = calendar.slots.filter(slot => slot.date === draft.date && (admin || !slot.elapsed));
  const courts = [...new Set(slots.map(slot => slot.court))].sort((a, b) => a - b);
  const hours = [...new Set(slots.map(slot => slot.start))].sort();
  const byTime = new Map(slots.map(slot => [slot.start + "/" + slot.court, slot]));
  const reservations = new Map(calendar.bookings
    .filter(b => b.date === draft.date && b.status !== "cancelled")
    .map(b => [b.start + "/" + b.court, b]));
  const trainer = calendar.coaches?.find(t => t.id === draft.coachId);
  const compare = !admin && calendar.coachAvailable !== false && calendar.coaches?.some(t => t.enabled);
  // A new selection must never relabel the confirmed lesson.
  const bookedCoach = moving?.coach && (moving.coachId == null && !calendar.coaches
    ? calendar.coachName : calendar.coaches?.find(t => t.id === moving.coachId)?.name);
  const count = slots.filter(slot => available(slot, draft, moving)).length;
  return (
    <>
      {admin && !moving &&
        <div className={s.options} role="group" aria-label="Действие администратора">
          <button type="button" aria-pressed={!draft.repair}
            onClick={() => change({ ...draft, repair: false })}>Ручная бронь</button>
          <button type="button" aria-pressed={draft.repair}
            onClick={() => change({ ...draft, repair: true, coach: false, coachId: undefined })}>Ремонт</button>
        </div>}
      {moving && <div className={s.transfer} role="group" aria-labelledby="transfer-title">
        <strong id="transfer-title">Перенос № {moving.number}</strong>
        <p>{day(moving.date)} · {period(moving.start)} · Корт {moving.court}</p>
        <p>{bookedCoach ? "Тренер в брони · " + bookedCoach : moving.coach ? "С тренером" : "Без тренера"}</p>
        <p>Выберите новое время или корт.{moving.payment === "paid" && " Сумма должна остаться прежней."}</p>
        <button type="button" onClick={() => {
          change({ ...draft, move: undefined, start: undefined });
          document.querySelector<HTMLInputElement>('[data-club-calendar] input[name="date"]:checked')?.focus();
        }}>
          Оставить как есть
        </button>
      </div>}
      {!draft.repair && <div className={s.filters}>
        {admin && !moving && <label>Игрок
          <select name="customer" disabled={calendar.players?.length === 0} value={draft.customer}
            onChange={event => change({ ...draft, customer: event.target.value as Draft["customer"] })}>
            {calendar.players?.length === 0 && <option value={draft.customer}>Нет активных игроков</option>}
            {(!calendar.players || calendar.players.includes("player")) && <option value="player">Саша</option>}
            {(!calendar.players || calendar.players.includes("guest")) && <option value="guest">Женя</option>}
          </select>
        </label>}
        <label>Тренер
          <select name="coach" value={draft.coach ? draft.coachId ?? "coach" : "none"} onChange={event => {
            const value = event.target.value;
            const next = { ...draft, coach: value !== "none",
              coachId: value === "none" || value === "coach" ? undefined : Number(value) };
            const slot = byTime.get(draft.start + "/" + draft.court);
            change(slot && !available(slot, next, moving) ? { ...next, start: undefined } : next);
          }}>
            <option value="none">Без тренера</option>
            {calendar.coachAvailable !== false && (calendar.coaches
              ? calendar.coaches.filter(t => t.enabled).map(t => <option key={t.id} value={t.id}>{t.name}</option>)
              : <option value="coach">С тренером · {calendar.coachName}</option>)}
          </select>
        </label>
      </div>}
      {trainer && draft.date && <p className={s.shiftNote} role="status">{trainer.name} · {shift(trainer, draft.date)}</p>}
      {compare && draft.date && calendar.coaches &&
        <CoachOptions date={draft.date} slots={slots} trainers={calendar.coaches}
          draft={draft} change={change} locked={locked} moving={moving} lostHour={lostHour}/>}
      {(!admin || draft.repair || moving || calendar.players?.length !== 0) &&
        <WeekOptions calendar={calendar} draft={draft} change={change} moving={moving}/>}
      <div className={s.line}>
        <h2 id="times">{admin ? "Расписание кортов" : compare && !trainer ? "Корты без тренера" : "Доступное время"}</h2>
        <span role="status">{slots.length > 0 ? count + " из " + slots.length + " свободно" : "День завершён"}</span>
      </div>
      {compare && trainer ? <p className={s.gridCoach}>
        Тренер · {trainer.name}{!count && ". На этот день нет свободных часов. Откройте «Свободные тренеры» или выберите другую дату."}
      </p> : !count && <p className={s.empty}>Нет свободного времени. Выберите другой день{draft.coach && " или игру без тренера"}.</p>}
      <div className={s.matrix} role="group" aria-labelledby="times">
        <div className={s.columns} aria-hidden="true">
          <span>Время</span>{courts.map(court => <span key={court}>Корт {court}</span>)}
        </div>
        {hours.map(start => (
          <div className={s.hour} key={start}>
            <span className={s.time}>{start}</span>
            {courts.map(court => {
              const key = start + "/" + court;
              const slot = byTime.get(key);
              return slot ? <SlotCell reveal={reveal} key={court} slot={slot} draft={draft} change={change} moving={moving}
                booking={reservations.get(key)}/> : <span className={s.gap} key={court}>—</span>;
            })}
          </div>
        ))}
      </div>
    </>
  );
}
