"use client";

import { StaffHeader, useStaff } from "../staff/access";

import { useCallback, useEffect, useRef, useState } from "react";
import { useAccessChange } from "../access-change";
import { providers } from "../payment";
import { Wordmark } from "../club-art";
import { day, price } from "../club-schedule";
import { issueReasons, reasons, reportStarts, type IssueLog, type OwnerSummary, type ReasonReport } from "./consistency";
import { downloadReport, hasCsv, loadReasons, loadReport, loadSummary, type ReportData, type Role } from "./contract";
import club from "../club.module.css";
import s from "./report.module.css";

type Query = { actor: Role; date: string | null; start?: string; details?: boolean };
type View = {
  query: Query;
  days: string[];
  report?: ReportData;
  details?: ReasonReport;
  summary?: OwnerSummary;
  error?: "limit" | "denied" | "unavailable" | "inconsistent" | "unsupported";
};

function limitMessage({ actor, date, start, details }: Query) {
  if (start) return "На это время приходится больше 500 записей. Отчёт и выгрузка за этот час недоступны.";
  if (date) return actor === "finance"
    ? "За этот день больше 500 строк. Выберите время в поле «Начало игры», чтобы проверить один час."
    : "За этот день больше 500 строк. Сводка недоступна. Выберите другую дату.";
  return details
    ? "Больше 500 строк. Чтобы увидеть итоги, выберите один день."
    : "Больше 500 строк. Чтобы увидеть полные итоги и скачать CSV, выберите один день.";
}

function failure(reason: unknown): View["error"] {
  if (reason instanceof Error) {
    switch (reason.message) {
      case "limit": case "denied": case "inconsistent": case "unsupported": return reason.message;
    }
  }
  return "unavailable";
}

const status = { confirmed: "Подтверждена", attended: "Посещение отмечено", cancelled: "Отменена" };
const payment = { paid: "Оплачено", unpaid: "Без оплаты", refunded: "Возвращено",
  review: "Возврат на проверке", requested: "Запрошен возврат" };
const count = new Intl.NumberFormat("ru-RU").format;
const dayOption = new Intl.DateTimeFormat("ru-RU", {
  weekday: "short", day: "numeric", month: "long", timeZone: "UTC",
});

function Usage({ report }: { report: Extract<ReportData, { actor: "owner" }> }) {
  const { rows, total } = report;
  return (
    <>
      <dl className={s.summary + " " + s.usage}>
        <div><dt>Занято часов</dt><dd>{count(total.booked)} из {count(total.capacity)}</dd></div>
        <div><dt>Посещения</dt><dd>{count(total.attended)}</dd></div>
        <div><dt>Ремонт</dt><dd>{count(total.maintenance)} ч</dd></div>
        <div><dt>Отмены броней</dt><dd>{count(total.cancelled)}</dd></div>
      </dl>
      <p className={s.help}>
        В занятые часы входят подтверждённые брони и посещения. Время ремонта исключено из доступных часов.
      </p>
      {rows.length === 0 ? <p className={s.empty}>За этот период данных по кортам нет. Выберите другую дату.</p> :
        <table className={s.table} aria-label="Загрузка по дням и кортам">
          <thead><tr>
            <th scope="col">Дата игры</th><th scope="col">Корт</th>
            <th scope="col">Занято часов</th>
            <th scope="col" className={s.num}>Посещения</th>
            <th scope="col" className={s.num}>Ремонт, ч</th>
            <th scope="col" className={s.num}>Отмены</th>
          </tr></thead>
          <tbody>{rows.map(row => (
            <tr key={row.date + "/" + row.court}>
              <th scope="row"><time dateTime={row.date}>{day(row.date)}</time></th>
              <td>Корт {row.court}</td>
              <td>
                <span className={s.label} aria-hidden="true">Занято часов</span>
                <div className={s.load}>
                  {row.capacity > 0 && <meter aria-hidden="true" min={0} max={row.capacity} value={row.booked}/>}
                  <span>{count(row.booked)} из {count(row.capacity)}</span>
                </div>
              </td>
              <td className={s.num}><span className={s.label} aria-hidden="true">Посещения</span>{count(row.attended)}</td>
              <td className={s.num}><span className={s.label} aria-hidden="true">Ремонт, ч</span>{count(row.maintenance)}</td>
              <td className={s.num}><span className={s.label} aria-hidden="true">Отмены</span>{count(row.cancelled)}</td>
            </tr>
          ))}</tbody>
        </table>}
    </>
  );
}

