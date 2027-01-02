"use client";

import Link from "next/link";
import { useEffect, useRef, useState } from "react";
import { fetchLessons, lessonClaim, lessonToken, sendLesson, validLessonClaim,
  type LessonCalculation, type LessonOption, type LessonPage, type LessonPlace } from "../../../../lib/receipt-history";
import { StaffHeader, useStaff } from "../access";
import c from "../../club.module.css";
import s from "./lesson.module.css";

const price = new Intl.NumberFormat("ru-RU");
// Keep digit groups intact when a large amount wraps on a phone.
function units(value: string) {
  return price.format(BigInt(value)).replaceAll("\u00a0", " ") + " ед.";
}

function elapsed(value: string) {
  const ticks = BigInt(value);
  const minutes = ticks / 600_000_000n;
  const seconds = ticks % 600_000_000n;
  const labels = minutes ? [minutes + " мин"] : [];
  if (seconds) {
    const fraction = String(seconds % 10_000_000n).padStart(7, "0").replace(/0+$/, "");
    labels.push(String(seconds / 10_000_000n) + (fraction ? "," + fraction : "") + " с");
  }
  return labels.join(" ");
}

function Calculation({ value, confirmed = false }: { value: LessonCalculation; confirmed?: boolean }) {
  const rates = [];
  let start = 0n;
  for (const part of value.parts) {
    rates.push(<div key={String(start)} className={s.rate}>
      <dt>{elapsed(part.durationTicks)}</dt>
      <dd>{units(part.hourlyRate)}/ч</dd>
    </div>);
    start += BigInt(part.durationTicks);
  }
  return <section className={s.calculation} aria-labelledby="price-detail">
    {confirmed ? <h2 id="price-detail">Расчёт при бронировании</h2> : <h3 id="price-detail">Расчёт цены</h3>}
    <dl>
      {rates}
      {value.discount !== "0" && <>
        <div className={c.line + " " + s.subtotal}><dt>По тарифу</dt><dd>{units(value.basePrice)}</dd></div>
        <div className={c.line}><dt>Скидка</dt><dd>−{units(value.discount)}</dd></div>
      </>}
    </dl>
  </section>;
}

const date = new Intl.DateTimeFormat("ru-RU", { dateStyle: "long", timeZone: "UTC" });
type Result = "loading" | "ready" | "checking" | "checked" | "failed" | "expired" | "closed" | "storage";
type Order = { row: LessonOption } & ({ status: "sending" | "looking" | "unknown"; recovery: string } |
  { status: "booked"; booking: string; place: LessonPlace; calculation: LessonCalculation });

function Moment({ value, day, offset }: { value: string; day?: boolean; offset?: boolean }) {
  return <time dateTime={value}>
    {day && date.format(new Date(value.slice(0, 10))) + " "}
    {value.slice(11, 16)}{offset && <small> UTC{value.slice(-6)}</small>}
  </time>;
}

function Interval({ row }: { row: LessonOption }) {
  const change = row.start.slice(-6) !== row.end.slice(-6);
  return <span>
    <Moment value={row.start} day offset={change} /> –{" "}
    <Moment value={row.end} day={row.start.slice(0, 10) !== row.end.slice(0, 10)} offset />
  </span>;
}

const messages: Partial<Record<Result, string>> = {
  closed: "Доступ закрыт. Войдите в кабинет заново.",
  expired: "Время или цена изменились. Обновите время и выберите занятие заново.",
  failed: "Не удалось загрузить занятия. Обновите время, чтобы повторить.",
  loading: "Ищем свободное время…",
  storage: "Не удалось сверить выбор в этой вкладке. Проверьте настройки браузера и обновите время. Новая отправка приостановлена.",
};

function savedChoice(key: string) {
  const saved = sessionStorage.getItem(key);
  if (saved === null) return;
  const data: unknown = JSON.parse(saved);
  if (!Array.isArray(data) || data.length !== 2 || !lessonToken(data[0]) || !validLessonClaim(data[1]) ||
      JSON.stringify(data) !== saved)
    throw new Error("Invalid saved choice");
  const [quote, start, end, minutes, minorUnits] = data[1];
  return { row: { quote, start, end, minutes, minorUnits }, recovery: data[0], status: "unknown" as const };
}

function stageChoice(key: string, value: string) {
  try {
    if (sessionStorage.getItem(key) !== null) return false;
    sessionStorage.setItem(key, value);
    return sessionStorage.getItem(key) === value;
  } catch { return false; }
}

function clearChoice(key: string, value: string) {
  try {
    if (sessionStorage.getItem(key) === value) sessionStorage.removeItem(key);
  } catch { /* A retained choice only allows a lookup. */ }
}

async function openSchedule(view: string, storage: string, signal: AbortSignal) {
  if (storage) {
    try {
      const saved = savedChoice(storage);
      if (saved) return saved;
    } catch { return "storage" as const; }
  }
  return fetchLessons(view, signal);
}

type ScheduleAccess = { view: string; partition?: string; proof?: string };

