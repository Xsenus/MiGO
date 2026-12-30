"use client";

import { StaffHeader, useStaff } from "../staff/access";

import { useCallback, useEffect, useRef, useState } from "react";
import { useAccessChange } from "../access-change";
import { CashDetails, CashStatus, CashSummary } from "./cash";
import { DisputeButton } from "./dispute";
import { providers } from "../payment";
import { Wordmark } from "../club-art";
import { day, price } from "../club-schedule";
import { cashProblems, matchesCash, type CashFilter, type CashReview, type CashRow, IncompleteUsageWeek, issueReasons, reasons, reportStarts, type IssueLog, type JournalRow, type OwnerSummary, type ReasonFilter, type ReasonReport } from "./consistency";
import { downloadReport, hasCsv, loadCashReview, loadIssuePage, loadReasons, loadReport, loadSummary, type ReportData, type Role } from "./contract";
import club from "../club.module.css";
import s from "./report.module.css";

type Query = {
  actor: Role; date: string | null; start?: string; details?: boolean; cash?: boolean; pages?: string[];
  search?: ({ filter: CashFilter } | { reason: ReasonFilter; backDetails?: boolean }) & { back?: string[] };
};
type View = {
  query: Query;
  days: string[];
  report?: ReportData;
  review?: CashReview;
  details?: ReasonReport;
  summary?: OwnerSummary;
  error?: "limit" | "denied" | "unavailable" | "inconsistent" | "unsupported";
};