function Finance({ report }: { report: Extract<ReportData, { actor: "finance" }> }) {
  const { rows, total } = report;
  return (
    <>
      <dl className={s.summary + " " + s.money}>
        <div><dt>После возвратов</dt><dd>{price(total.net)}</dd></div>
        <div><dt>Всего оплачено</dt><dd>{price(total.collected)}</dd></div>
        <div><dt>Возвращено</dt><dd>{price(total.refunded)}</dd></div>
        <div><dt>Возвраты на проверке</dt><dd>{price(total.review)}</dd></div>
        <div><dt>Расхождения</dt><dd>{count(total.discrepancies)}</dd></div>
      </dl>
      <p className={s.help}>
        Номера MG относятся к броням, OP — к местам в открытых играх.
        Запрошенные возвраты и суммы на проверке пока входят в остаток.
        Платежи тестовые, кассовые чеки не выпускаются.
      </p>
      {total.requested > 0 && <p className={club.warning}>
        <span>Запрошен возврат на сумму <strong>{price(total.requested)}</strong>. Подтверждения ещё нет.</span>
      </p>}
      {rows.length === 0 ? <p className={s.empty}>За этот период нет записей для сверки. {report.start ? "Выберите другое время или весь день." : "Выберите другую дату."}</p> :
        <table className={s.table} aria-label="Сверка броней и платежей">
          <thead><tr>
            <th scope="col">Номер</th><th scope="col">Дата игры</th>
            <th scope="col">Статус записи</th><th scope="col">Платёж</th>
            <th scope="col" className={s.num}>Стоимость</th><th scope="col">Сверка</th>
          </tr></thead>
          <tbody>{rows.map(row => (
            <tr key={row.number}>
              <th scope="row" translate="no">№ {row.number}</th>
              <td><time dateTime={row.date + "T" + row.start}>{day(row.date)} · {row.start}</time></td>
              <td><span className={s.label} aria-hidden="true">Статус записи</span>
                {row.seat ? (row.status === "confirmed" ? "Место подтверждено" : "Место отменено") : status[row.status]}
              </td>
              <td><span className={s.label} aria-hidden="true">Платёж</span>
                <span className={row.payment === "review" || row.payment === "requested" ? s.warn : undefined}>
                  {row.seat && !row.price && row.matched ? "Бесплатно" : payment[row.payment]}
                  {row.provider && <small> · {providers[row.provider]}</small>}
                </span>
              </td>
              <td className={s.num}><span className={s.label} aria-hidden="true">Стоимость</span>{price(row.price)}</td>
              <td><span className={s.label} aria-hidden="true">Сверка</span>
                <span className={row.matched ? s.match : s.warn}>{row.matched ? "Совпадает" : "Расхождение"}</span>
              </td>
            </tr>
          ))}</tbody>
        </table>}
    </>
  );
}

function OwnerReview({ data }: { data: OwnerSummary }) {
  const { checkedBookings, checkedSeats, bookingDiscrepancies, seatDiscrepancies } = data.total;
  const checked = checkedBookings + checkedSeats;
  const errors = bookingDiscrepancies + seatDiscrepancies;
  return (
    <div data-club-report="owner-summary">
      <dl className={s.summary + " " + s.overview}>
        <div><dt>Расхождения</dt><dd>{count(errors)} из {count(checked)}</dd></div>
        <div><dt>По броням</dt><dd>{count(bookingDiscrepancies)} из {count(checkedBookings)}</dd></div>
        <div><dt>По местам в играх</dt><dd>{count(seatDiscrepancies)} из {count(checkedSeats)}</dd></div>
      </dl>
      {errors === 0
        ? <p className={s.empty}>{checked === 0 ? "За этот период нет записей для сверки."
          : "Все записи за этот период совпадают с журналом."}</p>
        : <>
          <p className={s.help}>
            Для каждой записи указана одна причина. Номера записей и платежи может проверить сотрудник с ролью «Финансы».
          </p>
          <table className={s.table + " " + s.groups} aria-label="Расхождения по причинам">
            <thead><tr>
              <th scope="col">Что проверить</th>
              <th scope="col" className={s.num}>Брони</th>
              <th scope="col" className={s.num}>Места в играх</th>
            </tr></thead>
            <tbody>{data.rows.map(row => (
              <tr key={row.reason}>
                <th scope="row">{reasons[row.reason]}</th>
                <td className={s.num}><span className={s.label} aria-hidden="true">Брони</span>{count(row.bookings)}</td>
                <td className={s.num}><span className={s.label} aria-hidden="true">Места в играх</span>{count(row.seats)}</td>
              </tr>
            ))}</tbody>
          </table>
        </>}
    </div>
  );
}