function useSchedule({ view, partition, proof }: ScheduleAccess) {
  const [page, setPage] = useState<LessonPage>();
  const [minutes, setMinutes] = useState(0);
  const [chosen, setChosen] = useState<LessonOption>();
  const [calculation, setCalculation] = useState<LessonCalculation>();
  const [result, setResult] = useState<Result>("loading");
  const [revision, setRevision] = useState(0);
  const active = useRef<AbortController | null>(null);
  const feedback = useRef<HTMLParagraphElement>(null);
  const location = useRef<HTMLParagraphElement>(null);
  const [order, setOrder] = useState<Order>();
  const lock = useRef(false);
  const storage = partition ? "migo.d5.lesson." + partition : "";

  useEffect(() => {
    const controller = new AbortController();
    active.current = controller;
    const { signal } = controller;
    openSchedule(view, storage, signal).then(data => {
      if (signal.aborted) return;
      if (typeof data === "string") return setResult(data);
      if ("row" in data) return setOrder(data);
      setPage(data);
      setResult("ready");
    }).catch(() => { if (!signal.aborted) setResult("failed"); });
    return () => controller.abort();
  }, [revision, storage, view]);

  useEffect(() => {
    if (result === "ready" && revision > 0 && !chosen && !minutes) location.current?.focus();
    if (order || result !== "loading" && result !== "checking" && result !== "ready") {
      // Bring the full outline and scroll margin into view when the action
      // moves below the calculation or the page shrinks to a receipt.
      feedback.current?.focus({ preventScroll: true });
      feedback.current?.scrollIntoView({ block: "nearest", behavior: "instant" });
    }
  }, [result, revision, chosen, minutes, order]);

  async function submit() {
    const signal = active.current?.signal;
    const row = order?.row ?? chosen;
    if (!storage || !proof || !signal || signal.aborted || lock.current || !row ||
        (order ? order.status !== "unknown" : result !== "checked")) return;
    const recovery = order?.status === "unknown" ? order.recovery : proof;
    const saved = JSON.stringify([recovery, lessonClaim(row)]);
    lock.current = true;
    try {
      if (!order && !stageChoice(storage, saved)) {
        setPage(undefined);
        setChosen(undefined);
        setResult("storage");
        return;
      }
      setOrder({ row, recovery, status: order ? "looking" : "sending" });
      const reviewed = page && { ...page, calculation };
      const reply = await sendLesson(view, signal, order ? "lookup" : "confirm", row, reviewed, order ? recovery : undefined);
      if (signal.aborted) return;
      if (reply === "unknown") return setOrder({ row, recovery, status: "unknown" });
      if (reply !== "closed") clearChoice(storage, saved);
      if (typeof reply === "string") {
        setOrder(undefined);
        setPage(undefined);
        setChosen(undefined);
        setResult(reply);
      } else setOrder({ row: reply.choice, status: "booked", booking: reply.booking, place: reply,
        calculation: reply.calculation });
    } catch {
      if (!signal.aborted) setOrder({ row, recovery, status: "unknown" });
    } finally { lock.current = false; }
  }

  function refresh() {
    active.current?.abort();
    setOrder(undefined);
    setCalculation(undefined);
    setPage(undefined);
    setChosen(undefined);
    setMinutes(0);
    setResult("loading");
    setRevision(n => n + 1);
  }

  async function check() {
    const signal = active.current?.signal;
    if (!page || !chosen || !signal || signal.aborted || result === "checking") return;
    setCalculation(undefined);
    setResult("checking");
    try {
      const data = await fetchLessons(view, signal, { page, row: chosen });
      if (signal.aborted) return;
      if (typeof data === "string") {
        setPage(undefined);
        setChosen(undefined);
        setResult(data);
      } else {
        setCalculation(data.calculation);
        setResult("checked");
      }
    } catch {
      if (!signal.aborted) setResult("failed");
    }
  }

  function choose(row?: LessonOption) {
    setCalculation(undefined);
    setChosen(row);
    setResult("ready");
  }

  function changeDuration(value: number) {
    setMinutes(value);
    choose();
  }

  return { page, minutes, chosen, calculation, result, feedback, location, check, refresh, choose, changeDuration,
    order, submit };
}

function Selection({ chosen, calculation, result, check, feedback, onConfirm }: Pick<ReturnType<typeof useSchedule>,
  "chosen" | "calculation" | "result" | "check" | "feedback"> & { onConfirm?: () => void }) {
  const busy = result === "checking";
  return <section className={s.summary} aria-labelledby="selection">
    <h2 id="selection">Ваш выбор</h2>
    {chosen ? <>
      <Interval row={chosen} />
      <div className={c.line}><span>{chosen.minutes} мин</span>
        <strong>{units(chosen.minorUnits)}</strong></div>
    </> : <p>Выберите время занятия.</p>}
    <p className={s.hint}>Цены в условных единицах. Проверка не бронирует корт и не списывает деньги.</p>
    {chosen && result !== "ready" &&
      <p className={s.result} role="status" tabIndex={-1} ref={feedback}>
        {busy ? "Проверяем время и цену…" : result === "checked" ? "Время и цена проверены. Расчёт ниже."
          : "Не удалось проверить время и цену. Повторите проверку."}
      </p>}
    {result === "checked" && calculation && <Calculation value={calculation} />}
    {onConfirm && result === "checked" && calculation ?
      <button type="button" className={c.primary} onClick={onConfirm}>Подтвердить бронь</button> :
      <button type="button" className={c.primary} onClick={check} disabled={busy || !chosen}>
      {result === "failed" ? "Повторить проверку" : "Проверить выбор"}
      </button>}
  </section>;
}

