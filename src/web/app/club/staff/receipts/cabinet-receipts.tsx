"use client";

import { useEffect, useRef, useState } from "react";
import { fetchSites, type Site } from "../../../../lib/receipt-history";
import { CabinetLink, HistoryDesk } from "../../../shell/receipt/history-desk";
import { useStaff } from "../access";

type Directory = "loading" | "closed" | "error" | Site[];

export function CabinetReceipts() {
  const staff = useStaff();
  if (staff?.actor !== "admin") return null;
  return <DirectoryPage key={staff.view} view={staff.view} />;
}

function DirectoryPage({ view }: { view: string }) {
  const [sites, setSites] = useState<Directory>("loading");
  const title = useRef<HTMLHeadingElement>(null);
  const problem = useRef<HTMLHeadingElement>(null);

  useEffect(() => {
    const controller = new AbortController();
    void fetchSites(view, controller.signal).then(
      next => { if (!controller.signal.aborted) setSites(next); },
      () => { if (!controller.signal.aborted) setSites("error"); },
    );
    return () => controller.abort();
  }, [view]);

  useEffect(() => {
    if (sites === "loading") title.current?.focus();
    else problem.current?.focus();
  }, [sites]);

  return (
    <main aria-labelledby="title">
      <CabinetLink>В кабинет</CabinetLink>
      <h1 id="title" ref={title} tabIndex={-1}>Мои квитанции</h1>
      {sites === "loading" ? <p role="status">Загружаем площадки…</p> :
        sites === "closed" ? <section aria-labelledby="expired">
          <h2 id="expired" ref={problem} tabIndex={-1}>Доступ изменился. Откройте кабинет заново.</h2>
          <CabinetLink>Открыть кабинет</CabinetLink>
        </section> : sites === "error" || !sites.length ? <section aria-labelledby="access">
          <h2 id="access" ref={problem} tabIndex={-1}>{sites === "error" ? "Не удалось загрузить площадки" : "Нет доступных площадок"}</h2>
          <p>{sites === "error" ? "Проверьте соединение и повторите загрузку." : "Уточните доступ у владельца клуба."}</p>
          <button type="button" className="shell-action" onClick={() => window.location.reload()}>
            {sites === "error" ? "Повторить загрузку" : "Обновить список"}
          </button>
        </section> : <>
          <p>Найдите свою бронь по номеру или по исходному времени до переноса.</p>
          <HistoryDesk sites={sites} view={view} />
        </>}
    </main>
  );
}
