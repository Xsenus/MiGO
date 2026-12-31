"use client";

import { useEffect, useRef, useState } from "react";
import type { Site } from "../../../lib/receipt-history";
import { ReceiptSearch } from "./receipt-search";
import styles from "./receipt.module.css";

// Reload the staff shell so it rechecks the device even if the previous view was closed.
export function CabinetLink({ children }: { children: string }) {
  return <a className="shell-action" href="/club/staff">{children}</a>;
}

export function HistoryDesk({ sites, view }: { sites: Site[]; view: string }) {
  const [selected, setSelected] = useState(sites.length === 1 ? sites[0].key : "");
  const [closed, setClosed] = useState(false);
  const notice = useRef<HTMLHeadingElement>(null);
  const site = sites.find(item => item.key === selected);

  useEffect(() => {
    if (closed) notice.current?.focus();
  }, [closed]);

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
        {sites.length > 1 ? (
          <label>Площадка
            <select name="site" value={selected} aria-describedby="venue-hint"
              onChange={event => setSelected(event.target.value)}>
              <option value="" disabled>Выберите площадку</option>
              {sites.map(item => <option key={item.key} value={item.key}>{item.name}</option>)}
            </select>
          </label>
        ) : <strong>{site?.name}</strong>}
        <p id="venue-hint" aria-live="polite">
          {site ? <>Местное время · {site.name} ({site.zone})</> : "Укажите, где вы оформили бронь."}
        </p>
        {site && sites.length > 1 && <p>При смене площадки поля и результат поиска очистятся.</p>}
      </div>
      {site && <ReceiptSearch key={site.key} view={view} site={site} onClose={() => setClosed(true)} />}
    </section>
  );
}
