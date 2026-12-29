import { useEffect, useRef, useState } from "react";
import { price } from "../club-schedule";
import { cashReasons, cashStates, type CashRow } from "./consistency";
import { loadCash } from "./contract";
import s from "./report.module.css";

type Props = { row: CashRow; onDenied: () => void };
type Cash = Awaited<ReturnType<typeof loadCash>>;

function problem(code: string) {
  switch (code) {
    case "unsupported": return "В этой версии клуба нет сведений о чеках.";
    case "changed": return "Запись изменилась. Обновите отчёт.";
    case "limit": return "Больше 500 чеков по одной записи. Суммы не показаны.";
    case "inconsistent": return "Не удалось сверить суммы чеков.";
    default: return "Не удалось загрузить чеки.";
  }
}

function label(data?: Cash) {
  if (!data) return "Загружаем чеки…";
  if (!data.documents.length) return "Нет подтверждённых операций.";
  return "Суммы, подтверждённые учебной кассой";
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
    </div>
  );
}
