import { useId, useRef, type FormEvent } from "react";
import { BookingCost, day, period, price } from "../club-schedule";
import type { Calendar, Command } from "../contract";
import { rememberCalendarRole } from "../use-calendar";
import c from "../club.module.css";
import s from "./play.module.css";

export type Policy = { order: "fifo" | "manual"; minutes: number; rejoin: boolean };
export type Player = "player" | "guest";
export type Actor = Player | "admin";
export const names = { player: "Саша", guest: "Женя" };
export type Target = { date: string; start: string; court: number; coach: boolean };
export type Line = Target & {
  id: string; revision: number; policy: Policy; waitingCount: number; waiting: boolean; canRejoin: boolean;
  free: boolean; booked: boolean; reserved: boolean; nominees?: Player[]; price: number; courtPrice?: number;
  offer?: { id: string; until: string };
};
export type Accept = Pick<Command, "price" | "invitation" | "expectedCourtPrice"> & Target & { action: "book" };

// Missing splits on legacy commands remain recoverable. A new coached offer needs both amounts.
export function invitationCost(total?: number, court?: number) {
  if (total == null || court == null || !Number.isSafeInteger(total) || !Number.isSafeInteger(court) ||
      court < 1 || court > 100_000_000 || total < court || total - court > 100_000_000) return;
  return { court, coach: total - court, total };
}
type Move = { id: string; revision: number; action: "wait" | "withdraw" | "invite" | "decline";
  offer?: string; nominee?: Player };
type Create = Target & { action: "create"; policy: Policy };

export const stamp = (value: string) => day(value.slice(0, 10)) + ", " + value.slice(11, 16);
export function readPolicy(form: FormData): Policy {
  return { order: form.get("order") === "manual" ? "manual" : "fifo",
    minutes: Number(form.get("minutes")), rejoin: form.has("rejoin") };
}
export function QueueFields() {
  return <div className={s.fields}>
    <label className={s.wide}>Кому предложить<select name="order">
      <option value="fifo">Первому в очереди</option><option value="manual">Выберет администратор</option>
    </select></label>
    <label className={s.wide}>Минут на ответ<input type="number" name="minutes" min="1" max="1440" defaultValue="15" required/></label>
    <label className={s.check}><input type="checkbox" name="rejoin" defaultChecked/>Разрешить повторную заявку</label>
  </div>;
}

export function NewLine({ calendar, lines, apply }: {
  calendar: Calendar; lines: Line[]; apply: (choice: Create) => void;
}) {
  const options = new Map<string, Target>();
  for (const { date, start, court, elapsed, available, withCoach } of calendar.slots) {
    if (elapsed) continue;
    for (const coach of [false, true]) {
      if (coach ? calendar.coachAvailable === false || withCoach : available) continue;
      if (lines.some(l => l.date === date && l.start === start && l.court === court && l.coach === coach)) continue;
      options.set([date, start, court, coach].join("/"), { date, start, court, coach });
    }
  }
  function submit(e: FormEvent<HTMLFormElement>) {
    e.preventDefault();
    const form = new FormData(e.currentTarget);
    const target = options.get(String(form.get("target")));
    if (target) apply({ action: "create", ...target, policy: readPolicy(form) });
  }
  return <form className={s.form} onSubmit={submit}>
    <h2>Новая очередь</h2>
    {options.size ? <>
      <div className={s.fields}>
        <label className={s.wide}>Занятое время<select name="target" required>
          {Array.from(options, ([key, t]) => <option value={key} key={key}>
            {day(t.date)} · {t.start} · Корт {t.court}{t.coach ? " + тренер" : ""}
          </option>)}
        </select></label>
      </div>
      <QueueFields/>
      <p>Если нужен тренер, приглашение появится, когда освободятся и корт, и тренер.</p>
      <button className={s.primary} type="submit">Открыть очередь</button>
    </> : <>
      <p>Нет занятого времени без очереди. Создайте бронь или закройте корт на ремонт, затем обновите список.</p>
      <a href="/club">Перейти к расписанию</a>
    </>}
  </form>;
}

