"use client";

import { useLayoutEffect, useRef, useState, type FormEvent, type Ref } from "react";
import { exactStart, localStart, searchReceipt, validLookup, type Receipt, type Site } from "../../../lib/receipt-history";
import styles from "./receipt.module.css";

type Result = Exclude<Awaited<ReturnType<typeof searchReceipt>>, { state: "closed" | "removed" }> |
  { state: "idle" | "editing" | "loading" | "cancelled" | "error" | "invalid" };

function local(value: string) {
  const [day, time] = value.split("T");
  const clock = time.slice(0, -6).replace(/\.000000$/, "").replace(/^(\d\d:\d\d):00$/, "$1");
  return day.split("-").reverse().join(".") + " · " + clock + " UTC" + value.slice(-6);
}

function Summary({ receipt: r, venue }: { receipt: Receipt; venue: string }) {
  return (
    <>
      <dl className={"shell-facts " + styles.facts}>
        <div className={styles.number}><dt>Номер брони</dt><dd>{r.booking}</dd></div>
        <div><dt>Занятие</dt><dd>{venue} · сейчас корт №{r.court} · {r.withCoach ? "с тренером" : "без тренера"}</dd></div>
        <div><dt>Сумма при оформлении</dt><dd>{r.minorUnits} уч. ед.</dd></div>
        <div><dt>Начало</dt><dd>{local(r.start)}</dd></div>
        <div><dt>Окончание</dt><dd>{local(r.end)}</dd></div>
      </dl>
      <p>В квитанции указаны исходные условия. Текущее время занятия и оплату проверьте отдельно.</p>
    </>
  );
}

type Draft = { day: string; time: string; choice: string };

function useVenueTime(zone: Site["zone"]) {
  const [draft, setDraft] = useState<Draft>({ day: "", time: "", choice: "" });
  const start = localStart(draft.day, draft.time, zone);
  const stamp = exactStart(start, draft.choice);
  const blocked = start.state !== "incomplete" && !stamp;
  return { draft, setDraft, start, stamp, blocked };
}

function VenueTime({ clock, day, time, required, invalid }: {
  clock: ReturnType<typeof useVenueTime>; day: Ref<HTMLInputElement>; time: Ref<HTMLInputElement>;
  required: boolean; invalid: boolean;
}) {
  const { draft, setDraft, start } = clock;
  const display = draft.time.trim();
  const problem = start.state === "gap" || start.state === "unavailable";
  const note = {
    gap: "В эту дату местного времени " + display + " нет. Выберите другое время.",
    unavailable: "Не удалось определить местное время. Найдите квитанцию по номеру.",
    incomplete: "Укажите время по часам площадки, например 09:05.",
    single: start.state === "single" ? "Местное время " + display + " · UTC" + start.offset : "",
    fold: display + " встречается дважды. Выберите подходящее время.",
  }[start.state];

  return <>
    <label>Дата<input ref={day} name="date" type="date" required={required} value={draft.day}
      onChange={event => setDraft({ ...draft, day: event.target.value, choice: "" })} /></label>
    <label>Местное время начала<input ref={time} name="time" type="text" placeholder="ЧЧ:ММ" maxLength={15}
      spellCheck={false} required={required} value={draft.time}
      onChange={event => setDraft({ ...draft, time: event.target.value, choice: "" })}
      aria-invalid={invalid || problem} aria-describedby={invalid ? "feedback" : "clock-note"} /></label>
    <div className={styles.clock}>
      <p id="clock-note" aria-live="polite" aria-atomic="true" className={problem ? styles.problem : undefined}>{note}</p>
      {start.state === "fold" && <fieldset className={styles.choices} aria-describedby="clock-note">
        <legend className={styles.legend}>Какое время начала указано в брони?</legend>
        {[start.first, start.second].map((offset, index) => (
          <label key={offset} className={styles.choice}>
            <input type="radio" name="offset" value={offset} checked={draft.choice === offset} required={required}
              onChange={() => setDraft({ ...draft, choice: offset })} />
            <span>{index === 0 ? "Первое" : "Второе"} {display} (UTC{offset})</span>
          </label>
        ))}
      </fieldset>}
    </div>
  </>;
}

