import { useLayoutEffect, useRef, useState, type ReactNode } from "react";
import { clubFetch, staffView } from "../contract";
import { checkedPage, type PageRequest, type Part, type HistoryPage, type Visit, type AccessEvent } from "./history";
import c from "../club.module.css";
import s from "./people.module.css";

export type DirectoryScope = {
  run: string; actor: "admin" | "owner"; locked: boolean; onLost: (text: string) => void;
};
type Inputs = DirectoryScope & {
  card: { subject: string; revision: number; earlier?: Record<Part,string|null>; visits: Visit[]; events: AccessEvent[] };
  part: Part;
  render: (row: Visit | AccessEvent) => ReactNode;
};

async function fetchPage(request: PageRequest, signal: AbortSignal) {
  const view = staffView();
  const response = await clubFetch("/club/people/data", {
    method:"POST", cache:"no-store", redirect:"error", headers:{"Content-Type":"application/json"},
    signal: AbortSignal.any([signal, AbortSignal.timeout(10000)]), body: JSON.stringify(request),
  });
  if (response.status === 403 || view !== staffView())
    return "Доступ изменился. Проверьте вход и загрузите список заново.";
  if (response.status === 409) return "Карточка изменилась или стенд перезапущен. Обновите список.";
  if (!response.ok) throw new Error("unavailable");
  const data = await response.json();
  if (staffView() !== view) return "Вход изменился. Загрузите список заново.";
  return checkedPage(request, data);
}

function HistoryControls({ earlier, path, retry, disabled, visits, load }: {
  earlier: string | null; path: string[]; retry?: string[]; disabled: boolean; visits: boolean;
  load: (next: string[]) => Promise<void>;
}) {
  return <div className={s.pages}>
    {retry && <button type="button" disabled={disabled} onClick={() => void load(retry)}>Повторить загрузку</button>}
    {path.length > 0 && <button type="button" disabled={disabled} onClick={() => void load(path.slice(0,-1))}>
      {visits ? "Более новые записи" : "Более новые изменения"}</button>}
    {earlier && <button type="button" disabled={disabled} onClick={() => void load([...path,earlier])}>
      {visits ? "Более ранние записи" : "Более ранние изменения"}</button>}
  </div>;
}

export function HistorySection({ run, actor, card, part, locked, onLost, render }: Inputs) {
  const first = { entries: card[part], earlier: card.earlier?.[part] ?? null };
  const [page, setPage] = useState<HistoryPage>(first);
  const [path, setPath] = useState<string[]>([]);
  const [retry, setRetry] = useState<string[]>();
  const [busy, setBusy] = useState(false);
  const controller = useRef<AbortController | null>(null);
  const heading = useRef<HTMLHeadingElement>(null);
  const warning = useRef<HTMLParagraphElement>(null);
  const focus = useRef(false);
  const visits = part === "visits";
  const paged = page.earlier !== null || path.length > 0;
  const title = visits ? "Записи на корт" : "История доступа";

  useLayoutEffect(() => () => controller.current?.abort(), []);
  useLayoutEffect(() => {
    if (busy || !focus.current) return;
    focus.current = false;
    const target = retry ? warning.current : heading.current;
    target?.focus({preventScroll:true});
    target?.scrollIntoView({block: "start", behavior: "instant"});
  }, [busy, path, retry]);

  async function load(next: string[]) {
    if (locked || controller.current) return;
    focus.current = true;
    setRetry(undefined);
    const before = next.at(-1);
    if (!before) {
      setPage(first);
      setPath([]);
      return;
    }
    const task = new AbortController();
    controller.current = task;
    const request = {run, actor, subject:card.subject, revision:card.revision, action:part, before};
    setBusy(true);
    try {
      const result = await fetchPage(request, task.signal);
      if (task.signal.aborted) return;
      if (typeof result === "string") return onLost(result);
      setPage(result);
      setPath(next);
    } catch {
      if (!task.signal.aborted) setRetry(next);
    } finally {
      controller.current = null;
      setBusy(false);
    }
  }

  return <section className={s.section} aria-labelledby={part+"-title"} aria-busy={busy}>
    <h3 id={part+"-title"} ref={heading} tabIndex={-1}>{title}
      {paged && <span className={s.pageNumber}>Страница {path.length+1}</span>}
    </h3>
    {page.entries.length ? <ol>{page.entries.map(render)}</ol> :
      <p>{visits ? "Пока нет записей на корт." : "Доступ ещё не меняли."}</p>}
    {busy && <p role="status">Загружаем историю…</p>}
    {retry && <p ref={warning} className={c.warning} role="alert" tabIndex={-1}>
      Не удалось проверить историю. На экране осталась прежняя страница.</p>}
    {paged && <HistoryControls earlier={page.earlier} path={path} retry={retry} disabled={locked || busy}
      visits={visits} load={load}/>}
  </section>;
}
