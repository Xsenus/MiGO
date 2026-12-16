import type { Metadata } from "next";
import Link from "next/link";
import { ShellPreview } from "./shell-preview";

export const metadata: Metadata = { title: "MiGO · оболочки стенда" };

export default function ShellPage() {
  return (
    <main className="shell-page" aria-labelledby="shell-title">
      <p className="eyebrow">MiGO · Синтетика</p>
      <h1 id="shell-title">Оболочки MiGO</h1>
      <p>Один браузерный экран для Web, Telegram и MAX. Здесь только заглушки: без входа, записи и оплаты.</p>
      <ShellPreview />
      <nav className="shell-footer" aria-label="Навигация стенда">
        <Link className="shell-action" href="/">На главную стенда</Link>
      </nav>
    </main>
  );
}