function limitMessage({ actor, date, start, details, cash }: Query) {
  if (start) return "На это время приходится больше 500 записей.";
  if (date) return actor === "finance"
    ? "За этот день больше 500 строк. Для сверки одного часа выберите «Начало игры»."
    : "За этот день больше 500 строк. Сводка недоступна. Выберите другую дату.";
  return details || cash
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

function failedView(query: Query, days: string[], reason: unknown): View {
  return { query, days: reason instanceof IncompleteUsageWeek ? reason.days : days, error: failure(reason) };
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
        <div>{total.capacity === 0
          ? <><dt>Доступность</dt><dd>Все корты на ремонте</dd></>
          : <><dt>Занято часов</dt><dd>{count(total.booked)} из {count(total.capacity)}</dd></>}</div>
        <div><dt>Посещения</dt><dd>{count(total.attended)}</dd></div>
        <div><dt>Ремонт</dt><dd>{count(total.maintenance)} ч</dd></div>
        <div><dt>Отмены броней</dt><dd>{count(total.cancelled)}</dd></div>
      </dl>
      <p className={s.help}>
        {total.capacity === 0
          ? "Ремонт занимает все часы выбранного периода. Отмены броней и игр остаются в отчёте."
          : "Занятые часы включают подтверждённые брони и посещения. Открытая игра занимает один час независимо от числа участников. Часы ремонта исключены из доступных."}
        {total.capacity > 0 && total.cancelled > 0 && " При повторной продаже часа прежняя отмена остаётся в отчёте."}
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
                  {row.capacity === 0 ? <span>На ремонте весь день</span> : <>
                    <meter aria-hidden="true" min={0} max={row.capacity} value={row.booked}/>
                    <span>{count(row.booked)} из {count(row.capacity)}</span>
                  </>}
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

function FinanceRow({ row, onDenied }: { row: CashRow; onDenied: () => void }) {
  const [open, setOpen] = useState(false);
  return (
    <tbody>
      <tr>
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
        <td><span className={s.label} aria-hidden="true">{row.cash ? "Чеки" : "Сверка"}</span>
          {row.cash ? <CashStatus cash={row.cash}/> :
            <span className={row.matched ? s.match : s.warn}>{row.matched ? "Совпадает" : "Расхождение"}</span>}
          <button className={s.cashToggle} type="button" aria-expanded={open} onClick={() => setOpen(value => !value)}>
            Чеки<span className={s.sr}> по записи {row.number}</span>
            <span aria-hidden="true">{open ? "−" : "+"}</span>
          </button>
          {(!row.matched || !!row.cash?.flagged) && <DisputeButton row={row}/>}
        </td>
      </tr>
      {open && <tr className={s.cashExpanded}>
        <td colSpan={6}><CashDetails row={row} onDenied={onDenied}/></td>
      </tr>}
    </tbody>
  );
}

function FinanceTable({ rows, onDenied, cash }: { rows: CashRow[]; onDenied: () => void; cash?: boolean }) {
  return (
    <table className={s.table + " " + s.cash} aria-label={cash ? "Чеки по броням и местам" : "Сверка броней и платежей"}>
      <thead><tr>
        <th scope="col">Номер</th><th scope="col">Дата игры</th>
        <th scope="col">Статус записи</th><th scope="col">Платёж</th>
        <th scope="col" className={s.num}>Стоимость</th><th scope="col">{cash ? "Чеки" : "Сверка"}</th>
      </tr></thead>
      {rows.map(row => <FinanceRow key={row.number} row={row} onDenied={onDenied}/>)}
    </table>
  );
}

function ReceiptOptions() {
  return (
    <>
      <option value="issues">Есть чеки к разбору</option>
      <option value="pending">Ждут ответа</option>
      <option value="complete">Все чеки подтверждены</option>
    </>
  );
}

type ReceiptFilter = "all" | CashFilter;

function ReceiptList({ report, onDenied, filter, setFilter, search }: {
  report: CashReview; onDenied: () => void; filter: ReceiptFilter;
  setFilter: (value: ReceiptFilter) => void; search: (value: CashFilter) => void;
}) {
  const results = report.cashFilter !== undefined;
  const rows = results || filter === "all" ? report.rows : report.rows.filter(row => matchesCash(row.cash, filter));
  return (
    <div data-club-report="cash">
      {(!results || rows.length > 0) && <CashSummary report={report}/>}
      {!results && <div className={s.filters + " " + s.receiptFilter}>
        <label>{report.page ? "В этой части" : "Записи"}
          <select name="receipts" value={filter} onChange={event => setFilter(event.target.value as ReceiptFilter)} autoComplete="off">
            <option value="all">Все записи</option>
            <ReceiptOptions/>
          </select>
        </label>
        {report.page && filter !== "all" && <button type="button" className={s.export}
          onClick={() => search(filter)}>Найти за весь период</button>}
        <span role="status">Показано записей — {rows.length} из {report.rows.length}. Фильтр не меняет итоги.</span>
      </div>}
      {rows.length > 0 ? <FinanceTable rows={rows} onDenied={onDenied} cash/> :
        <p className={s.empty}>{results ? report.page?.after
          ? "В этой части больше нет совпадений. Вернитесь к предыдущей части."
          : "За выбранный период совпадений нет. Измените условие поиска или дату."
          : !report.rows.length ? report.page ? "В этой части больше нет записей." :
          "За этот период записей нет." : report.page ? "В этой части совпадений нет. Попробуйте поиск за весь период."
          : "Подходящих записей нет. Измените фильтр."}</p>}
    </div>
  );
}

function Finance({ report, onDenied }: { report: Extract<ReportData, { actor: "finance" }>; onDenied: () => void }) {
  const { rows, total } = report;
  if (report.page && !rows.length) return <p className={s.empty}>В этой части больше нет записей. Вернитесь к предыдущей части или проверьте весь период.</p>;
  return (
    <>
      <dl aria-label={report.page ? "Итоги части" : undefined} className={s.summary + " " + s.money}>
        <div><dt>После полных возвратов</dt><dd>{price(total.net)}</dd></div>
        <div><dt>Всего оплачено</dt><dd>{price(total.collected)}</dd></div>
        <div><dt>Полные возвраты</dt><dd>{price(total.refunded)}</dd></div>
        <div><dt>Возвраты на проверке</dt><dd>{price(total.review)}</dd></div>
        <div><dt>Расхождения</dt><dd>{count(total.discrepancies)}</dd></div>
      </dl>
      <p className={s.help}>
        Номера MG относятся к броням, OP — к местам в открытых играх.
        Чтобы увидеть частичные возвраты, резерв и остаток по платежу, откройте «Чеки» в строке записи.
        Запрошенные возвраты и суммы на проверке пока входят в итог.
        Платежи тестовые, кассовые чеки не выпускаются.
      </p>
      {total.requested > 0 && <p className={club.warning}>
        <span>Запрошен возврат на сумму <strong>{price(total.requested)}</strong>. Подтверждения ещё нет.</span>
      </p>}
      {rows.length === 0 ? <p className={s.empty}>За этот период нет записей для сверки. {report.start ? "Выберите другое время или весь день." : "Выберите другую дату."}</p> :
        <FinanceTable rows={rows} onDenied={onDenied}/>}
    </>
  );
}

function OwnerReceipts({ cash }: Pick<OwnerSummary, "cash">) {
  if (!cash) return <p className={s.help}>В этой версии клуба сводка по чекам недоступна.</p>;
  if (cash.documents === 0) return <p className={s.help}>За этот период чеков нет.</p>;
  const issues = cashProblems(cash);
  return (
    <>
      <dl className={s.summary + " " + s.overview} aria-label="Чеки за период">
        <div><dt>К разбору</dt><dd>{count(issues)} из {count(cash.documents)}</dd></div>
        <div><dt>Ждут ответа</dt><dd>{count(cash.pending)}</dd></div>
        <div><dt>Подтверждено</dt><dd>{count(cash.confirmed)}</dd></div>
      </dl>
      {issues > 0 && <p className={s.help}>
        Спорных чеков — {count(cash.flagged)}, отказов — {count(cash.declined)},
        с неизвестным результатом — {count(cash.unknown)}. Каждый чек учтён один раз.
      </p>}
    </>
  );
}

function DecisionSummary({ decisions }: Pick<OwnerSummary, "decisions">) {
  if (!decisions) return <p className={s.help}>Сводка решений недоступна для этого входа или версии клуба.</p>;
  if (decisions.records === 0) return <p className={s.help}>За этот период нет расхождений для разбора.</p>;
  return <>
    <dl className={s.summary + " " + s.overview} aria-label="Решения за период">
      <div><dt>Ждут решения</dt><dd>{count(decisions.unreviewed + decisions.reopened)} из {count(decisions.records)}</dd></div>
      <div><dt>Из них повторно</dt><dd>{count(decisions.reopened)}</dd></div>
      <div><dt>Закрыто</dt><dd>{count(decisions.closed)}</dd></div>
    </dl>
    <p className={s.help}>
      Каждая бронь или место со спорным чеком или расхождением по платежу учитывается один раз.
      {" "}Чтобы найти номер брони или места, откройте «Разбор расхождений» и нажмите «Выбрать из списка».
      {decisions.reopened > 0 && " Если после решения данные изменились, запись нужно проверить повторно."}
    </p>
  </>;
}

function OwnerReview({ data }: { data: OwnerSummary }) {
  const { checkedBookings, checkedSeats, bookingDiscrepancies, seatDiscrepancies } = data.total;
  const checked = checkedBookings + checkedSeats;
  const errors = bookingDiscrepancies + seatDiscrepancies;
  return (
    <div data-club-report="owner-summary">
      <h2 className={s.reportTitle}>Решения по расхождениям</h2>
      <DecisionSummary decisions={data.decisions}/>
      <h2 className={s.reportTitle}>Платежи</h2>
      <dl className={s.summary + " " + s.overview} aria-label="Платежи за период">
        <div><dt>Расхождения</dt><dd>{count(errors)} из {count(checked)}</dd></div>
        <div><dt>По броням</dt><dd>{count(bookingDiscrepancies)} из {count(checkedBookings)}</dd></div>
        <div><dt>По местам в играх</dt><dd>{count(seatDiscrepancies)} из {count(checkedSeats)}</dd></div>
      </dl>
      {errors === 0
        ? <p className={s.help}>{checked === 0 ? "За этот период нет записей для сверки."
          : "По платежам расхождений нет."}</p>
        : <>
          <p className={s.help}>
            Для каждой записи указана одна причина. Платежи может проверить сотрудник с ролью «Финансы».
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
      <h2 className={s.reportTitle}>Чеки учебной кассы</h2>
      <OwnerReceipts cash={data.cash}/>
    </div>
  );
}

const issueTime = new Intl.DateTimeFormat("ru-RU", {
  timeZone: "Asia/Novosibirsk", dateStyle: "short", timeStyle: "medium",
});

type JournalProps = { row: JournalRow; onDenied: () => void };

type JournalPath = (string | null)[];
type JournalProblem = { message: string; path?: JournalPath; preview?: boolean };

function journalProblem(code: string, path: JournalPath): JournalProblem {
  if (code === "changed") return { message: "Запись изменилась. Обновите отчёт." };
  if (code === "unsupported") return { message: "В этой версии клуба доступны только последние 10 событий.", preview: true };
  return { message: code === "inconsistent" ? "Не удалось сверить события." : "Не удалось загрузить события.", path };
}

function journalLabel(busy: boolean, problem: JournalProblem | undefined, part: number, more: boolean) {
  if (busy) return "Загружаем события…";
  if (problem) return problem.message;
  if (part === 0) return "В журнале есть более ранние события.";
  return `Часть ${part + 1}${more ? "" : " · начало истории"}`;
}

function JournalEntries({ row, onDenied }: JournalProps) {
  // Save boundaries only. Every turn checks the current assignment and public
  // row again, including a return to the newest events.
  const [page, setPage] = useState<{ path: JournalPath; entries: IssueLog["entries"]; next: string | null }>({
    path: [], entries: row.issues.entries, next: null,
  });
  const [busy, setBusy] = useState(false);
  const [problem, setProblem] = useState<JournalProblem>();
  const request = useRef<AbortController | null>(null);
  const panel = useRef<HTMLDivElement>(null);
  const status = useRef<HTMLParagraphElement>(null);
  useEffect(() => () => request.current?.abort(), []);

  async function turn(path: JournalPath) {
    if (request.current) return;
    const controller = new AbortController();
    request.current = controller;
    // The retry button disappears during the read. Keep keyboard focus on
    // a stable target and let the user leave it while the request runs.
    if (panel.current?.contains(document.activeElement)) status.current?.focus();
    setBusy(true);
    setProblem(undefined);
    try {
      const result = await loadIssuePage(row, path.at(-1) ?? null, controller.signal);
      if (controller.signal.aborted) return;
      const entries = path.length === 0 ? result.entries.slice(0, 10)
        : path.length === 1 ? result.entries.slice(10) : result.entries;
      if (result.next && path.includes(result.next)) throw new Error("inconsistent");
      setPage({ path, entries, next: result.next });
    } catch (error) {
      if (controller.signal.aborted) return;
      const code = error instanceof Error ? error.message : "";
      if (code === "denied") { onDenied(); return; }
      setProblem(journalProblem(code, path));
    } finally {
      request.current = null;
      setBusy(false);
    }
  }

  const retry = problem?.path;
  const visible = problem?.preview ? row.issues.entries : problem || busy ? null : page.entries;
  const part = page.path.length;
  const more = part === 0 ? row.issues.hasEarlier : !!page.next;
  return (
    <div ref={panel}>
      {row.issues.hasEarlier && <p ref={status} aria-live="polite" aria-atomic="true" tabIndex={-1}>
        {journalLabel(busy, problem, part, more)}
      </p>}
      {retry && <button type="button" onClick={() => void turn(retry)}>Повторить загрузку</button>}
      {!problem && row.issues.hasEarlier && <div className={s.journalActions}>
        {part > 0 && <button type="button" aria-disabled={busy}
          onClick={() => void turn(page.path.slice(0, -1))}>Более новые</button>}
        {more && <button type="button" aria-disabled={busy}
          onClick={() => void turn([...page.path, part === 0 ? null : page.next])}>Более ранние</button>}
      </div>}
      {visible && <ol aria-label="События платежа по времени клуба">
        {visible.map(({ recorded, reason }, index) => (
          <li key={`${part}-${index}-${recorded}-${reason}`}>
            <time dateTime={recorded}>{issueTime.format(new Date(recorded))}</time>
            {issueReasons[reason]}
          </li>
        ))}
      </ol>}
    </div>
  );
}

function PaymentHistory({ row, onDenied }: JournalProps) {
  // Closing the native disclosure drops all boundaries and cancels pending reads.
  const [expanded, setExpanded] = useState(false);
  const label = row.issues.hasEarlier && !expanded ? "Последние 10 событий" : "Журнал платежа";
  return (
    <details className={s.journal} onToggle={event => setExpanded(event.currentTarget.open)}>
      <summary>{label}<span className={s.sr}> по записи {row.number}</span></summary>
      {expanded && <JournalEntries row={row} onDenied={onDenied}/>}
    </details>
  );
}

const reasonLabels: Record<ReasonFilter, string> = {
  all: "Все причины",
  receipt_history: "История квитанций",
  latest_receipt: "Последняя квитанция",
  transition: "Статус брони",
  refund_ack: "Ответ по возврату",
  unexpected_charge: "Проверка списания",
  payment_receipt: "Квитанция оплаты",
  missing_order: "Нет заказа",
  order_details: "Данные заказа",
  payment_evidence: "События платежа",
  refund_balance: "Сумма возврата",
  seat_roster: "Состав игры",
  seat_log: "Вступление в игру",
  seat_details: "Участник и взнос",
  game_phase: "Статус игры",
  seat_release: "Выход из игры",
  unclassified: "Без классификации",
};

function Reasons({ data, onDenied }: { data: ReasonReport; onDenied: () => void }) {
  if (data.reasonFilter && !data.rows.length) return <p className={s.empty}>{data.page?.after
    ? "В этой части больше нет совпадений. Вернитесь к предыдущей части."
    : !data.total.checkedRows ? "За этот период нет записей для сверки."
    : data.reasonFilter === "all" ? "За выбранный период расхождений нет."
    : "По этой причине расхождений нет. Выберите другую причину или период."}</p>;
  if (data.page && !data.rows.length) return <p className={s.empty}>{data.total.checkedRows
    ? "В этой части нет расхождений." : "В этой части больше нет записей."}</p>;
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
              {row.issues && <PaymentHistory row={{ ...row, issues: row.issues }} onDenied={onDenied}/>}
              <DisputeButton row={row}/>
            </td>
          </tr>
        ))}</tbody>
      </table>;
}

