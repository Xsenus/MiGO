"use client";

import { useEffect, useRef, useState } from "react";
import { lessonClaim, readLessons, type LessonOption, type LessonPage } from "../../../../lib/receipt-history";
import { StaffHeader, useStaff } from "../access";
import c from "../../club.module.css";
import s from "./lesson.module.css";

const price = new Intl.NumberFormat("ru-RU");
const date = new Intl.DateTimeFormat("ru-RU", { dateStyle: "long", timeZone: "UTC" });
type Result = "loading" | "ready" | "checking" | "checked" | "failed" | "expired" | "closed";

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

async function request(view: string, signal: AbortSignal, choice?: { row: LessonOption; page: LessonPage }) {
  const claim = choice && lessonClaim(choice.row);
  const reply = await fetch("/club/staff/lessons/read", {
    method: "POST", cache: "no-store", redirect: "error", body: JSON.stringify(claim ?? []),
    headers: { "Content-Type": "application/json", "X-Club-View": view },
    signal: AbortSignal.any([signal, AbortSignal.timeout(8500)]),
  });
  if (reply.status === 404) return "closed";
  if (reply.status === 409) return "expired";
  if (reply.status !== 200) throw new Error("Unavailable");
  return readLessons(await reply.json(), claim, choice?.page);
}

function Schedule({ view }: { view: string }) {
  const [page, setPage] = useState<LessonPage>();
  const [minutes, setMinutes] = useState(0);
  const [chosen, setChosen] = useState<LessonOption>();
  const [result, setResult] = useState<Result>("loading");
  const [revision, setRevision] = useState(0);
  const active = useRef<AbortController | null>(null);
  const feedback = useRef<HTMLParagraphElement>(null);
  const location = useRef<HTMLParagraphElement>(null);

  useEffect(() => {
    const controller = new AbortController();
    active.current = controller;
    const { signal } = controller;
    request(view, signal).then(data => {
      if (signal.aborted) return;
      if (typeof data === "string") return setResult(data);
      setPage(data);
      setResult("ready");
    }).catch(() => { if (!signal.aborted) setResult("failed"); });
    return () => controller.abort();
  }, [revision, view]);

  useEffect(() => {
    if (result === "ready" && revision > 0 && !chosen && !minutes) location.current?.focus();
    if (result !== "loading" && result !== "checking" && result !== "ready") feedback.current?.focus();
  }, [result, revision, chosen, minutes]);

  function refresh() {
    active.current?.abort();
    setPage(undefined);
    setChosen(undefined);
    setMinutes(0);
    setResult("loading");
    setRevision(n => n + 1);
  }

  async function check() {
    const signal = active.current?.signal;
    if (!page || !chosen || !signal || signal.aborted || result === "checking") return;
    setResult("checking");
    try {
      const data = await request(view, signal, { page, row: chosen });
      if (signal.aborted) return;
      if (typeof data === "string") {
        setPage(undefined);
        setChosen(undefined);
        setResult(data);
      } else {
        setResult("checked");
      }
    } catch {
      if (!signal.aborted) setResult("failed");
    }
  }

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
        {result === "closed" ? "Доступ закрыт. Войдите в кабинет заново."
          : result === "expired" ? "Время или цена изменились. Обновите время и выберите занятие заново."
          : result === "failed" ? "Не удалось загрузить занятия. Обновите время, чтобы повторить."
          : "Ищем свободное время…"}
      </p>
      {result === "closed" && <a href="/club/staff">В кабинет</a>}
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
                if (duration === value) return;
                setMinutes(value);
                setChosen(undefined);
                setResult("ready");
              }}>{value} мин</button>)}
          </div>
          <fieldset className={s.times} disabled={busy}>
            <legend>Свободное время</legend>
            {page.options.filter(row => row.minutes === duration).map(row =>
              <label key={row.quote} className={s.slot}>
                <input type="radio" name="lesson" checked={chosen === row} onChange={() => {
                  setChosen(row);
                  setResult("ready");
                }} />
                <Interval row={row} />
                <strong>{price.format(BigInt(row.minorUnits))} ед.</strong>
              </label>)}
          </fieldset>
        </section>
        <section className={s.summary} aria-labelledby="selection">
          <h2 id="selection">Ваш выбор</h2>
          {chosen ? <>
            <Interval row={chosen} />
            <div className={c.line}><span>{chosen.minutes} мин</span>
              <strong>{price.format(BigInt(chosen.minorUnits))} ед.</strong></div>
          </> : <p>Выберите время занятия.</p>}
          <p className={s.hint}>Цены в условных единицах. Проверка не бронирует корт и не списывает деньги.</p>
          {chosen && result !== "ready" &&
            <p className={s.result} role="status" tabIndex={-1} ref={feedback}>
              {busy ? "Проверяем время и цену…" : result === "checked" ? "Время и цена проверены."
                : "Не удалось проверить время и цену. Повторите проверку."}
            </p>}
          <button type="button" className={c.primary} onClick={check} disabled={busy || !chosen}>
            {result === "failed" ? "Повторить проверку" : "Проверить выбор"}
          </button>
        </section>
      </div>}
    </>}
  </>;
}

export function LessonDesk() {
  const staff = useStaff();
  if (staff?.actor !== "admin") return null;
  return <div className={c.club}>
    <StaffHeader user={staff} />
    <main className={c.main} aria-labelledby="lesson-title" data-lesson-desk="">
      <Schedule key={staff.view} view={staff.view} />
    </main>
  </div>;
}
