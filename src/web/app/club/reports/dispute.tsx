"use client";

import { useEffect, useLayoutEffect, useRef, useState } from "react";
import { createPortal } from "react-dom";
import { clubFetch, staffView } from "../contract";
import { day } from "../club-schedule";
import { useStaff } from "../staff/access";
import { caseFilters, checkedAccess, checkedCases, checkedDecisions, checkedInspection, decisions, disputeReasons, reportStarts,
  type CaseFilter, type CasePage,
  validTarget, type Access, type Decision, type DisputeTarget, type Inspection, type LogPage, type Resolution } from "./consistency";
import type { Role } from "./contract";
import { checkedTracking, decisionJournal, partitionOf, type MissingDecision, type PendingDecision,
  type ReviewAccess, type Tracking } from "./decision-recovery";
import c from "../club.module.css";
import r from "./report.module.css";
import s from "./dispute.module.css";

type User = { actor: Role; view: string };
type Inputs = { row?: DisputeTarget; dates?: string[]; date?: string | null; refreshSummary?: () => void };
type Read = "inspect" | "history";
type Task = "options" | "save" | "close" | "lookup" | Read;
type Browse = { filter: CaseFilter; path: string[] };
const when = new Intl.DateTimeFormat("ru-RU", {
  timeZone: "Asia/Novosibirsk", dateStyle: "short", timeStyle: "short",
});

async function request(user: User, action: Task | "cases", fields: object, signal: AbortSignal) {
  if (staffView() !== user.view) throw new Error("denied");
  const response = await clubFetch("/club/reports/dispute", {
    method: "POST", headers: { "Content-Type": "application/json" }, cache: "no-store", redirect: "error",
    body: JSON.stringify({ actor: user.actor, action, ...fields }),
    signal: AbortSignal.any([signal, AbortSignal.timeout(10000)]),
  });
  const reply = await response.json();
  if (response.status === 403 || staffView() !== user.view) throw new Error("denied");
  if (!response.ok) throw new Error(reply.error);
  return reply;
}

function failure(code: string, task: Task) {
  if (code === "denied") return "Доступ изменился. Проверьте роль и разрешение у владельца клуба.";
  if (code === "upgrade_required") return "В этой версии клуба решения пока недоступны. Отчёт можно просматривать как раньше.";
  if (code === "invalid") return "Сверьте номер записи, дату и местное время игры с отчётом.";
  if (code === "changed" && task === "inspect")
    return "Расхождение не найдено. Сверьте данные с отчётом или откройте историю решений.";
  if (code === "changed" || code === "stale" || code === "reset")
    return "Запись или доступ изменились. Проверьте текущие данные ещё раз.";
  if (task === "close" || task === "save")
    return "Не удалось подтвердить сохранение. Сначала проверьте результат.";
  return "Не удалось получить данные. Проверьте соединение и повторите попытку.";
}

type BrowserProps = {
  user: User; access: Access; dates: string[]; date?: string | null; browse: Browse;
  load: (next: Browse) => void; select: (target: DisputeTarget) => void; manual: () => void;
};

