"use client";

import { useLayoutEffect, useRef, useState } from "react";
import type { Site } from "../../../lib/receipt-history";
import { ReceiptSearch } from "./receipt-search";
import styles from "./receipt.module.css";

// Reload the staff shell so it rechecks the device even if the previous view was closed.
export function CabinetLink({ children }: { children: string }) {
  return <a className="shell-action" href="/club/staff">{children}</a>;
}

export function HistoryDesk({ sites, view, onRefresh }: {
  sites: Site[]; view: string; onRefresh: (sites: Site[]) => void;
}) {
  const [selected, setSelected] = useState(() => ({
    context: sites.length === 1 ? sites[0].context : "", explicit: sites.length !== 1,
  }));
  const [closed, setClosed] = useState(false);
  const notice = useRef<HTMLHeadingElement>(null);
  const picker = useRef<HTMLSelectElement>(null);
  const site = sites.find(item => item.context === selected.context);
  const removed = Boolean(selected.context && !site);

  useLayoutEffect(() => {
    if (closed) notice.current?.focus();
    else if (removed) picker.current?.focus();
  }, [closed, removed]);

  if (closed) return (
    <section className={styles.panel} aria-labelledby="closed">
      <h2 id="closed" ref={notice} tabIndex={-1}>Доступ изменился. Откройте кабинет заново.</h2>
      <CabinetLink>Открыть кабинет</CabinetLink>
    </section>
  );

  return (
    <section className={"shell-screen " + styles.panel} aria-labelledby="search-title">
      <h2 id="search-title">Поиск брони</h2>
      <div className={styles.site}>
        {sites.length > 1 || selected.explicit || removed ? (
          <label>Площадка
            <select ref={picker} name="site" value={site?.key ?? ""} aria-describedby="venue-hint"
              onChange={event => setSelected({
                context: sites.find(item => item.key === event.target.value)?.context ?? "", explicit: true,
              })}>
              <option value="" disabled>Выберите площадку</option>
              {sites.map(item => <option key={item.key} value={item.key}>{item.name}</option>)}
            </select>
          </label>
        ) : <strong>{site?.name}</strong>}
        <p id="venue-hint" aria-live="polite">
          {site ? <>Местное время · {site.name} ({site.zone})</> : removed ?
            "Список площадок изменился. Выберите площадку заново." : "Укажите, где вы оформили бронь."}
        </p>
        {site && sites.length > 1 && <p>При смене площадки поля и результат поиска очистятся.</p>}
      </div>
      {site && <ReceiptSearch key={site.context} view={view} site={site} onRefresh={onRefresh}
        onClose={() => setClosed(true)} />}
    </section>
  );
}
