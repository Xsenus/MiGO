import Link from "next/link";
import { connection } from "next/server";

type Scenario = "ready" | "empty";

function localApi(): URL | undefined {
  try {
    const url = new URL(process.env.MIGO_STAND_API_URL ?? "");
    // URL задаёт только локальный запуск, не запрос браузера или параметры страницы.
    if (url.protocol !== "http:" || url.hostname !== "127.0.0.1" || !url.port ||
        url.username || url.password || url.pathname !== "/" || url.search || url.hash) {
      return;
    }

    return url;
  } catch {
    return;
  }
}

async function loadStand(): Promise<"ready" | "unavailable"> {
  const api = localApi();
  if (!api) return "unavailable";

  try {
    const control = { cache: "no-store", redirect: "error", signal: AbortSignal.timeout(4_000) } as const;
    const readiness = await fetch(new URL("/health/ready", api), control);
    if (!readiness.ok || (await readiness.json()).status !== "ready") return "unavailable";

    const samples: Scenario[] = ["ready", "empty"];
    const valid = await Promise.all(samples.map(async (sample) => {
      const response = await fetch(new URL(`/api/v1/stand/scenarios/${sample}`, api), control);
      if (!response.ok) return false;
      const value = await response.json();
      return value?.mode === "synthetic" && value.id === sample && value.state === sample;
    }));

    return valid.every(Boolean) ? "ready" : "unavailable";
  } catch {
    return "unavailable";
  }
}

export default async function StandPage() {
  // На сборке нет API/БД; статус нельзя вычислять как статический HTML или кешировать.
  await connection();
  const state = await loadStand();
  return (
    <main aria-labelledby="stand-title">
      <p className="eyebrow">MiGO · Синтетика</p>
      <h1 id="stand-title">Внутренний стенд</h1>
      <p>Проверка связи Web, API и PostgreSQL. Реальной записи и оплаты здесь нет.</p>
      <section aria-label="Состояние стенда" aria-live="polite" data-state={state}>
        {state === "ready" ? (
          <>
            <h2>Стенд готов</h2>
            <ul><li>Готовый учебный сценарий</li><li>Пустой учебный сценарий</li></ul>
          </>
        ) : (
          <>
            <h2>Стенд недоступен</h2>
            <p>Связь с API или базой не подтверждена. Повторите после восстановления.</p>
          </>
        )}
      </section>
      <nav className="shell-footer" aria-label="Проверки стенда">
        <Link className="shell-action" href="/shell">Проверить оболочки</Link>
      </nav>
    </main>
  );
}