function CaseBrowser({ user, access, dates, date, browse, load, select, manual }: BrowserProps) {
  const { actor, view } = user;
  const { filter, path } = browse;
  const after = path.at(-1) ?? "";
  const status = useRef<HTMLParagraphElement>(null);
  const [page, setPage] = useState<CasePage>();
  const [error, setError] = useState("");
  const [choice, setChoice] = useState(filter);

  useEffect(() => {
    const controller = new AbortController();
    const { signal } = controller;
    async function read() {
      try {
        const reply = await request({ actor, view }, "cases",
          { run: access.run, revision: access.revision, date, filter, after }, signal);
        if (!signal.aborted) setPage(checkedCases(reply,access,date ? [date] : dates,filter,after));
      } catch (reason) {
        if (signal.aborted) return;
        const code = reason instanceof Error ? reason.message : "";
        setError(code === "upgrade_required" ? "Для списка требуется обновление клуба. Можно ввести номер вручную." :
          code === "stale" || code === "reset" ? "Данные изменились. Закройте окно и откройте разбор заново." :
          code === "denied" ? "Доступ изменился. Проверьте роль и войдите заново." :
          "Не удалось получить полный список. Повторите загрузку.");
      }
    }
    void read();
    return () => controller.abort();
  }, [actor, view, access, dates, date, filter, after]);

  useLayoutEffect(() => {
    status.current?.focus({ preventScroll: true });
    status.current?.scrollIntoView({ block: "center", behavior: "instant" });
  }, [page,error]);

  return <section aria-label="Записи для разбора" className={s.cases}>
    <p className={s.meta}>{date ? day(date) : day(dates[0]) + " — " + day(dates[dates.length - 1])} · Время клуба</p>
    <form className={s.search} onSubmit={event => {
      event.preventDefault();
      load({ filter: choice, path: [] });
    }}>
      <label className={s.choice}>Состояние решения
        <select name="decisionFilter" autoComplete="off" value={choice}
          onChange={event => setChoice(event.target.value as CaseFilter)}>
          {Object.entries(caseFilters).map(([key,label]) => <option value={key} key={key}>{label}</option>)}
        </select>
      </label>
      <button type="submit">{error ? "Повторить загрузку" : "Показать"}</button>
    </form>
    <div role="status" aria-atomic="true">
      <p tabIndex={-1} ref={status} className={error ? c.warning : page ? s.result : c.progress}>
        {error || (!page ? "Проверяем расхождения…" : page.rows.length ?
          caseFilters[filter] + " · часть " + (path.length + 1) + " · записей " + page.rows.length :
          path.length ? "В этой части больше нет записей." : "За этот период по выбранному состоянию записей нет.")}
      </p>
    </div>
    {page && page.rows.length > 0 && <ol className={s.caseRows}>
      {page.rows.map(item => <li className={s.event} key={item.number}>
        <strong translate="no">№ {item.number}</strong>
        <p>{day(item.date)} · {item.start} · {item.status === "closed" ? "Закрыто" : caseFilters[item.status]}</p>
        <p className={s.meta}>{disputeReasons[item.reason]}</p>
        <button type="button" aria-label={"Проверить запись " + item.number}
          onClick={() => select({number:item.number,date:item.date,start:item.start})}>Проверить запись</button>
      </li>)}
    </ol>}
    <div className={s.actions}>
      {path.length > 0 && <button type="button" onClick={() => load({filter,path:path.slice(0,-1)})}>
        Предыдущая часть
      </button>}
      {page?.page.more && <button type="button" onClick={() => load({filter,path:[...path,page.page.last!]})}>
        Следующая часть
      </button>}
      <button type="button" onClick={manual}>Ввести номер вручную</button>
    </div>
  </section>;
}

function Finding({ item }: { item: Inspection | Resolution }) {
  return <p>{item.reason !== "receipt" && disputeReasons[item.reason]}
    {item.flagged > 0 && <> Оспорено чеков — {item.flagged}.</>}</p>;
}

function Event({ entry, history }: { entry: Resolution; history?: boolean }) {
  return <div className={s.event}>
    <strong>{decisions[entry.decision]}</strong>
    <p className={s.meta}>{entry.actor === "owner" ? "Владелец" : "Финансист"}{entry.own && " (вы)"} ·{" "}
      <time dateTime={entry.recorded}>{when.format(new Date(entry.recorded))}</time></p>
    {history && <><p>Игра {when.format(new Date(entry.slot))}</p><Finding item={entry}/></>}
  </div>;
}

export function DisputeButton(props: Inputs) {
  const staff = useStaff();
  const trigger = useRef<HTMLButtonElement>(null);
  const [host, setHost] = useState<HTMLElement>();
  if (staff?.actor !== "owner" && staff?.actor !== "finance") return null;
  return <>
    <button type="button" className={props.row ? r.cashToggle : r.switchReport} ref={trigger} aria-haspopup="dialog"
      onClick={() => setHost(trigger.current?.closest("main") ?? undefined)}>
      {props.row ? <>Решение<span className={r.sr}> по записи {props.row.number}</span></> : "Разбор расхождений"}
    </button>
    {host && createPortal(<Desk {...props} user={{actor: staff.actor, view: staff.view}} dismiss={submitted => {
      setHost(undefined);
      if (submitted && props.refreshSummary) props.refreshSummary();
      else trigger.current?.focus();
    }}/>, host)}
  </>;
}

