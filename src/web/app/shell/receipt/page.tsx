import type { Metadata } from "next";
import { headers } from "next/headers";
import { notFound } from "next/navigation";
import { HistoryDesk } from "./history-desk";
import { directory, stand } from "./stand";

export const metadata: Metadata = { title: "Мои квитанции · MiGO" };

export default async function ReceiptPage() {
  const run = stand(await headers());
  if (!run) notFound();
  const sites = await directory(run);
  return (
    <main aria-labelledby="title">
      <p className="eyebrow">MiGO · Учебный клуб</p>
      <h1 id="title">Мои квитанции</h1>
      {sites?.length ? <>
        <p>Найдите свою бронь по номеру или по исходному времени до переноса.</p>
        <HistoryDesk sites={sites} view={run.view} />
      </> : <section aria-labelledby="access">
        <h2 id="access">{sites ? "Нет доступных площадок" : "Не удалось загрузить площадки"}</h2>
        <p>{sites ? "Уточните доступ у владельца клуба." : "Проверьте соединение и повторите загрузку."}</p>
        <form action="/shell/receipt" method="get">
          <button type="submit" className="shell-action">{sites ? "Обновить список" : "Повторить загрузку"}</button>
        </form>
      </section>}
    </main>
  );
}
