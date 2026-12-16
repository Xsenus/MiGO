export type ShellMode = "browser" | "telegram" | "max";
export type ShellTheme = "light" | "dark";
export type ShellViewport = { height: number; bottom: number };
export type ShellCapabilities = { back: boolean; viewport: boolean; theme: boolean; external: boolean };

// Внутренняя форма заглушки; не означает совместимость с версиями SDK мессенджеров.
export type StandBridge = {
  version: unknown;
  ready?: () => void;
  viewport?: () => unknown;
  theme?: () => unknown;
  onBack?: (listener: () => void) => void;
  offBack?: (listener: () => void) => void;
  openExternal?: (target: string) => void;
};

export interface ShellAdapter {
  ready(): ShellMode;
  getCapabilities(): ShellCapabilities;
  getViewport(): ShellViewport | null;
  getTheme(): ShellTheme;
  subscribeBack(listener: () => void): () => void;
  openExternal(target: string): boolean;
  dispose(): void;
}

export type BrowserShell = { viewport: () => ShellViewport | null; theme: () => ShellTheme };
export const demoExternalTarget = "/shell/sample-return";
const noOp = () => {};

function checkedViewport(raw: unknown): ShellViewport | null {
  if (!raw || typeof raw !== "object" || !("height" in raw) || !("bottom" in raw)) return null;
  const { height, bottom } = raw;
  if (typeof height !== "number" || !Number.isInteger(height) || height < 1 || height > 16384 ||
      typeof bottom !== "number" || !Number.isInteger(bottom) || bottom < 0 || bottom >= height || bottom > 256) return null;
  return { height, bottom };
}

type ActiveBridge = Omit<StandBridge, "version" | "ready">;

function capture<Args extends unknown[], Result>(
  source: StandBridge, read: (value: StandBridge) => ((...args: Args) => Result) | undefined,
): ((...args: Args) => Result) | undefined {
  try {
    const method = read(source);
    return typeof method === "function" ? (...args) => Reflect.apply(method, source, args) : undefined;
  } catch {
    // Один сбой getter отключает только его возможность; рендер не читает Bridge повторно.
    return undefined;
  }
}

export function createShellAdapter(mode: ShellMode, browser: BrowserShell, bridge?: StandBridge): ShellAdapter {
  let active: ActiveBridge | undefined;
  let started = false;
  let disposed = false;
  let backFailed = false;
  const removals = new Set<() => void>();

  return {
    ready() {
      if (!started && !disposed) {
        started = true;
        try {
          if (mode !== "browser" && bridge?.version === 1) {
            const initialize = capture(bridge, (source) => source.ready);
            if (initialize) {
              initialize();
              const methods = {
                viewport: capture(bridge, (source) => source.viewport),
                theme: capture(bridge, (source) => source.theme),
                onBack: capture(bridge, (source) => source.onBack),
                offBack: capture(bridge, (source) => source.offBack),
                openExternal: capture(bridge, (source) => source.openExternal),
              };
              if (!disposed) active = methods;
            }
          }
        } catch {
          // Сбой адаптера не делает обычный браузер недоступным.
        }
      }
      return active ? mode : "browser";
    },
    getCapabilities() {
      return {
        back: !backFailed && typeof active?.onBack === "function" && typeof active?.offBack === "function",
        viewport: typeof active?.viewport === "function",
        theme: typeof active?.theme === "function",
        external: typeof active?.openExternal === "function",
      };
    },
    getViewport() {
      try {
        const viewport = checkedViewport(active?.viewport?.());
        if (viewport) return viewport;
      } catch {
        // Используем размеры обычного окна.
      }
      return checkedViewport(browser.viewport());
    },
    getTheme() {
      try {
        const theme = active?.theme?.();
        if (theme === "light" || theme === "dark") return theme;
      } catch {
        // Системная тема не зависит от заглушки.
      }
      return browser.theme();
    },
    subscribeBack(listener) {
      const onBack = active?.onBack;
      const offBack = active?.offBack;
      if (!onBack || !offBack || backFailed) return noOp;
      let armed = false;
      let removed = false;
      const guarded = () => { if (armed && !disposed) listener(); };
      const remove = () => {
        if (removed) return;
        armed = false; // Сначала гасим обработчик, даже если сама отписка завершится ошибкой.
        removed = true;
        removals.delete(remove);
        try { offBack(guarded); } catch { /* обработчик уже не влияет на состояние */ }
      };
      try {
        onBack(guarded);
        // Синхронный callback при регистрации ещё не является событием «Назад».
        if (disposed) remove();
        else {
          armed = true;
          removals.add(remove);
        }
      } catch {
        backFailed = true;
        remove();
      }
      return remove;
    },
    openExternal(target) {
      // Только синтетический маркер. Ни window.open, ни запросов к указанному адресу.
      if (target !== demoExternalTarget || typeof active?.openExternal !== "function") return false;
      try { active.openExternal(target); return true; } catch { return false; }
    },
    dispose() {
      if (disposed) return;
      disposed = true;
      active = undefined;
      for (const remove of removals) remove();
    },
  };
}

export type DemoMode = ShellMode | "missing" | "broken";

export function createDemoBridge(mode: DemoMode): { requested: ShellMode; bridge?: StandBridge; emitBack: () => void } {
  const listeners = new Set<() => void>();
  const emitBack = () => { for (const listen of listeners) listen(); };
  if (mode === "browser") return { requested: "browser", emitBack };
  if (mode === "missing") return { requested: "telegram", emitBack };
  if (mode === "broken") return { requested: "max", emitBack, bridge: {
    version: 1, ready() { throw new Error("synthetic bridge unavailable"); },
  } };
  const bridge: StandBridge = {
    version: 1,
    ready: noOp,
    viewport: () => ({ height: 680, bottom: 16 }),
    theme: () => mode === "telegram" ? "dark" : "light",
  };
  if (mode === "telegram") {
    bridge.onBack = (listener) => { listeners.add(listener); };
    bridge.offBack = (listener) => { listeners.delete(listener); };
    bridge.openExternal = noOp;
  }
  // Заглушка MAX намеренно не обещает Back и открытие окна.
  return { requested: mode, bridge, emitBack };
}