export function ReceiptSearch({ view, site, onClose, onRefresh }: {
  view: string; site: Site; onClose: () => void; onRefresh: (sites: Site[]) => void;
}) {
  const clock = useVenueTime(site.zone);
  const [byTime, setByTime] = useState(true);
  const [result, setResult] = useState<Result>({ state: "idle" });
  const active = useRef<AbortController | null>(null);
  const feedback = useRef<HTMLHeadingElement>(null);
  const booking = useRef<HTMLInputElement>(null);
  const court = useRef<HTMLSelectElement>(null);
  const courts = Array.from({ length: site.courts }, (_, index) => index + 1);
  const day = useRef<HTMLInputElement>(null);
  const time = useRef<HTMLInputElement>(null);
  const retry = useRef<HTMLButtonElement>(null);
  const busy = result.state === "loading";

  // Invalidate pending callbacks at unmount, before a new venue can accept input.
  useLayoutEffect(() => {
    const hide = () => {
      active.current?.abort();
      active.current = null;
      setResult({ state: "idle" });
    };
    window.addEventListener("pagehide", hide);
    return () => {
      window.removeEventListener("pagehide", hide);
      active.current?.abort();
      active.current = null;
    };
  }, []);

  // Loading and the answer share a heading. Finish focus before the next Tab can
  // reach the newly visible action, or a late focus would take Enter away from it.
  useLayoutEffect(() => {
    if (result.state === "editing") {
      if (!byTime) booking.current?.focus();
      else if (!court.current?.value) court.current?.focus();
      else day.current?.focus();
    } else if (result.state === "cancelled" || result.state === "invalid") {
      (byTime ? time : booking).current?.focus();
    } else if (result.state !== "idle") {
      // The focused loading heading can move when the submit button returns.
      // Focusing the same element again does not reveal the rest of its text.
      const target = result.state === "error" ? retry.current : feedback.current;
      target?.focus({ preventScroll: true });
      target?.scrollIntoView({ block: "nearest", inline: "nearest", behavior: "instant" });
    }
  }, [byTime, result]);

  function switchMode(time: boolean) {
    // Keep focus intent in the same render as the new fields. A pending effect
    // for the previous response must never consume the next mode's focus.
    setByTime(time);
    setResult({ state: "editing" });
  }

  function cancel() {
    active.current?.abort();
    active.current = null;
    setResult({ state: "cancelled" });
  }

  async function submit(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    if (active.current) return;
    const data = new FormData(event.currentTarget);
    const field = (name: string) => String(data.get(name) ?? "");
    if (byTime && clock.blocked) {
      time.current?.focus();
      return;
    }
    const lookup = byTime ? [Number(field("court")), clock.stamp]
      : [field("booking").trim().toLowerCase()];
    if (!validLookup(lookup, site)) {
      setResult({ state: "invalid" });
      return;
    }
    const controller = new AbortController();
    active.current = controller;
    setResult({ state: "loading" });
    try {
      const current = await searchReceipt(lookup, view, site, controller.signal);
      if (active.current !== controller) return;
      if (current.state === "closed") return onClose();
      if (current.state !== "found") onRefresh(current.sites);
      if (current.state !== "removed") setResult(current);
    } catch {
      if (active.current === controller) setResult({ state: "error" });
    } finally {
      if (active.current === controller) active.current = null;
    }
  }

  return (
    <form method="post" action="/club/staff/receipts/read" onSubmit={submit} autoComplete="off" onChange={() => {
      if (!busy && result.state !== "idle") setResult({ state: "idle" });
    }}>
      <fieldset disabled={busy}>
        <legend className={styles.legend}>Способ поиска</legend>
        <div className="shell-actions">
          <button type="button" className="shell-action" aria-pressed={byTime} onClick={() => switchMode(true)}>
            {byTime && <span aria-hidden="true" className="shell-choice-mark">✓</span>}По времени
          </button>
          <button type="button" className="shell-action" aria-pressed={!byTime} onClick={() => switchMode(false)}>
            {!byTime && <span aria-hidden="true" className="shell-choice-mark">✓</span>}По номеру
          </button>
        </div>
        <div className={styles.fields} hidden={!byTime}>
          <div className={styles.grid}>
            <label className={styles.fullRow}>Корт · {site.name}
              <select key={site.key} ref={court} name="court" required={byTime} defaultValue="">
                <option value="" disabled>Выберите корт</option>
                {courts.map(number => <option value={number} key={number}>Корт {number}</option>)}
              </select>
            </label>
            <VenueTime clock={clock} day={day} time={time} required={byTime} invalid={byTime && result.state === "invalid"} />
          </div>
        </div>
        <div className={styles.fields} hidden={byTime}>
          <label>Номер брони<input ref={booking} name="booking" spellCheck={false} autoCapitalize="none"
            aria-describedby={result.state === "invalid" && !byTime ? "hint feedback" : "hint"} required={!byTime} /></label>
          <p id="hint">Скопируйте номер из календаря целиком, вместе с дефисами.</p>
        </div>
        {!busy && result.state !== "error" && result.state !== "courts" &&
          <button className={"shell-action " + styles.submit} type="submit" aria-disabled={byTime && clock.blocked}>
            Найти квитанцию
          </button>}
      </fieldset>
      <SearchFeedback result={result} venue={site.name} byTime={byTime} feedback={feedback} retry={retry}
        cancel={cancel} refine={() => switchMode(false)} chooseCourt={() => switchMode(true)} />
    </form>
  );
}