const progress = {
  sending: "Подтверждаем бронь…",
  looking: "Ищем квитанцию…",
  unknown: "Результат пока неизвестен. Проверьте, появилась ли квитанция. Повторно отправлять бронь не нужно.",
  booked: "Бронь подтверждена. Оплата не проводилась.",
};

function BookingResult({ page, order, feedback, submit, refresh }: Pick<ReturnType<typeof useSchedule>,
  "page" | "feedback" | "submit" | "refresh"> & { order: Order }) {
  const place = order.status === "booked" ? order.place : page;
  return <>
    <h1 id="lesson-title">Бронь занятия</h1>
    <section className={s.summary + " " + s.order} aria-label="Результат бронирования">
      <p className={s.result} role="status" tabIndex={-1} ref={feedback}>{progress[order.status]}</p>
      {place && <span>{place.venue} · Корт {place.court} · {place.withCoach ? "С тренером" : "Без тренера"}</span>}
      <Interval row={order.row} />
      <div className={c.line}><span>{order.row.minutes} мин</span><strong>{units(order.row.minorUnits)}</strong></div>
      {order.status === "booked" && <>
        <Calculation value={order.calculation} confirmed />
        <p className={s.hint}>Номер брони<br /><span className={s.number}>{order.booking}</span></p>
        <button type="button" className={c.primary} onClick={refresh}>Следующее занятие</button>
        <Link prefetch={false} href="/club/staff">В кабинет</Link>
      </>}
      {order.status === "unknown" &&
        <button type="button" className={c.primary} onClick={submit}>Проверить бронь</button>}
    </section>
  </>;
}

function Schedule(access: ScheduleAccess) {
  const { page, minutes, chosen, calculation, result, feedback, location, check, refresh, choose, changeDuration,
    order, submit } = useSchedule(access);
  if (order) return <BookingResult page={page} order={order} feedback={feedback} submit={submit} refresh={refresh} />;
  const busy = result === "checking" || result === "loading";
  const lengths = [...new Set(page?.options.map(row => row.minutes))].sort((a, b) => a - b);
  const duration = minutes || lengths[0];
  return <>
    <div className={c.line}>
      <h1 id="lesson-title">Выбор занятия</h1>
      {result !== "closed" && <button type="button" onClick={refresh} disabled={busy}>Обновить время</button>}
    </div>
    {!page ? <div className={s.notice}>
      <p role="status" tabIndex={-1} ref={feedback}>
        {messages[result]}
      </p>
      {result === "closed" &&
        <button type="button" onClick={() => window.location.replace("/club/staff")}>В кабинет</button>}
    </div> : <>
      <p className={s.location} tabIndex={-1} ref={location}>
        {page.venue} · Корт {page.court} · {page.withCoach ? "С тренером" : "Без тренера"} · Местное время клуба
        {!lengths.length && <strong> · Нет свободного времени</strong>}
      </p>
      {!!lengths.length && <div className={s.columns}>
        <section className={s.schedule} aria-label="Расписание">
          <h2 id="duration">Длительность</h2>
          <div className={s.lengths} role="group" aria-labelledby="duration">
            {lengths.map(value => <button key={value} type="button" disabled={busy}
              aria-pressed={duration === value} onClick={() => {
                if (duration !== value) changeDuration(value);
              }}>{value} мин</button>)}
          </div>
          <fieldset className={s.times} disabled={busy}>
            <legend>Свободное время</legend>
            {page.options.filter(row => row.minutes === duration).map(row =>
              <label key={row.quote} className={s.slot}>
                <input type="radio" name="lesson" checked={chosen === row} onChange={() => choose(row)} />
                <Interval row={row} />
                <strong>{units(row.minorUnits)}</strong>
              </label>)}
          </fieldset>
        </section>
        <Selection chosen={chosen} calculation={calculation} result={result} check={check} feedback={feedback}
          onConfirm={access.proof ? submit : undefined} />
      </div>}
    </>}
  </>;
}

export function LessonDesk({ confirm }: { confirm: boolean }) {
  const staff = useStaff();
  if (staff?.actor !== "admin") return null;
  const access = confirm && lessonToken(staff.lessonPartition) && lessonToken(staff.lessonRecovery)
    ? { partition: staff.lessonPartition, proof: staff.lessonRecovery } : {};
  return <div className={c.club}>
    <StaffHeader user={staff} />
    <main className={c.main} aria-labelledby="lesson-title" data-lesson-desk="">
      <Schedule key={staff.view} view={staff.view} {...access} />
    </main>
  </div>;
}
