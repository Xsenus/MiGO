import type { Booking, Calendar, Slot, Trainer } from "./contract";
import { available, type Draft } from "./use-calendar";
import s from "./club.module.css";

const rubles = new Intl.NumberFormat("ru-RU", {
  style: "currency", currency: "RUB", minimumFractionDigits: 0, maximumFractionDigits: 2,
});
const dayLabel = new Intl.DateTimeFormat("ru-RU", { day: "numeric", month: "long", timeZone: "UTC" });
const weekday = new Intl.DateTimeFormat("ru-RU", { weekday: "short", timeZone: "UTC" });
const month = new Intl.DateTimeFormat("ru-RU", { month: "long", year: "numeric", timeZone: "UTC" });
export const day = (date: string) => dayLabel.format(new Date(date));
export const price = (kopecks: number) => rubles.format(kopecks / 100);
export const period = (start: string) => start + "–" + String(Number(start.slice(0, 2)) + 1).padStart(2, "0") + ":00";
export const amount = (slot: Slot, draft: Draft) => draft.coach ? slot.coachedPrice : slot.price;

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
  moving?: Booking;
  reveal: (booking: Booking) => void;
};

export function Dates({ calendar, draft, change }: Pick<Props, "calendar" | "draft" | "change">) {
  return (
    <>
      <div className={s.line}>
        <h2 id="days" tabIndex={-1}>День игры</h2>
        {draft.date && <span className={s.month}>
          <svg width="16" height="16" viewBox="0 0 24 24" fill="none" stroke="currentColor"
            strokeWidth="1.8" strokeLinecap="round" aria-hidden="true">
            <rect x="3" y="5" width="18" height="16" rx="3"/><path d="M7 3v4m10-4v4M3 10h18"/>
          </svg>{month.format(new Date(draft.date))}
        </span>}
      </div>
      <div className={s.days} role="radiogroup" aria-labelledby="days">
        {calendar.days.map(date => (
          <label key={date} className={s.day}>
            <input type="radio" name="date" checked={date === draft.date} value={date}
              aria-label={weekday.format(new Date(date)) + ", " + day(date)}
              onChange={() => change({ ...draft, date, start: undefined })}/>
            <span>{weekday.format(new Date(date))}</span>
            <b>{Number(date.slice(-2))}</b>
          </label>
        ))}
      </div>
    </>
  );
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

export function Schedule({ calendar, draft, change, admin, moving, reveal }: Props) {
  const slots = calendar.slots.filter(slot => slot.date === draft.date && (admin || !slot.elapsed));
  const courts = [...new Set(slots.map(slot => slot.court))].sort((a, b) => a - b);
  const hours = [...new Set(slots.map(slot => slot.start))].sort();
  const byTime = new Map(slots.map(slot => [slot.start + "/" + slot.court, slot]));
  const reservations = new Map(calendar.bookings
    .filter(b => b.date === draft.date && b.status !== "cancelled")
    .map(b => [b.start + "/" + b.court, b]));
  const trainer = calendar.coaches?.find(t => t.id === draft.coachId);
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
      {moving && <div className={s.transfer}>
        <strong>Перенос № {moving.number}</strong>
        <p>{day(moving.date)} · {period(moving.start)} · Корт {moving.court}</p>
        <p>Выберите новое время или корт.{moving.payment === "paid" && " Сумма должна остаться прежней."}</p>
        <button type="button" onClick={() => change({ ...draft, move: undefined, start: undefined })}>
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
      <div className={s.line}>
        <h2 id="times">{admin ? "Расписание кортов" : "Доступное время"}</h2>
        <span role="status">{slots.length > 0 ? count + " из " + slots.length + " свободно" : "День завершён"}</span>
      </div>
      {!count && <p className={s.empty}>Нет свободного времени. Выберите другой день{draft.coach && " или игру без тренера"}.</p>}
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
