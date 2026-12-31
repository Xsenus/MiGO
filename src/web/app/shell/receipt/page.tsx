import type { Metadata } from "next";
import { headers } from "next/headers";
import { notFound } from "next/navigation";
import { ReceiptSearch } from "./receipt-search";
import { stand } from "./stand";

export const metadata: Metadata = { title: "Мои квитанции · MiGO" };

export default async function ReceiptPage() {
  const run = stand(await headers());
  if (!run) notFound();
  return (
    <main aria-labelledby="title">
      <p className="eyebrow">MiGO · Учебный клуб · Берлин</p>
      <h1 id="title">Мои квитанции</h1>
      <p>Найдите бронь, которую вы оформили на этой площадке. Для поиска подойдёт исходное время до переноса или номер брони.</p>
      <ReceiptSearch view={run.view} />
    </main>
  );
}