const issueTime = new Intl.DateTimeFormat("ru-RU", {
  timeZone: "Asia/Novosibirsk", dateStyle: "short", timeStyle: "medium",
});

function PaymentHistory({ issues, number }: { issues: IssueLog; number: string }) {
  // Instant native disclosure. Refresh or period changes unmount the entire snapshot.
  const [expanded, setExpanded] = useState(false);
  const label = issues.hasEarlier ? "Последние 10 событий" : "Журнал платежа";
  return (
    <details className={s.journal} onToggle={event => setExpanded(event.currentTarget.open)}>
      <summary>{label}<span className={s.sr}> по записи {number}</span></summary>
      {expanded && <ol aria-label="События платежа по времени клуба">
        {issues.entries.map(({ recorded, reason }, index) => (
          <li key={index}>
            <time dateTime={recorded}>{issueTime.format(new Date(recorded))}</time>
            {issueReasons[reason]}
          </li>
        ))}
      </ol>}
      {expanded && issues.hasEarlier && <p>В журнале есть более ранние события.</p>}
    </details>
  );
}

function Reasons({ data }: { data: ReasonReport }) {
  return data.rows.length === 0
    ? <p className={s.empty}>{data.total.checkedRows
      ? "Все записи за этот период совпадают с журналом."
      : "За этот период нет записей для сверки."}</p>
    : <table className={s.table + " " + s.reasons} aria-label="Причины расхождений">
        <thead><tr>
          <th scope="col">Номер</th><th scope="col">Дата игры</th>
          <th scope="col">Статус записи</th><th scope="col">Платёж</th>
          <th scope="col">Что проверить</th>
        </tr></thead>
        <tbody>{data.rows.map(row => (
          <tr key={row.number}>
            <th scope="row" translate="no">№ {row.number}</th>
            <td><time dateTime={row.date + "T" + row.start}>{day(row.date)} · {row.start}</time></td>
            <td><span className={s.label} aria-hidden="true">Статус записи</span>
              {row.seat ? (row.status === "confirmed" ? "Место подтверждено" : "Место отменено") : status[row.status]}
            </td>
            <td><span className={s.label} aria-hidden="true">Платёж</span>{payment[row.payment]}</td>
            <td><span className={s.label} aria-hidden="true">Что проверить</span>
              <span className={s.warn}>{reasons[row.reason]}</span>
              {row.issues && <PaymentHistory issues={row.issues} number={row.number}/>}
            </td>
          </tr>
        ))}</tbody>
      </table>;
}

