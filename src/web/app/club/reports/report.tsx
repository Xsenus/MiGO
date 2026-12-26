"use client";

import { StaffHeader, useStaff } from "../staff/access";

import { useEffect, useRef, useState } from "react";
import { useAccessChange } from "../access-change";
import { providers } from "../payment";
import { Wordmark } from "../club-art";
import { day, price } from "../club-schedule";
import { downloadReport, hasCsv, loadReport, type ReportData, type Role } from "./contract";
import club from "../club.module.css";
import s from "./report.module.css";

type Query = { actor: Role; date: string | null };
type View = {
  query: Query;
  days: string[];
  report?: ReportData;
  error?: "limit" | "denied" | "unavailable" | "inconsistent";
};

function failure(reason: unknown): View["error"] {
  return reason instanceof Error && (reason.message === "limit" || reason.message === "denied" || reason.message === "inconsistent")
    ? reason.message : "unavailable";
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
      {total.discrepancies > 0 && <p className={club.warning} role="alert">
        Есть расхождения с журналом событий. Проверьте отмеченные строки перед использованием итогов.
      </p>}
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
      {rows.length === 0 ? <p className={s.empty}>За этот период нет записей для сверки. Выберите другую дату.</p> :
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

export default function Report() {
  const staff = useStaff();
  const [{ query, days, report, error }, setView] = useState<View>({
    query: { actor: staff?.actor === "finance" ? "finance" : "owner", date: null }, days: [],
  });
  const [file, setFile] = useState<"idle" | "checking" | "changed" | "failed">("idle");
  const pending = useRef<AbortController | null>(null);
  const refresh = useRef<HTMLButtonElement>(null);
  const exportButton = useRef<HTMLButtonElement>(null);
  const downloadable = !!report && hasCsv(report);
  const loading = !report && !error;
  useAccessChange(kind => {
    if (kind !== "access" && query.actor === "finance") select({ ...query });
  });

  function select(next: Query) {
    // Переносим только список дат. Итоги, строки и CSV меняются одним снимком.
    pending.current?.abort();
    pending.current = null;
    setFile("idle");
    setView({ query: next, days });
  }

  useEffect(() => {
    const controller = new AbortController();
    const { signal } = controller;
    loadReport(query.actor, query.date, signal).then(data => {
      if (signal.aborted) return;
      setView(current => current.query === query ? { query, days: data.days, report: data } : current);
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
      const fresh = await loadReport(query.actor, query.date, controller.signal);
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
            onChange={event => select({ ...query, actor: event.target.value as Role })}>
            <option value="owner">Владелец</option>
            <option value="finance">Финансы</option>
          </select>
        </label>
        <a href="/club" className={club.jump}>К расписанию</a>
      </header>}
      <main className={club.main} id="report" tabIndex={-1}>
        <div className={s.heading}>
          <div>
            <h1 className={club.staffTitle}>{query.actor === "owner" ? "Загрузка кортов" : "Сверка платежей"}</h1>
            <p className={s.period}>
              {query.date ? day(query.date) : days.length ? day(days[0]) + " — " + day(days[days.length - 1]) : "7 дней"}
              {" · Время клуба"}
            </p>
          </div>
          <div className={s.filters}>
            <label>Дата игры
              {days.length === 0 && (error === "limit" || query.date) ?
                <input type="date" name="date" value={query.date ?? ""}
                  onChange={event => select({ ...query, date: event.target.value || null })}/> :
                <select name="date" value={query.date ?? ""} onChange={event => select({ ...query, date: event.target.value || null })}>
                  <option value="">Все 7 дней</option>
                  {days.map(date => <option key={date} value={date}>{dayOption.format(new Date(date))}</option>)}
                </select>}
            </label>
            <button type="button" ref={refresh} aria-disabled={loading} onClick={() => !loading && select({ ...query })}>
              {error ? "Повторить" : "Обновить"}
            </button>
            <button type="button" ref={exportButton} className={s.export} disabled={!downloadable} aria-disabled={file === "checking" || !downloadable}
              onClick={() => void download()}>
              <svg aria-hidden="true" width="18" height="18" viewBox="0 0 24 24" fill="none"
                stroke="currentColor" strokeWidth="2" strokeLinecap="round" strokeLinejoin="round">
                <path d="M12 3v12m-5-5 5 5 5-5M4 16v4h16v-4"/>
              </svg>
              Скачать CSV
            </button>
          </div>
        </div>
        <div role="status" aria-atomic="true">
          {loading && <p className={club.progress}>Загружаем отчёт…</p>}
          {error && <p className={club.warning}>{error === "denied"
            ? "Доступ к отчёту закрыт. Войдите в кабинет и проверьте роль."
            : error === "inconsistent"
            ? "Данные отчёта неполны или итоги не сходятся. Нажмите «Повторить», чтобы запросить их заново."
            : error === "limit"
            ? query.date
              ? "За этот день больше 500 строк. Отчёт и выгрузка недоступны. Выберите другую дату."
              : "Больше 500 строк. Чтобы увидеть полные итоги и скачать CSV, выберите один день."
            : "Не удалось получить отчёт. Проверьте соединение и нажмите «Повторить»."}</p>}
          {report && !downloadable && <p className={club.warning}>CSV недоступен. Файл отсутствует или не совпадает с таблицей. Нажмите «Обновить», чтобы запросить его заново.</p>}
          {file === "checking" && <p className={club.progress}>Проверяем доступ и данные отчёта…</p>}
          {file === "changed" && <p className={club.warning}>Отчёт изменился. Проверьте обновлённые данные и нажмите «Скачать CSV» ещё раз.</p>}
          {file === "failed" && <p className={club.warning}>Не удалось скачать CSV. Проверьте настройки браузера и попробуйте ещё раз.</p>}
          {report && downloadable && file === "idle" && <span className={s.sr}>
            {report.rows.length ? "Отчёт обновлён." : "За этот период нет записей."}
          </span>}
        </div>
        {report && <div data-club-report={report.actor}>
          {report.actor === "owner" ? <Usage report={report}/> : <Finance report={report}/>}
        </div>}
      </main>
      <footer className={club.footer}>Тестовые данные · CSV содержит отчёт для выбранной роли и периода</footer>
    </div>
  );
}
