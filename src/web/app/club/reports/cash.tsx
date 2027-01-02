import { useEffect, useRef, useState } from "react";
import { price } from "../club-schedule";
import { cashProblems, cashReasons, cashStates, type CashReview, type CashRow, type CashTotals, type RefundSummary } from "./consistency";
import { loadCash } from "./contract";
import s from "./report.module.css";

type Props = { row: CashRow; onDenied: () => void };
type Cash = Awaited<ReturnType<typeof loadCash>>;

export function CashStatus({ cash }: { cash: CashTotals }) {
  const issues = cashProblems(cash);

  return (
    <div className={s.receiptState}>
      {!cash.sale && "Нет операций"}
      {issues > 0 && <div className={s.warn}>К разбору · {issues}</div>}
      {cash.pending > 0 && <div>Ожидают · {cash.pending}</div>}
      {cash.confirmed > 0 && <div className={s.match}>Подтверждено · {cash.confirmed}</div>}
    </div>
  );
}

// Allow line breaks only between groups of digits, keeping the currency with the last one.
function receiptAmount(value: number) {
  return price(value).replace(/[\u00a0\u202f](?=\d)/g, " ");
}

export function CashSummary({ report }: { report: CashReview }) {
  const { total: c, page } = report;
  return (
    <>
      <dl aria-label={page ? "Чеки этой части" : "Чеки за период"} className={s.summary + " " + s.money + " " + s.receipts}>
        <div><dt>Чеков к разбору</dt><dd>{cashProblems(c)}</dd></div>
        <div><dt>Ждут ответа</dt><dd>{c.pending}</dd></div>
        <div><dt>Подтверждено</dt><dd>{c.confirmed}</dd></div>
        <div><dt>Продажи</dt><dd>{receiptAmount(c.verifiedSale)}<small>из {receiptAmount(c.sale)}</small></dd></div>
        <div><dt>Возвраты</dt><dd>{receiptAmount(c.verifiedRefunds)}<small>из {receiptAmount(c.refunds)}</small></dd></div>
      </dl>
      <p className={s.help}>
        Суммы показывают, сколько подтвердила учебная касса. Каждый частичный возврат учитывается отдельно.
        {cashProblems(c) > 0 && <> К разбору отнесены спорные чеки ({c.flagged}), отказы ({c.declined})
          и чеки с неизвестным результатом ({c.unknown}). Каждый чек учтён один раз.</>}
      </p>
    </>
  );
}

function problem(code: string) {
  switch (code) {
    case "unsupported": return "В этой версии клуба нет сведений о чеках.";
    case "changed": return "Запись изменилась. Обновите отчёт.";
    case "limit": return "Больше 500 чеков по одной записи. Суммы не показаны.";
    case "inconsistent": return "Не удалось сверить суммы чеков.";
    case "refund": return "Не удалось сверить остаток с данными о возвратах.";
    default: return "Не удалось загрузить чеки.";
  }
}

function label(data?: Cash) {
  if (!data) return "Загружаем чеки…";
  if (!data.documents.length) return "Нет подтверждённых операций.";
  return "Суммы, подтверждённые учебной кассой";
}

const refundProblems = {
  unsupported: "Для сверки возвратов обновите учебный клуб. Чеки доступны.",
  balance: "Остаток скрыт. Суммы заявок расходятся с итогами платежа.",
  events: "Остаток скрыт. Проверьте подтверждения по каждому возврату.",
  payment: "Остаток скрыт. Проверьте исходный платёж и данные записи.",
};

function RefundDetails({ item, row }: { item: RefundSummary; row: CashRow }) {
  if (item.status === "none") return null;
  return (
    <section className={s.refund} aria-label={"Возвраты по записи " + row.number}>
      <strong>Возвраты по платежу</strong>
      {item.status !== "verified" ? <div className={s.warn}>{refundProblems[item.status]}</div> : <>
        <dl className={s.balances}>
          <div><dt>Возвращено</dt><dd>{receiptAmount(item.returned)}</dd></div>
          <div><dt>В резерве</dt><dd>{receiptAmount(item.reserved)}</dd></div>
          <div><dt>Остаток</dt><dd>{receiptAmount(item.remainder)}</dd></div>
        </dl>
        <div className={s.refundCounts}>
          <span>Подтверждено · {item.confirmed}</span><span>В ожидании · {item.pending}</span>
          <span>Без ответа · {item.unknown}</span><span>Отказано · {item.declined}</span>
        </div>
        {item.reserved > 0 && <div>Резерв включает заявки в ожидании и без ответа.</div>}
        {!row.matched && <div className={s.warn}>Суммы по платежу. Расхождение с записью требует сверки.</div>}
      </>}
    </section>
  );
}

export function CashDetails({row, onDenied}: Props) {
  const [attempt, setAttempt] = useState(0);
  const [response, setResponse] = useState<{ row: CashRow; data?: Cash; error?: string }>();
  const { data, error } = response?.row === row ? response : {};
  const status = useRef<HTMLParagraphElement>(null);

  useEffect(() => {
    const controller = new AbortController();
    loadCash(row, controller.signal).then(result => {
      if (!controller.signal.aborted) setResponse({row, data:result});
    }).catch(reason => {
      if (controller.signal.aborted) return;
      const code = reason instanceof Error ? reason.message : "unavailable";
      if (code === "denied") onDenied();
      else setResponse({row, error:code});
    });
    return () => controller.abort();
  }, [row, attempt, onDenied]);

  const retry = error && !["unsupported", "changed", "limit"].includes(error);
  return (
    <div className={s.cashPanel}>
      <div>
        <p ref={status} aria-live="polite" aria-atomic="true" tabIndex={-1}>
          {error ? problem(error) : label(data)}
        </p>
        {retry && <button type="button" onClick={() => {
          status.current?.focus();
          setResponse(undefined);
          setAttempt(n => n + 1);
        }}>Повторить<span className={s.sr}> загрузку чеков по записи {row.number}</span></button>}
        {data && data.documents.length > 0 &&
          <div className={s.cashTotal}>
            <div>Продажа <strong>{price(data.total.verifiedSale)} из {price(data.total.sale)}</strong></div>
            {data.total.refunds > 0 &&
              <div>Возвраты <strong>{price(data.total.verifiedRefunds)} из {price(data.total.refunds)}</strong></div>}
          </div>}
      </div>
      {data && data.documents.length > 0 &&
        <ol aria-label={"Чеки по записи " + row.number}>
          {data.documents.map(item => (
            <li key={item.label}>
              <strong>{item.label} · {price(item.amount)}</strong>
              <div>{cashStates[item.status]}</div>
              {item.reason && <div className={s.warn}>Нужна сверка. {cashReasons[item.reason]}</div>}
            </li>
          ))}
        </ol>}
      {data?.refund && <RefundDetails item={data.refund} row={row}/>}
    </div>
  );
}
