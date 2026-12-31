"use client";

import { useEffect, useRef, useState } from "react";
import { readSites, type Site } from "../../../../lib/receipt-history";
import { HistoryDesk } from "../../../shell/receipt/history-desk";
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
    async function load() {
      try {
        const response = await fetch("/club/staff/receipts/read", {
          method: "POST", cache: "no-store", redirect: "error", body: "[]",
          headers: { "Content-Type": "application/json", "X-Club-View": view },
          signal: AbortSignal.any([controller.signal, AbortSignal.timeout(8500)]),
        });
        const next = response.status === 404 ? "closed" :
          response.status === 200 ? readSites(await response.json()) : "error";
        if (!controller.signal.aborted) setSites(next);
      } catch {
        if (!controller.signal.aborted) setSites("error");
      }
    }
    void load();
    return () => controller.abort();
  }, [view]);

  useEffect(() => {
    if (sites === "loading") title.current?.focus();
    else problem.current?.focus();
  }, [sites]);

  return (
    <main aria-labelledby="title">
      <a className="shell-action" href="/club/staff">В кабинет</a>
      <h1 id="title" ref={title} tabIndex={-1}>Мои квитанции</h1>
      {sites === "loading" ? <p role="status">Загружаем площадки…</p> :
        sites === "closed" ? <section aria-labelledby="expired">
          <h2 id="expired" ref={problem} tabIndex={-1}>Доступ изменился. Откройте кабинет заново.</h2>
          <a className="shell-action" href="/club/staff">Открыть кабинет</a>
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
