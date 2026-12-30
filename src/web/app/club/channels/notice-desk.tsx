"use client";

import { useLayoutEffect, useRef, useState } from "react";
import { clubFetch, staffView } from "../contract";
import { checkedPage, checkedPolicy, filters, parties, results, titles,
  type Filter, type Item, type Page, type Policy, type Reviewer } from "./notice-data";
import c from "../club.module.css";
import s from "./notice.module.css";

type Task = "options" | "save" | "list" | "inspect" | "retry";
const date = new Intl.DateTimeFormat("ru-RU", {
  timeZone: "Asia/Novosibirsk", day: "numeric", month: "long", hour: "2-digit", minute: "2-digit",
});

function pageSummary(selection: Filter, count: number, part: number) {
  if (!count) {
    if (part > 1) return "В этой части больше нет заданий.";
    return selection === "all" ? "Заданий после четырёх попыток нет." : "По этому фильтру заданий нет.";
  }
  const heading = selection === "all" ? "Задания после четырёх попыток" :
    selection === "repeated" ? "Восстановлены вручную" : filters[selection];
  return heading + " · на странице " + count + " · часть " + part;
}

function Description({ item }: { item: Item }) {
  return <>
    <strong>{titles[item.kind]} · {parties[item.recipient]}</strong>
    <p>Корт {item.court} · <time dateTime={item.starts}>{date.format(new Date(item.starts))}</time></p>
    <p>Создано <time dateTime={item.created}>{date.format(new Date(item.created))}</time></p>
    {item.expires && <p>Срок до <time dateTime={item.expires}>{date.format(new Date(item.expires))}</time></p>}
    <p className={item.status === "absent" || item.status === "different" ? s.warn : s.status}>
      {results[item.status]}
    </p>
    {item.repeatedAt && <p>{item.byRole === "owner" ? "Владелец" : "Администратор"}{item.own && " (вы)"} ·{" "}
      <time dateTime={item.repeatedAt}>{date.format(new Date(item.repeatedAt))}</time></p>}
  </>;
}