type PartsProps = {
  index: number;
  more: boolean;
  onTurn: (step: number) => void;
};

function PartButtons({ index, more, onTurn }: PartsProps) {
  return (
    <div className={s.partButtons}>
      <button type="button" disabled={index === 1} onClick={() => onTurn(-1)}>Предыдущая</button>
      <button type="button" disabled={!more} onClick={() => onTurn(1)}>Следующая</button>
    </div>
  );
}

export default function Report() {
  const staff = useStaff();
  const [{ query, days, report, details, summary, review, error }, setView] = useState<View>({
    query: { actor: staff?.actor === "finance" ? "finance" : "owner", date: null }, days: [],
  });
  const [filter, setFilter] = useState<ReceiptFilter>("all");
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
  const pages = query.pages;
  const after = pages?.at(-1);
  const page = review?.page ?? details?.page ?? (report?.actor === "finance" ? report.page : undefined);
  const reasonFilter = query.search && "reason" in query.search ? query.search.reason : undefined;
  const singleResultPage = query.search && pages?.length === 1 && page && !page.more;
  const downloadLabel = pages ? "Скачать часть" : "Скачать CSV";
  const downloadable = !!report && hasCsv(report) && (!pages || report.rows.length > 0);
  const offerPages = error === "limit" && query.actor === "finance" && !pages;
  const ownerSummary = query.actor === "owner" && query.details;
  const loading = !report && !details && !summary && !review && !error;
  useAccessChange(kind => {
    if (kind !== "access" && (query.actor === "finance" || ownerSummary)) select({ ...query });
  });

  const denied = useCallback(() => {
    pending.current?.abort();
    pending.current = null;
    setFile("idle");
    refresh.current?.focus();
    setView(current => current.query === query ? { query, days: current.days, error: "denied" } : current);
  }, [query]);

  function select(next: Query) {
    // Переносим только список дат. Итоги, строки и CSV меняются одним снимком.
    pending.current?.abort();
    pending.current = null;
    setFile("idle");
    setView({ query: next, days });
  }

  function turn(step: number) {
    // Keep only boundaries, never rows or files from a previous D2 read.
    let next = [""];
    if (step > 0) {
      if (!pages || !page?.more || !page.last) return;
      next = [...pages, page.last];
    } else if (step < 0) {
      if (!pages || pages.length < 2) return;
      next = pages.slice(0, -1);
    }
    refresh.current?.focus();
    select({ ...query, pages: next });
  }

  function search(value: CashFilter) {
    refresh.current?.focus();
    select({ ...query, pages: [""], search: { filter: value, back: pages } });
  }

  function findReasons() {
    refresh.current?.focus();
    select({ ...query, details: true, pages: [""],
      search: { reason: "all", back: pages, backDetails: !!pages && query.details } });
  }

  function changePeriod(date: string | null, start?: string) {
    // A previous page belongs to its original club day and hour only.
    if (query.search) setFilter("all");
    const search = query.search && "reason" in query.search ? { reason: query.search.reason }
      : query.search ? { filter: query.search.filter } : undefined;
    select({ ...query, date, start, search, pages: search ? [""] : undefined });
  }

  useEffect(() => {
    const controller = new AbortController();
    const { signal } = controller;
    const request = query.cash
      ? loadCashReview(query.date, signal, query.start, after, query.search && "filter" in query.search ? query.search.filter : undefined).then(review => ({ query, days: review.days, review }))
      : !query.details
      ? loadReport(query.actor, query.date, signal, query.start, after).then(report => ({ query, days: report.days, report }))
      : query.actor === "owner"
        ? loadSummary(query.date, signal).then(summary => ({ query, days: summary.days, summary }))
        : loadReasons(query.date, signal, query.start, after, reasonFilter).then(details => ({ query, days: details.days, details }));
    request.then(next => {
      if (signal.aborted) return;
      setView(current => current.query === query ? next : current);
    }).catch(reason => {
      if (signal.aborted) return;
      setView(current => current.query === query ? failedView(query, current.days, reason) : current);
    });
    return () => {
      controller.abort();
      pending.current?.abort();
    };
  }, [query, after, reasonFilter]);

  async function download() {
    if (!report || !downloadable || pending.current) return;
    const controller = new AbortController();
    pending.current = controller;
    setFile("checking");
    try {
      // Re-read through the same D2-protected endpoint, with the current device and tab.
      const fresh = await loadReport(query.actor, query.date, controller.signal, query.start, after);
      if (controller.signal.aborted) return;
      const complete = hasCsv(fresh) && (!pages || fresh.rows.length > 0);
      const freshPage = fresh.actor === "finance" ? fresh.page : undefined;
      if (!complete || fresh.csv !== report.csv || fresh.days.join() !== report.days.join() ||
          freshPage?.more !== page?.more || freshPage?.last !== page?.last) {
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
      setView(failedView(query, days, reason));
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
            <h1 className={club.staffTitle}>{ownerSummary ? "Сводка расхождений" : query.actor === "owner" ? "Загрузка кортов" : reasonFilter ? "Расхождения в платежах" : query.cash ? "Сверка чеков" : "Сверка платежей"}</h1>
            <p className={s.period}>
              {query.date ? day(query.date) : days.length ? day(days[0]) + " — " + day(days[days.length - 1]) : "7 дней"}
              {query.start && " · " + query.start}{" · Время клуба"}
            </p>
          </div>
          <div className={s.filters}>
            {(summary || (query.actor === "finance" && (details || review || report))) &&
              <DisputeButton dates={days} date={query.date} refreshSummary={summary?.decisions ? () => {
                refresh.current?.focus();
                select({ ...query });
              } : undefined}/>}
            {query.actor === "owner" && <button type="button" className={s.switchReport}
              onClick={() => select({ ...query, details: !query.details })}>
              {ownerSummary ? "К загрузке кортов" : "Сводка расхождений"}
            </button>}
            {query.actor === "finance" && !query.details && <button type="button" className={s.switchReport}
              onClick={() => {
                setFilter("all");
                select({ ...query, cash: !query.cash, search: undefined, pages: query.search ? query.search.back : pages });
              }}>
              {query.cash ? "К платежам" : "Сверка чеков"}
            </button>}
            <label>Дата игры
              {days.length === 0 && (error === "limit" || query.date || pages) ?
                <input ref={dateControl} type="date" name="date" value={query.date ?? ""}
                  autoComplete="off" onChange={event => changePeriod(event.target.value || null)}/> :
                <select ref={dateControl} name="date" value={query.date ?? ""} autoComplete="off" onChange={event => changePeriod(event.target.value || null)}>
                  <option value="">Все 7 дней</option>
                  {days.map(date => <option key={date} value={date}>{dayOption.format(new Date(date))}</option>)}
                </select>}
            </label>
            {query.actor === "finance" && query.date && <label>Начало игры
              <select name="start" autoComplete="off" value={query.start ?? ""}
                onChange={event => changePeriod(query.date, event.target.value || undefined)}>
                <option value="">Весь день</option>
                {reportStarts.map(start => <option key={start} value={start}>{start}</option>)}
              </select>
            </label>}
            <button type="button" ref={refresh} aria-disabled={loading} onClick={() => !loading && select({ ...query })}>
              {error ? "Повторить" : "Обновить"}
            </button>
            {!ownerSummary && !query.cash && !reasonFilter && <button type="button" ref={exportButton} className={s.export} disabled={!downloadable} aria-disabled={file === "checking" || !downloadable}
              onClick={() => void download()}>
              <svg aria-hidden="true" width="18" height="18" viewBox="0 0 24 24" fill="none"
                stroke="currentColor" strokeWidth="2" strokeLinecap="round" strokeLinejoin="round">
                <path d="M12 3v12m-5-5 5 5 5-5M4 16v4h16v-4"/>
              </svg>
              {downloadLabel}
            </button>}
          </div>
        </div>
        {pages && <nav aria-label="Части отчёта" className={s.parts}>
          <div>
            <h2>{singleResultPage ? "Результаты поиска" :
              <>{query.search ? "Результаты поиска · часть" : "Часть"} {pages.length}{page && !page.more && " · последняя"}</>}</h2>
            {reasonFilter && <div className={s.filters + " " + s.searchFilter}>
              <label>Причина расхождения
                <select name="reasonFilter" autoComplete="off" value={reasonFilter}
                  onChange={event => select({ ...query, pages: [""],
                    search: { ...query.search, reason: event.target.value as ReasonFilter } })}>
                  {Object.entries(reasonLabels).map(([code, label]) => <option key={code} value={code}>{label}</option>)}
                </select>
              </label>
            </div>}
            {query.search && "filter" in query.search && <div className={s.filters + " " + s.searchFilter}>
              <label>За весь период
                <select name="cashFilter" autoComplete="off" value={query.search.filter}
                  onChange={event => select({ ...query, pages: [""],
                    search: { filter: event.target.value as CashFilter, back: query.search?.back } })}>
                  <ReceiptOptions/>
                </select>
              </label>
            </div>}
            {reasonFilter ? <p>{singleResultPage ? "Проверен весь выбранный период." :
              "До 50 совпадений в части. Между запросами записи могут измениться."}</p> :
              singleResultPage ? <p>В итогах учтены все чеки найденных записей.</p> :
              <p>{query.search ? "В итогах учтены все чеки показанных записей. В каждой части до 50 совпадений." :
              query.cash ? "Итоги и фильтр чеков относятся только к этой части." :
              "Суммы, расхождения и CSV относятся только к этой части."} Между запросами записи могут измениться.</p>}
          </div>
          {report?.actor === "finance" && <button type="button" onClick={findReasons}>Найти расхождения за период</button>}
          {!singleResultPage && <PartButtons index={pages.length} more={!!page?.more} onTurn={turn}/>}
          <button type="button" onClick={() => {
            refresh.current?.focus();
            const details = query.search && "reason" in query.search ? query.search.backDetails : query.details;
            select({ ...query, details, search: undefined, pages: query.search?.back });
          }}>{reasonFilter && !query.search?.back ? "К платежам" :
            query.search ? query.search.back ? "К исходной части" : "Ко всем записям" : "Весь период"}</button>
        </nav>}
        {query.actor === "finance" && !reasonFilter && (query.details || (report?.actor === "finance" && report.total.discrepancies > 0)) &&
          <div className={s.review + (query.details ? "" : " " + club.warning)}>
            {query.details
              ? <h2>Причины расхождений</h2>
              : <p role="alert">Есть расхождения с журналом событий. Проверьте отмеченные строки перед использованием итогов.</p>}
            {details && <button type="button" onClick={findReasons}>Найти расхождения за период</button>}
            <button type="button" onClick={() => {
              if (query.details) refresh.current?.focus();
              select({ ...query, details: !query.details });
            }}>{query.details ? (pages ? "К строкам части" : "К полному отчёту") : "Показать причины"}</button>
          </div>}
        {offerPages && <div className={s.offer}>
          <div role="status">
            <h2>{limitMessage(query)}</h2>
            <p>{query.cash ? "Можно сверять до 500 записей за раз." :
              "Можно открыть до 500 записей за раз и скачать каждую часть отдельно."}</p>
          </div>
          {query.cash ? <button type="button" onClick={() => search("issues")}>Найти чеки к разбору</button> :
            <button type="button" onClick={findReasons}>Найти расхождения за период</button>}
          <button type="button" className={s.export} onClick={() => turn(0)}>Открыть по частям</button>
        </div>}
        <div role={offerPages ? undefined : "status"} aria-atomic="true">
          {pages && !singleResultPage && <span className={s.sr}>Часть {pages.length}. </span>}
          {summary && <span className={s.sr}>
            {summary.decisions && <>Ждут решения — {count(summary.decisions.unreviewed + summary.decisions.reopened)}.
              Из них повторно — {count(summary.decisions.reopened)}. Закрыто — {count(summary.decisions.closed)}.{" "}</>}
            Проверено записей — {count(summary.total.checkedBookings + summary.total.checkedSeats)}.
            Расхождений по платежам — {count(summary.total.bookingDiscrepancies + summary.total.seatDiscrepancies)}.{" "}
            {summary.cash ? <>Чеков к разбору — {count(cashProblems(summary.cash))} из {count(summary.cash.documents)}.
              Ждут ответа — {count(summary.cash.pending)}.</> : "Сводка по чекам недоступна."}
          </span>}
          {details && reasonFilter && <p className={s.checked}>
            {singleResultPage ? "Проверено записей" : "Проверено в этой части"} — {count(details.total.checkedRows)}.{" "}
            Совпадений — {count(details.total.discrepancies)}.{page?.more && " Есть следующая часть."}
          </p>}
          {details && !reasonFilter && <p className={s.checked}>
            Проверено записей — {count(details.total.checkedRows)}. Расхождений — {count(details.total.discrepancies)}.
          </p>}
          {loading && <p className={club.progress}>{reasonFilter ? "Ищем расхождения за выбранный период…" : query.search ? "Ищем чеки за выбранный период…" : "Загружаем отчёт…"}</p>}
          {review?.cashFilter && <p className={s.checked}>
            {singleResultPage ? "Найдено записей" : "Совпадений в этой части"} — {review.rows.length}.
            {review.page?.more && " Есть следующая часть."}</p>}
          {error && !offerPages && <p className={club.warning}>{error === "denied"
            ? "Доступ к отчёту закрыт. Войдите в кабинет и проверьте роль."
            : error === "unsupported"
            ? query.cash ? "В этой версии клуба нет общей сверки чеков. Вернитесь к платежам."
              : reasonFilter ? "В этой версии клуба нет поиска по всем частям. Вернитесь к платежам."
              : pages ? "Эта версия клуба не поддерживает просмотр по частям. Выберите более короткий период."
              : "В этой версии клуба сводка ещё недоступна. Можно вернуться к загрузке кортов."
            : error === "inconsistent"
            ? query.actor === "owner" && !ownerSummary && !query.date && days.length > 0
              ? "Данные отчёта неполны или итоги не сходятся. Выберите один день или нажмите «Повторить», чтобы проверить неделю заново."
              : "Данные отчёта неполны или итоги не сходятся. Нажмите «Повторить», чтобы запросить их заново."
            : error === "limit"
            ? limitMessage(query)
            : "Не удалось получить отчёт. Проверьте соединение и нажмите «Повторить»."}</p>}
          {report && !hasCsv(report) && <p className={club.warning}>CSV недоступен. Файл отсутствует или не совпадает с таблицей. Нажмите «Обновить», чтобы запросить его заново.</p>}
          {file === "checking" && <p className={club.progress}>Проверяем доступ и данные отчёта…</p>}
          {file === "changed" && <p className={club.warning}>Отчёт изменился. Проверьте обновлённые данные и нажмите «{downloadLabel}» ещё раз.</p>}
          {file === "failed" && <p className={club.warning}>Не удалось скачать CSV. Проверьте настройки браузера и попробуйте ещё раз.</p>}
          {report && downloadable && file === "idle" && <span className={s.sr}>
            {report.rows.length ? "Отчёт обновлён." : "За этот период нет записей."}
          </span>}
        </div>
        {review && <ReceiptList report={review} filter={filter} setFilter={setFilter} search={search} onDenied={denied}/>}
        {summary && <OwnerReview data={summary}/>}
        {details && <div data-club-report="discrepancies"><Reasons data={details} onDenied={denied}/></div>}
        {report && <div data-club-report={report.actor}>
          {report.actor === "owner" ? <Usage report={report}/> : <Finance report={report} onDenied={denied}/>}
        </div>}
        {pages && page && (report?.rows.length ?? review?.rows.length ?? details?.rows.length ?? 0) > 6 && (pages.length > 1 || page.more) &&
          <nav className={s.endParts} aria-label="Части после таблицы">
            <span>Часть {pages.length}</span>
            <PartButtons index={pages.length} more={page.more} onTurn={turn}/>
          </nav>}
      </main>
      <footer className={club.footer}>Тестовые данные · {query.cash ? "Учебная касса. Настоящие чеки не выпускаются" : ownerSummary ? "Сводка по броням и местам в открытых играх" : reasonFilter ? "CSV доступен в отчёте по платежам" : pages ? "CSV содержит только строки выбранной части" : query.details ? "CSV доступен в полном отчёте" : "CSV содержит отчёт для выбранной роли и периода"}</footer>
    </div>
  );
}