function SearchFeedback({ result, venue, byTime, feedback, retry, cancel, refine, chooseCourt }: {
  venue: string;
  result: Result; byTime: boolean; feedback: Ref<HTMLHeadingElement>; retry: Ref<HTMLButtonElement>;
  cancel: () => void; refine: () => void; chooseCourt: () => void;
}) {
  const message = {
    idle: "", editing: "", loading: "Ищем квитанцию…", cancelled: "Поиск остановлен. Данные сохранены в форме.",
    error: "Не удалось получить ответ. Проверьте соединение и повторите поиск.",
    courts: byTime ? "Список кортов изменился. Выберите корт заново." :
      "Список кортов изменился. Повторите поиск по номеру брони.",
    invalid: byTime ? "Проверьте дату и время. Введите часы и минуты, например 09:05." :
      "Проверьте номер. Скопируйте все 36 знаков вместе с дефисами.",
    missing: "Не удалось однозначно определить бронь.", found: "Квитанция при оформлении",
  }[result.state];
  if (!message) return null;
  return (
    <div className={styles.response}>
      <h3 id="feedback" ref={feedback} tabIndex={-1} aria-live="polite"
        className={result.state === "found" ? styles.receiptTitle : undefined}>{message}</h3>
      {result.state === "loading" && <button type="button" className="shell-action" onClick={cancel}>Остановить поиск</button>}
      {result.state === "error" && <button ref={retry} aria-describedby="feedback" type="submit"
        className={"shell-action " + styles.submit}>Повторить поиск</button>}
      {result.state === "found" && <Summary receipt={result.receipt} venue={venue} />}
      {result.state === "courts" && (byTime ?
        <button type="button" className="shell-action" onClick={chooseCourt}>Выбрать корт</button> :
        <button type="submit" className="shell-action">Повторить поиск по номеру</button>)}
      {result.state === "missing" && <>
        <p>Проверьте исходные данные перед новой записью.</p>
        {byTime && <button type="button" className="shell-action" onClick={refine}>Уточнить по номеру</button>}
      </>}
    </div>
  );
}
