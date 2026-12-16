"use client";

import { useCallback, useEffect, useRef, useState } from "react";
import { createDemoBridge, createShellAdapter, demoExternalTarget } from "../../lib/stand-shell";
import type { DemoMode, ShellAdapter, ShellMode } from "../../lib/stand-shell";

const choices: readonly { mode: DemoMode; name: string }[] = [
  { mode: "browser", name: "Браузер" }, { mode: "telegram", name: "Telegram" },
  { mode: "max", name: "MAX" }, { mode: "missing", name: "Нет Bridge" }, { mode: "broken", name: "Сбой Bridge" },
];
const names: Record<ShellMode, string> = { browser: "Браузер", telegram: "Заглушка Telegram", max: "Заглушка MAX" };

type Runtime = {
  selection: DemoMode;
  active: ShellMode;
  adapter: ShellAdapter;
  emitBack: () => void;
  viewport: ReturnType<ShellAdapter["getViewport"]>;
  theme: ReturnType<ShellAdapter["getTheme"]>;
};

export function ShellPreview() {
  const [mode, setMode] = useState<DemoMode>("browser");
  const [runtime, setRuntime] = useState<Runtime>();
  const [details, setDetails] = useState(false);
  const [note, setNote] = useState("");
  const opener = useRef<HTMLButtonElement>(null);
  const heading = useRef<HTMLHeadingElement>(null);
  const previousDetails = useRef(false);
  const closeDetails = useCallback(() => setDetails(false), []);

  useEffect(() => {
    const demo = createDemoBridge(mode);
    const colorScheme = window.matchMedia("(prefers-color-scheme: dark)");
    const adapter = createShellAdapter(demo.requested, {
      viewport: () => ({ height: window.innerHeight, bottom: 0 }),
      theme: () => colorScheme.matches ? "dark" : "light",
    }, demo.bridge);
    const active = adapter.ready();
    const unsubscribe = adapter.subscribeBack(closeDetails);
    const refresh = () => setRuntime({ selection: mode, active, adapter, emitBack: demo.emitBack,
      viewport: adapter.getViewport(), theme: adapter.getTheme() });
    refresh();
    window.addEventListener("resize", refresh);
    colorScheme.addEventListener("change", refresh);
    return () => {
      window.removeEventListener("resize", refresh);
      colorScheme.removeEventListener("change", refresh);
      unsubscribe();
      adapter.dispose();
    };
  }, [mode, closeDetails]);

  useEffect(() => {
    if (details === previousDetails.current) return;
    previousDetails.current = details;
    (details ? heading.current : opener.current)?.focus();
  }, [details]);

  const current = runtime?.selection === mode ? runtime : undefined;
  const active = current?.active ?? "browser";
  const flags = current?.adapter.getCapabilities();
  const fallback = mode !== "browser" && current?.active === "browser";

  return (
    <>
      <section className="shell-screen" aria-labelledby="shell-modes">
        <h2 id="shell-modes">Режим проверки</h2>
        <div className="shell-actions" role="group" aria-label="Синтетическое окружение">
          {choices.map(({ mode: option, name }) => (
            <button className="shell-action" type="button" key={option} aria-pressed={mode === option}
              onClick={() => { setMode(option); setNote(""); }}>
              <span className="shell-choice-mark" aria-hidden="true">{mode === option ? "✓" : ""}</span>{name}
            </button>
          ))}
        </div>
        <div role="status" className="shell-feedback">
          <p><strong>Текущая оболочка:</strong> {names[active]}</p>
          {fallback && <p>Заглушка недоступна. Обычный браузер продолжает работать.</p>}
          {note && <p>{note}</p>}
        </div>
        <dl className="shell-facts">
          <div><dt>Возврат</dt><dd>{flags?.back ? "Кнопка оболочки и кнопка на экране" : "Кнопка на экране"}</dd></div>
          <div><dt>Высота окна</dt><dd>{current?.viewport ? current.viewport.height + " пкс" + (current.viewport.bottom ? ", нижний отступ " + current.viewport.bottom + " пкс" : "") : "Уточняется"}</dd></div>
          <div><dt>Тема среды</dt><dd>{current ? current.theme === "dark" ? "Тёмная" : "Светлая" : "Уточняется"}</dd></div>
        </dl>
      </section>
      <section className="shell-screen" aria-label="Общий учебный экран">
        {details ? (
          <>
            <h2 tabIndex={-1} ref={heading}>Учебная карточка</h2>
            <p>Содержимое не зависит от оболочки. Данные никуда не отправляются.</p>
            <div className="shell-actions">
              <button type="button" className="shell-action" onClick={closeDetails}>Назад</button>
              {flags?.back && <button type="button" className="shell-action" onClick={current?.emitBack}>Событие «Назад» в заглушке</button>}
            </div>
          </>
        ) : (
          <>
            <h2>Общий экран</h2>
            <p>Карточка открывается в обычном браузере, даже если заглушка не отвечает.</p>
            <div className="shell-actions">
              <button type="button" className="shell-action" ref={opener} onClick={() => setDetails(true)}>Открыть учебную карточку</button>
              {flags?.external && <button type="button" className="shell-action" onClick={() =>
                setNote(current?.adapter.openExternal(demoExternalTarget)
                  ? "Команда передана заглушке. Окно не открывалось." : "Заглушка не ответила. Используйте навигацию на экране.")
              }>Проверить внешнее открытие</button>}
            </div>
          </>
        )}
      </section>
    </>
  );
}