export default function Report() {
  const staff = useStaff();
  const [{ query, days, report, details, summary, error }, setView] = useState<View>({
    query: { actor: staff?.actor === "finance" ? "finance" : "owner", date: null }, days: [],
  });
  const [file, setFile] = useState<"idle" | "checking" | "changed" | "failed">("idle");
  const pending = useRef<AbortController | null>(null);
  const refresh = useRef<HTMLButtonElement>(null);
  const exportButton = useRef<HTMLButtonElement>(null);
  // A 413 on first load offers a calendar until we receive the seven club dates.
  // Transfer focus on replacement only if it was still on the previous control.
  const dateFocused = useRef(false);
  const dateControl = useCallback((field: HTMLInputElement | HTMLSelectElement | null) => {
    if (!field) return;
    if (dateFocused.current) field.focus();
    return () => { dateFocused.current = document.activeElement === field; };
  }, []);
  const downloadable = !!report && hasCsv(report);
  const ownerSummary = query.actor === "owner" && query.details;
  const loading = !report && !details && !summary && !error;
  useAccessChange(kind => {
    if (kind !== "access" && (query.actor === "finance" || ownerSummary)) select({ ...query });
  });

  function select(next: Query) {
    // Переносим только список дат. Итоги, строки и CSV меняются одним снимком.
    pending.current?.abort();
    pending.current = null;
    setFile("idle");
    setView({ query: next, days });
  }

  function selectDate(date: string) {
    select({ ...query, date: date || null, start: undefined });
  }

  useEffect(() => {
    const controller = new AbortController();
    const { signal } = controller;
    const request = !query.details
      ? loadReport(query.actor, query.date, signal, query.start).then(report => ({ query, days: report.days, report }))
      : query.actor === "owner"
        ? loadSummary(query.date, signal).then(summary => ({ query, days: summary.days, summary }))
        : loadReasons(query.date, signal, query.start).then(details => ({ query, days: details.days, details }));
    request.then(next => {
      if (signal.aborted) return;
      setView(current => current.query === query ? next : current);
    }).catch(reason => {
      if (signal.aborted) return;
      setView(current => current.query === query ? { ...current, error: failure(reason) } : current);
    });
    return () => {
      controller.abort();
      pending.current?.abort();
    };
  }, [query]);

  async function download() {
    if (!report || !downloadable || pending.current) return;
    const controller = new AbortController();
    pending.current = controller;
    setFile("checking");
    try {
      // Re-read through the same D2-protected endpoint, with the current device and tab.
      const fresh = await loadReport(query.actor, query.date, controller.signal, query.start);
      if (controller.signal.aborted) return;
      const complete = hasCsv(fresh);
      if (!complete || fresh.csv !== report.csv || fresh.days.join() !== report.days.join()) {
        if (!complete && document.activeElement === exportButton.current) refresh.current?.focus();
        setView({query, days:fresh.days, report:fresh});
        setFile(complete ? "changed" : "idle");
        return;
      }
      try {
        downloadReport(fresh);
        setFile("idle");
      } catch {
        setFile("failed");
      }
    } catch (reason) {
      if (controller.signal.aborted) return;
      if (document.activeElement === exportButton.current) refresh.current?.focus();
      setView({query, days, error:failure(reason)});
      setFile("idle");
    } finally {
      if (pending.current === controller) pending.current = null;
    }
  }

  return (
    <div className={club.club}>
      <a href="#report" className={club.skip}>К отчёту</a>
      {staff ? <StaffHeader user={staff}/> : <header className={club.top}>
        <div className={club.brand}><Wordmark/><span>Тестовый клуб</span></div>
        <label className={club.role}><span>Сменить роль</span>
          <select name="role" aria-label="Сменить роль" value={query.actor}
            onChange={event => select({ actor: event.target.value as Role, date: query.date })}>
            <option value="owner">Владелец</option>
            <option value="finance">Финансы</option>
          </select>
        </label>
        <a href="/club" className={club.jump}>К расписанию</a>
      </header>}
      <main className={club.main} id="report" tabIndex={-1}>
        <div className={s.heading}>
          <div>
            <h1 className={club.staffTitle}>{ownerSummary ? "Сводка расхождений" : query.actor === "owner" ? "Загрузка кортов" : "Сверка платежей"}</h1>
            <p className={s.period}>
              {query.date ? day(query.date) : days.length ? day(days[0]) + " — " + day(days[days.length - 1]) : "7 дней"}
              {query.start && " · " + query.start}{" · Время клуба"}
            </p>
          </div>
          <div className={s.filters}>
            {query.actor === "owner" && <button type="button" className={s.switchReport}
              onClick={() => select({ ...query, details: !query.details })}>
              {ownerSummary ? "К загрузке кортов" : "Сводка расхождений"}
            </button>}
            <label>Дата игры
              {days.length === 0 && (error === "limit" || query.date) ?
                <input ref={dateControl} type="date" name="date" value={query.date ?? ""}
                  autoComplete="off" onChange={event => selectDate(event.target.value)}/> :
                <select ref={dateControl} name="date" value={query.date ?? ""} autoComplete="off" onChange={event => selectDate(event.target.value)}>
                  <option value="">Все 7 дней</option>
                  {days.map(date => <option key={date} value={date}>{dayOption.format(new Date(date))}</option>)}
                </select>}
            </label>
            {query.actor === "finance" && query.date && <label>Начало игры
              <select name="start" autoComplete="off" value={query.start ?? ""}
                onChange={event => select({ ...query, start: event.target.value || undefined })}>
                <option value="">Весь день</option>
                {reportStarts.map(start => <option key={start} value={start}>{start}</option>)}
              </select>
            </label>}
            <button type="button" ref={refresh} aria-disabled={loading} onClick={() => !loading && select({ ...query })}>
              {error ? "Повторить" : "Обновить"}
            </button>
            {!ownerSummary && <button type="button" ref={exportButton} className={s.export} disabled={!downloadable} aria-disabled={file === "checking" || !downloadable}
              onClick={() => void download()}>
              <svg aria-hidden="true" width="18" height="18" viewBox="0 0 24 24" fill="none"
                stroke="currentColor" strokeWidth="2" strokeLinecap="round" strokeLinejoin="round">
                <path d="M12 3v12m-5-5 5 5 5-5M4 16v4h16v-4"/>
              </svg>
              Скачать CSV
            </button>}
          </div>
        </div>
        {query.actor === "finance" && (query.details || (report?.actor === "finance" && report.total.discrepancies > 0)) &&
          <div className={s.review + (query.details ? "" : " " + club.warning)}>
            {query.details
              ? <h2>Причины расхождений</h2>
              : <p role="alert">Есть расхождения с журналом событий. Проверьте отмеченные строки перед использованием итогов.</p>}
            <button type="button" onClick={() => {
              if (query.details) refresh.current?.focus();
              select({ ...query, details: !query.details });
            }}>{query.details ? "К полному отчёту" : "Показать причины"}</button>
          </div>}
        <div role="status" aria-atomic="true">
          {summary && <span className={s.sr}>
            Проверено записей — {count(summary.total.checkedBookings + summary.total.checkedSeats)}.
            Расхождений — {count(summary.total.bookingDiscrepancies + summary.total.seatDiscrepancies)}.
          </span>}
          {details && <p className={s.checked}>
            Проверено записей — {count(details.total.checkedRows)}. Расхождений — {count(details.total.discrepancies)}.
          </p>}
          {loading && <p className={club.progress}>Загружаем отчёт…</p>}
          {error && <p className={club.warning}>{error === "denied"
            ? "Доступ к отчёту закрыт. Войдите в кабинет и проверьте роль."
            : error === "unsupported"
            ? "В этой версии клуба сводка ещё недоступна. Можно вернуться к загрузке кортов."
            : error === "inconsistent"
            ? "Данные отчёта неполны или итоги не сходятся. Нажмите «Повторить», чтобы запросить их заново."
            : error === "limit"
            ? limitMessage(query)
            : "Не удалось получить отчёт. Проверьте соединение и нажмите «Повторить»."}</p>}
          {report && !downloadable && <p className={club.warning}>CSV недоступен. Файл отсутствует или не совпадает с таблицей. Нажмите «Обновить», чтобы запросить его заново.</p>}
          {file === "checking" && <p className={club.progress}>Проверяем доступ и данные отчёта…</p>}
          {file === "changed" && <p className={club.warning}>Отчёт изменился. Проверьте обновлённые данные и нажмите «Скачать CSV» ещё раз.</p>}
          {file === "failed" && <p className={club.warning}>Не удалось скачать CSV. Проверьте настройки браузера и попробуйте ещё раз.</p>}
          {report && downloadable && file === "idle" && <span className={s.sr}>
            {report.rows.length ? "Отчёт обновлён." : "За этот период нет записей."}
          </span>}
        </div>
        {summary && <OwnerReview data={summary}/>}
        {details && <div data-club-report="discrepancies"><Reasons data={details}/></div>}
        {report && <div data-club-report={report.actor}>
          {report.actor === "owner" ? <Usage report={report}/> : <Finance report={report}/>}
        </div>}
      </main>
      <footer className={club.footer}>Тестовые данные · {ownerSummary ? "Сводка по броням и местам в открытых играх" : query.details ? "CSV доступен в полном отчёте" : "CSV содержит отчёт для выбранной роли и периода"}</footer>
    </div>
  );
}