export function NoticeDesk({ actor, view }: { actor: Reviewer; view: string }) {
  const active = useRef<AbortController | null>(null);
  const title = useRef<HTMLButtonElement>(null);
  const feedback = useRef<HTMLParagraphElement>(null);
  const chooser = useRef<HTMLSelectElement>(null);
  const [open, setOpen] = useState(false);
  const [busy, setBusy] = useState<Task>();
  const [policy, setPolicy] = useState<Policy>();
  const [admin, setAdmin] = useState(false);
  const [page, setPage] = useState<Page>();
  const [filter, setFilter] = useState<Filter>("all");
  const [cursors, setCursors] = useState<string[]>([]);
  const [item, setItem] = useState<Item>();
  const [verify, setVerify] = useState<Item>();
  const [message, setMessage] = useState("");
  const [problem, setProblem] = useState(false);
  const saving = busy === "save" || busy === "retry";

  useLayoutEffect(() => () => active.current?.abort(), []);
  useLayoutEffect(() => {
    if (!busy && message && document.activeElement !== chooser.current) feedback.current?.focus();
  }, [busy, message]);

  async function run(action: Task, target?: Item, path: string[] = [], selection = filter) {
    if (active.current) {
      if (busy !== "list" || action !== "list") return;
      active.current.abort();
    }
    const controller = new AbortController();
    const { signal } = controller;
    active.current = controller;
    setOpen(true);
    setBusy(action);
    setFilter(selection);
    setMessage("");
    setProblem(false);
    setItem(undefined);
    setVerify(undefined);
    setPage(undefined);
    const read = async (command: Task, fields: object = {}) => {
      if (staffView() !== view) throw new Error("denied");
      const response = await clubFetch("/club/channels/notice", {
        method: "POST", cache: "no-store", redirect: "error", headers: { "Content-Type": "application/json" },
        signal: AbortSignal.any([signal, AbortSignal.timeout(10000)]),
        body: JSON.stringify({ actor, action: command, ...fields }),
      });
      const reply = await response.json();
      signal.throwIfAborted();
      if (staffView() !== view || response.status === 403) throw new Error("denied");
      if (!response.ok) throw new Error(reply.error);
      return reply;
    };

    let changed = false;
    try {
      let rights = policy;
      if (!rights || action === "options") {
        rights = checkedPolicy(await read("options"), actor);
        setPolicy(rights);
        setAdmin(rights.admin);
      }
      if (!rights.permitted) {
        setFilter("all");
        setCursors([]);
        setMessage("В этом клубе разбирать уведомления может только владелец.");
        return;
      }
      if (action === "save") {
        rights = checkedPolicy(await read("save", { run: rights.run, revision: rights.revision, admin }), actor, rights);
        setPolicy(rights);
        setAdmin(rights.admin);
        changed = true;
      }
      const version = { run: rights.run, revision: rights.revision };
      if (target) {
        const value = checkedPage(await read(action, { ...version, handle: target.handle }), rights, actor, target);
        const current = value.items[0];
        setItem(current);
        setMessage(current.status === "absent" ? "Ящик проверен. Подтвердите восстановление." :
          current.status === "repeated" ? "В ящике есть восстановленное сообщение." : "Повтор недоступен.");
      } else {
        const before = path.at(-1);
        const reply = await read("list", { ...version, before, filter: selection === "all" ? undefined : selection });
        const value = checkedPage(reply, rights, actor, undefined, before, selection);
        setPage(value);
        setCursors(path);
        setMessage((changed ? admin ? "Доступ администраторам открыт. " : "Доступ оставлен владельцу. " : "") +
          pageSummary(selection,value.items.length,path.length + 1));
      }
    } catch (reason) {
      if (signal.aborted) return;
      setProblem(true);
      setPolicy(undefined);
      const code = reason instanceof Error ? reason.message : "";
      if (code === "upgrade_required") setMessage(selection === "all" ?
        "Для разбора уведомлений требуется обновление учебного клуба." :
        "Для фильтров требуется обновление учебного клуба. Откройте весь список.");
      else if (code === "denied") {
        setFilter("all");
        setCursors([]);
        setMessage("Доступ изменился. Проверьте роль и разрешение владельца.");
      }
      else if (code === "stale" || code === "reset" || code === "changed")
        setMessage("Данные изменились. Загрузите список заново.");
      else if (changed) setMessage("Правило сохранено. Не удалось обновить список.");
      else if (action === "save") setMessage("Ответ потерян. Проверьте текущее разрешение.");
      else if (target) {
        setVerify(target);
        setMessage(action === "retry" ? "Не удалось подтвердить восстановление. Сначала проверьте ящик." :
          "Не удалось проверить ящик. Повторите проверку.");
      } else setMessage("Не удалось загрузить задания. Проверьте соединение и повторите попытку.");
    } finally {
      if (active.current === controller) {
        active.current = null;
        setBusy(undefined);
      }
    }
  }

  function toggle() {
    if (saving) return;
    if (!open) return void run("options");
    active.current?.abort();
    active.current = null;
    setOpen(false);
    setFilter("all");
    setBusy(undefined);
    setPolicy(undefined);
    setPage(undefined);
    setItem(undefined);
    setVerify(undefined);
    setMessage("");
    setCursors([]);
    title.current?.focus();
  }

  return <section className={s.desk} aria-label="Разбор уведомлений">
    <h2><button type="button" ref={title} aria-expanded={open} aria-disabled={saving} onClick={toggle}>
      Разбор уведомлений <span aria-hidden="true">{open ? "−" : "+"}</span>
    </button></h2>
    {open && <div className={s.body}>
      <p className={s.hint}>Время клуба. Восстановление добавляет исходное сообщение в ящик MiGO. Доставку в мессенджер проверяйте отдельно.</p>
      {policy && actor === "owner" && <div className={s.policy}>
        <label><input type="checkbox" name="noticeAdmin" checked={admin} disabled={!!busy}
          onChange={event => setAdmin(event.target.checked)}/>Разрешить администраторам клуба разбирать и восстанавливать уведомления</label>
        {admin !== policy.admin && <button type="button" disabled={!!busy} onClick={() => void run("save")}>
          {admin ? "Разрешить доступ" : "Отозвать доступ"}
        </button>}
      </div>}
      {policy?.permitted && !item && !verify && busy !== "inspect" && busy !== "retry" &&
        <label className={s.filter}>Состояние сообщения
          <select ref={chooser} name="noticeFilter" value={filter} disabled={!!busy && busy !== "list"}
            onChange={event => void run("list",undefined,[],event.target.value as Filter)}>
            {Object.entries(filters).map(([key,label]) => <option key={key} value={key}>{label}</option>)}
          </select>
        </label>}
      <div role="status" aria-atomic="true">
        {busy ? <p className={c.progress}>{busy === "save" ? "Сохраняем правило…" :
          busy === "retry" ? "Восстанавливаем сообщение…" : "Проверяем данные…"}</p> :
          <p ref={feedback} tabIndex={-1} className={problem ? c.warning : s.info}>{message}</p>}
      </div>
      {page && page.items.length > 0 && <ol className={s.rows}>
        {page.items.map((row,index) => <li key={row.handle}>
          <Description item={row}/>
          {row.status === "absent" && <button type="button"
            aria-label={"Проверить ящик · " + titles[row.kind] + " · запись " + (index + 1)}
            onClick={() => void run("inspect",row)}>Проверить ящик</button>}
        </li>)}
      </ol>}
      {item && <div className={s.entry}>
        <Description item={item}/>
        {item.status === "absent" && <button type="button" className={c.primary}
          onClick={() => void run("retry",item)}>Восстановить в ящике</button>}
      </div>}
      {!busy && <div className={s.actions}>
        {verify ? <button type="button" onClick={() => void run("inspect",verify)}>Проверить результат</button> :
          item ? <button type="button" onClick={() => void run("list",undefined,cursors)}>Вернуться к списку</button> :
          <>
            {page && cursors.length > 0 && <button type="button"
              onClick={() => void run("list",undefined,cursors.slice(0,-1))}>Предыдущая часть</button>}
            {page?.more && <button type="button" onClick={() => void run("list",undefined,
              [...cursors,page.items[page.items.length-1].handle])}>Следующая часть</button>}
            <button type="button" onClick={() => void run("options")}>{problem ? "Загрузить заново" : "Обновить список"}</button>
            {problem && filter !== "all" && <button type="button" onClick={() => void run("options",undefined,[],"all")}>
              Показать все задания
            </button>}
          </>}
      </div>}
    </div>}
  </section>;
}