function Desk({ row, dates, date, user, dismiss }: Inputs & { user: User; dismiss: (submitted: boolean) => void }) {
  const modal = useRef<HTMLDialogElement>(null);
  const submitted = useRef(false);
  const title = useRef<HTMLHeadingElement>(null);
  const notice = useRef<HTMLParagraphElement>(null);
  const task = useRef<AbortController | null>(null);
  const [busy, setBusy] = useState<Task | null>("options");
  const [access, setAccess] = useState<ReviewAccess>();
  const [tracking, setTracking] = useState<Tracking>();
  const [pending, setPending] = useState<PendingDecision>();
  const [missing, setMissing] = useState<MissingDecision>();
  const [storageFailed, setStorageFailed] = useState(false);
  const [allow, setAllow] = useState(false);
  const [target, setTarget] = useState<DisputeTarget>({
    number: row?.number ?? "", date: row?.date ?? date ?? "", start: row?.start ?? "",
  });
  const [facts, setFacts] = useState<Inspection>();
  const [decision, setDecision] = useState<Decision | "">("");
  const [history, setHistory] = useState<LogPage>();
  const [message, setMessage] = useState("");
  const [error, setError] = useState(false);
  const [retry, setRetry] = useState<Task>();
  const [list, setList] = useState<(Browse & { request: number })>();
  const [browsing, setBrowsing] = useState(false);
  const manualNumber = useRef<HTMLInputElement>(null);
  const saving = busy === "close" || busy === "save";

  function resetEvidence() {
    setHistory(undefined);
    setTracking(undefined);
    setFacts(undefined);
    setDecision("");
  }

  function change(fields: Partial<DisputeTarget>) {
    setTarget(current => ({ ...current, ...fields }));
    setRetry(undefined);
    setMessage("");
    resetEvidence();
  }

  function exit() {
    if (saving) return;
    task.current?.abort();
    modal.current?.close();
    dismiss(submitted.current);
  }

  function showCases(next: Browse) {
    change({});
    setList(current => ({ ...next, request: (current?.request ?? 0) + 1 }));
    setBrowsing(true);
  }

  async function run(action: Task, before?: number, selected = target, finish?: MissingDecision) {
    if (task.current) return;
    const controller = new AbortController();
    task.current = controller;
    const { signal } = controller;
    setBusy(action);
    setMessage("");
    setError(false);
    setRetry(undefined);
    setMissing(undefined);
    let step = action;
    let sent: PendingDecision | undefined;
    try {
      let policy = access;
      if (!policy || action === "options" || action === "save") {
        const edit = action === "save" && policy ? { run: policy.run, revision: policy.revision, finance: allow } : null;
        const reply = await request(user, edit ? "save" : "options", { ...edit, track:true }, signal);
        if (signal.aborted) return;
        const {disputePartition,...rights} = reply;
        policy = {...checkedAccess(rights, user.actor, edit ? policy : undefined),disputePartition};
        partitionOf(policy,access);
        setAccess(policy);
        setAllow(policy.finance);
        resetEvidence();
        setPending(undefined);
        setStorageFailed(false);
        if (!policy.permitted) {
          setMessage("В этом клубе только владелец может закрывать расхождения и читать решения.");
          return;
        }
        try {
          const previous = decisionJournal(policy).load();
          setPending(previous);
          if (previous && action === "options") {
            setMessage("В этой вкладке осталось решение без подтверждения. Сверьте его с журналом.");
            return;
          }
        } catch { setStorageFailed(true); }
        if (action === "save") {
          setMessage(allow ? "Финансисты теперь могут закрывать расхождения." : "Доступ оставлен только владельцу.");
          return;
        }
        if (action === "options" && !row) return;
        if (action === "options") step = "inspect";
      }
      if (step === "lookup" && pending) {
        const journal = decisionJournal(policy);
        journal.ensure(pending);
        const reply = await request(user,"lookup",{run:policy.run,revision:policy.revision,...pending},signal);
        if (signal.aborted) return;
        const result = journal.resolve(pending,reply,finish);
        setMessage(result.text);
        setMissing(result.missing);
        if (!result.missing) {
          setPending(undefined);
          submitted.current = true;
        }
        return;
      }
      if (step === "lookup") throw new Error("changed");
      if (!validTarget(selected, dates ?? [selected.date])) throw new Error("invalid");
      const write = step === "close" && facts && decision ? { stamp: facts.stamp, decision } : undefined;
      if (step === "close" && !write) throw new Error("changed");
      // A lost response can still mean the decision was recorded.
      if (write) {
        if (!tracking || pending || storageFailed) throw new Error("changed");
        try {
          sent = decisionJournal(policy).stage(selected.number,tracking,write.decision);
        } catch {
          setStorageFailed(true);
          setMessage("Решение не отправлено. Проверьте доступ к хранилищу вкладки и откройте разбор заново.");
          setError(true);
          return;
        }
        submitted.current = true;
      }
      const reply = await request(user, step, {
        run: policy.run, revision: policy.revision, ...selected, ...write, before, ...sent,
        track: step === "inspect" ? true : undefined,
      }, signal);
      if (signal.aborted) return;
      if (step === "history") {
        const page = checkedDecisions(reply, policy, user.actor, before);
        setHistory(page);
        setFacts(undefined);
        setMessage(page.entries.length ? "История решений по записи " + selected.number : "Решений по этой записи пока нет.");
      } else {
        const {tracking:details,...inspection} = reply;
        const current = checkedInspection(inspection as Inspection, policy, user.actor, selected, write);
        if (sent) {
          if (current.resolution?.sequence !== sent.sequence || details !== undefined) throw new Error("inconsistent");
          decisionJournal(policy).clear(sent);
          setTracking(undefined);
        } else setTracking(checkedTracking(details,policy,current.closed));
        setFacts(current);
        setHistory(undefined);
        setMessage(current.closed ? "Расхождение закрыто" : "Расхождение открыто");
      }
      setDecision("");
    } catch (reason) {
      if (signal.aborted) return;
      const code = reason instanceof Error ? reason.message : "";
      resetEvidence();
      if (sent && code !== "denied") {
        setPending(sent);
        setMessage("Не удалось подтвердить сохранение. Сначала проверьте своё решение в журнале.");
        setError(true);
        return;
      }
      if (step === "lookup" || code === "denied") setPending(undefined);
      if (code === "denied" && list) {
        setList(undefined);
        setTarget({number:"", date:date ?? "", start:""});
        setAccess(undefined);
        setMessage(failure(code,step));
        setError(true);
        return;
      }
      setMessage(failure(code, step));
      setError(true);
      if (code === "invalid" || (code === "changed" && step === "inspect")) return;
      setAccess(undefined);
      if (code !== "upgrade_required")
        setRetry(step === "save" || step === "lookup" || step === "close" ? "options" : step);
    } finally {
      if (task.current === controller) {
        task.current = null;
        setBusy(null);
      }
    }
  }

  useLayoutEffect(() => {
    const dialog = modal.current!;
    dialog.showModal();
    title.current?.focus();
    return () => { task.current?.abort(); task.current = null; dialog.close(); };
  }, []);

  useEffect(() => {
    void run("options");
  }, []);

  useLayoutEffect(() => {
    if (busy || !message || !notice.current) return;
    notice.current.focus({ preventScroll: true });
    // Keep the reason and the next step visible under the result in a short dialog.
    notice.current.scrollIntoView({ block: "center", behavior: "instant" });
  }, [busy, message]);

  const canLook = access?.permitted && !busy && !pending;
  const ready = target.number && target.start && target.date;
  const showTarget = row || list || facts || history || retry === "inspect" || retry === "history";
  return <dialog ref={modal} className={c.review + " " + s.dialog} aria-labelledby="review-title"
    onCancel={event => { event.preventDefault(); exit(); }}>
    <div className={c.line}>
      <h2 ref={title} id="review-title" tabIndex={-1}>Разбор расхождений</h2>
      <button type="button" className={c.close} aria-label="Закрыть окно" disabled={saving} onClick={exit}>
        <svg aria-hidden="true" width="20" height="20" viewBox="0 0 20 20">
          <path d="M5 5l10 10M15 5L5 15" fill="none" stroke="currentColor" strokeWidth="2" strokeLinecap="round"/>
        </svg>
      </button>
    </div>
    <div className={s.body}>
    {browsing && list && access?.permitted && user.actor === "owner" && dates && <CaseBrowser key={list.request}
      user={user} access={access} dates={dates} date={date} browse={list} load={showCases}
      select={picked => {
        setBrowsing(false);
        setTarget(picked);
        void run("inspect",undefined,picked);
      }} manual={() => {
        setBrowsing(false);
        setList(undefined);
        change({number:"", date:date ?? "", start:""});
        requestAnimationFrame(() => manualNumber.current?.focus());
      }}/>}
    {!browsing && <>
    {access && user.actor === "owner" && !list && <div className={s.policy}>
      <label><input type="checkbox" checked={allow} name="allowFinance" disabled={!!busy}
        onChange={event => setAllow(event.target.checked)}/>
        Разрешить финансистам клуба закрывать расхождения и читать решения</label>
      {allow !== access.finance && <button type="button" disabled={!!busy} onClick={() => void run("save")}>
        {allow ? "Разрешить доступ" : "Отозвать доступ"}
      </button>}
    </div>}
    {access?.permitted && !pending && !row && !list && user.actor === "owner" && dates?.length === 7 &&
      <button type="button" className={s.browse} disabled={!!busy}
        onClick={() => showCases({filter:"waiting",path:[]})}>Выбрать из списка</button>}
    {access?.permitted && !pending && !row && !list && <form onSubmit={event => { event.preventDefault(); void run("inspect"); }}>
      <p className={s.meta}>Введите данные из сверки платежей или чеков. Время указано по клубу.</p>
      <div className={s.fields}>
        <label>Номер записи
          <input ref={manualNumber} name="bookingNumber" type="text" placeholder="MG-0001 или OP-0001-1…" autoComplete="off" spellCheck={false}
            maxLength={42} value={target.number} disabled={!!busy} required
            onChange={event => change({ number: event.target.value.trim().toUpperCase() })}/>
        </label>
        <label>Дата игры
          <select value={target.date} autoComplete="off" name="gameDate" required disabled={!!busy}
            onChange={event => change({ date: event.target.value })}>
            <option value="">Выберите</option>
            {dates?.map(value => <option value={value} key={value}>{day(value)}</option>)}
          </select>
        </label>
        <label>Начало
          <select value={target.start} autoComplete="off" name="gameStart" required disabled={!!busy}
            onChange={event => change({ start: event.target.value })}>
            <option value="">Время</option>
            {reportStarts.map(start => <option key={start}>{start}</option>)}
          </select>
        </label>
      </div>
      <div className={s.actions}>
        <button type="submit" disabled={!!busy}>Проверить запись</button>
        <button type="button" disabled={!ready || !!busy} onClick={() => void run("history")}>История решений</button>
      </div>
    </form>}
    {showTarget && !pending && <p className={s.target}><strong translate="no">№ {target.number}</strong>{" · "}
      {day(target.date)} · {target.start}</p>}
    <div role="status" aria-atomic="true">
      {busy ? <p className={c.progress}>{saving ? "Сохраняем…" : "Проверяем данные…"}</p> :
        message && <p tabIndex={-1} ref={notice} className={error ? c.warning : s.result}>{message}</p>}
    </div>
    {retry && <button type="button" onClick={() => void run(retry)}>Проверить ещё раз</button>}
    {pending && access?.permitted && !busy && <div className={s.actions}>
      <button type="button" onClick={() => void run("lookup")}>Проверить моё решение</button>
      {missing && <button type="button" onClick={() => void run("lookup",undefined,target,missing)}>Завершить сверку</button>}
    </div>}
    {storageFailed && !busy && <p className={c.warning}>Хранилище вкладки недоступно. Можно читать историю, но закрытие временно недоступно.</p>}
    {facts && !busy && <div>
      <Finding item={facts}/>
      {facts.resolution ? <Event entry={facts.resolution}/> : <>
        <label className={s.choice}>Основание для закрытия
          <select value={decision} autoComplete="off" name="resolution" onChange={event => setDecision(event.target.value as Decision)}>
            <option value="">Выберите основание</option>
            {Object.entries(decisions).map(([code, label]) => <option key={code} value={code}>{label}</option>)}
          </select>
        </label>
        <p className={s.meta}>Решение останется в истории. Платежи, чеки, возвраты и итоги сверки сохранятся без изменений.</p>
        <button className={c.primary} type="button" disabled={!decision || storageFailed || !tracking} onClick={() => void run("close")}>Закрыть расхождение</button>
      </>}
    </div>}
    {history && !busy && <>
      {history.entries.map(entry => <Event key={entry.sequence} entry={entry} history/>)}
      {history.hasEarlier && <button type="button"
        onClick={() => void run("history", history.entries.at(-1)?.sequence)}>Предыдущие решения</button>}
    </>}
    {(row || list) && canLook && <div className={s.actions}>
      <button type="button" onClick={() => void run("history")}>История решений</button>
      <button type="button" onClick={() => void run("inspect")}>Проверить запись</button>
      {list && <button type="button" onClick={() => showCases(list)}>К списку</button>}
    </div>}
    </>}
    </div>
  </dialog>;
}