export function LineCard({ line: l, actor, apply }: {
  line: Line; actor: Actor; apply: (choice: Move | Accept) => void;
}) {
  const dialog = useRef<HTMLDialogElement>(null);
  const offerId = useId();
  const offerContext = offerId + "-time " + offerId + "-rate " + offerId + "-until";
  const target = { date: l.date, start: l.start, court: l.court, coach: l.coach };
  const id = { id: l.id, revision: l.revision };
  const manual = l.policy.order === "manual";
  const label = l.offer ? "Ваше приглашение" : l.booked ? "Ваша бронь" : l.waiting ? "Вы в очереди" :
    l.reserved ? "Ждём ответа" : !l.free ? "Время занято" : "Время свободно";
  const subject = "Корт " + l.court + (l.coach ? " с тренером" : " без тренера");
  const cost = l.coach ? invitationCost(l.price, l.courtPrice) : undefined;
  const incomplete = l.coach && !cost;
  return <article className={s.game}>
    <div className={c.line}><h2 id={offerId+"-time"}>{day(l.date)} · {period(l.start)}</h2><strong className={s.phase}>{label}</strong></div>
    <p id={offerId+"-rate"}>{subject} · {price(l.price)} за час</p>
    <div className={s.capacity}>
      <span>В очереди <b>{l.waitingCount}</b></span>
      <span>{manual ? "Приглашает администратор" : "По порядку заявки"}</span>
      <span>На ответ до <b>{l.policy.minutes} мин</b></span>
    </div>
    {!l.policy.rejoin && !l.booked && <p>После выхода, отказа или истечения срока вернуться в эту очередь нельзя.</p>}
    {actor === "admin" ? <>
      {!!l.nominees?.length && <p>Ожидают {l.nominees.map(p => names[p]).join(", ")}</p>}
      {manual && l.free && !!l.nominees?.length && <div className={s.actions}>
        {l.nominees.map(nominee => <button key={nominee} onClick={() => apply({ action: "invite", nominee, ...id })}>
          Пригласить · {names[nominee]}
        </button>)}
      </div>}
    </> : <div className={s.actions}>
      {l.offer ? <>
        <b id={offerId+"-until"}>Ответьте до {stamp(l.offer.until)}</b>
        {incomplete && <p>Не удалось проверить стоимость корта и тренера. Обновите список.</p>}
        <button aria-describedby={offerContext} disabled={incomplete} className={s.primary}
          onClick={() => dialog.current?.showModal()}>Принять приглашение</button>
        <button aria-describedby={offerContext} onClick={() => apply({ action: "decline", offer: l.offer!.id, ...id })}>Отказаться</button>
        <dialog ref={dialog} className={c.review} aria-label="Подтверждение брони">
          <h2>Забронировать корт?</h2>
          <p>{day(l.date)} · {period(l.start)} · {subject}</p>
          {cost ? <BookingCost {...cost}/> : <p>{price(l.price)} за час.</p>}
          <p>Оплатить можно после бронирования в расписании.</p>
          <div className={s.actions}>
            <button onClick={() => dialog.current?.close()}>Назад</button>
            <button className={s.primary} disabled={incomplete} onClick={() => {
              dialog.current?.close();
              apply({ action: "book", ...target, price: l.price, expectedCourtPrice: cost?.court, invitation: l.offer!.id });
            }}>Подтвердить бронь</button>
          </div>
        </dialog>
      </> : l.waiting ? <button onClick={() => apply({ action: "withdraw", ...id })}>Выйти из очереди</button> :
        l.booked ? <a href="/club#records" onClick={() => rememberCalendarRole(actor)}>К моим бронированиям</a> :
        l.free && !l.waitingCount ? <a href="/club" onClick={() => rememberCalendarRole(actor)}>Выбрать время в расписании</a> :
        l.canRejoin ? <button className={s.primary} onClick={() => apply({ action: "wait", ...id })}>Встать в очередь</button> :
        <span>Повторная заявка закрыта</span>}
    </div>}
  </article>;
}
