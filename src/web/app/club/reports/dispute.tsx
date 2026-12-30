"use client";

import { useEffect, useLayoutEffect, useRef, useState } from "react";
import { createPortal } from "react-dom";
import { clubFetch, staffView } from "../contract";
import { day } from "../club-schedule";
import { useStaff } from "../staff/access";
import { checkedAccess, checkedDecisions, checkedInspection, decisions, disputeReasons, reportStarts,
  validTarget, type Access, type Decision, type DisputeTarget, type Inspection, type LogPage, type Resolution } from "./consistency";
import type { Role } from "./contract";
import c from "../club.module.css";
import r from "./report.module.css";
import s from "./dispute.module.css";

type User = { actor: Role; view: string };
type Inputs = { row?: DisputeTarget; dates?: string[]; date?: string | null; refreshSummary?: () => void };
type Read = "inspect" | "history";
type Task = "options" | "save" | "close" | Read;
const when = new Intl.DateTimeFormat("ru-RU", {
  timeZone: "Asia/Novosibirsk", dateStyle: "short", timeStyle: "short",
});

async function request(user: User, action: Task, fields: object, signal: AbortSignal) {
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
  const [access, setAccess] = useState<Access>();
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
  const saving = busy === "close" || busy === "save";

  function resetEvidence() {
    setHistory(undefined);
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

  async function run(action: Task, before?: number) {
    if (task.current) return;
    const controller = new AbortController();
    task.current = controller;
    const { signal } = controller;
    setBusy(action);
    setMessage("");
    setError(false);
    setRetry(undefined);
    let step = action;
    try {
      let policy = access;
      if (!policy || action === "options" || action === "save") {
        const edit = action === "save" && policy ? { run: policy.run, revision: policy.revision, finance: allow } : null;
        const reply = await request(user, edit ? "save" : "options", edit ?? {}, signal);
        if (signal.aborted) return;
        policy = checkedAccess(reply, user.actor, edit ? policy : undefined);
        setAccess(policy);
        setAllow(policy.finance);
        resetEvidence();
        if (!policy.permitted) {
          setMessage("В этом клубе только владелец может закрывать расхождения и читать решения.");
          return;
        }
        if (action === "save") {
          setMessage(allow ? "Финансисты теперь могут закрывать расхождения." : "Доступ оставлен только владельцу.");
          return;
        }
        if (action === "options" && !row) return;
        if (action === "options") step = "inspect";
      }
      if (!validTarget(target, dates ?? [target.date])) throw new Error("invalid");
      const write = step === "close" && facts && decision ? { stamp: facts.stamp, decision } : undefined;
      if (step === "close" && !write) throw new Error("changed");
      // A lost response can still mean the decision was recorded.
      if (write) submitted.current = true;
      const reply = await request(user, step, {
        run: policy.run, revision: policy.revision, ...target, ...write, before,
      }, signal);
      if (signal.aborted) return;
      if (step === "history") {
        const page = checkedDecisions(reply, policy, user.actor, before);
        setHistory(page);
        setFacts(undefined);
        setMessage(page.entries.length ? "История решений по записи " + target.number : "Решений по этой записи пока нет.");
      } else {
        const current = checkedInspection(reply, policy, user.actor, target, write);
        setFacts(current);
        setHistory(undefined);
        setMessage(current.closed ? "Расхождение закрыто" : "Расхождение открыто");
      }
      setDecision("");
    } catch (reason) {
      if (signal.aborted) return;
      const code = reason instanceof Error ? reason.message : "";
      resetEvidence();
      setMessage(failure(code, step));
      setError(true);
      if (code === "invalid" || (code === "changed" && step === "inspect")) return;
      setAccess(undefined);
      if (code !== "upgrade_required")
        setRetry(step === "save" ? "options" : step === "close" ? "inspect" : step);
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

  const canLook = access?.permitted && !busy;
  const ready = target.number && target.start && target.date;
  const showTarget = row || facts || history || retry === "inspect" || retry === "history";
  return <dialog ref={modal} className={c.review + " " + s.dialog} aria-labelledby="review-title"
    onCancel={event => { event.preventDefault(); exit(); }}>
    <div className={c.line}>
      <h2 ref={title} id="review-title" tabIndex={-1}>Разбор расхождений</h2>
      <button type="button" className={c.close} aria-label="Закрыть окно" disabled={saving} onClick={exit}>×</button>
    </div>
    {access && user.actor === "owner" && <div className={s.policy}>
      <label><input type="checkbox" checked={allow} name="allowFinance" disabled={!!busy}
        onChange={event => setAllow(event.target.checked)}/>
        Разрешить финансистам клуба закрывать расхождения и читать решения</label>
      {allow !== access.finance && <button type="button" disabled={!!busy} onClick={() => void run("save")}>
        {allow ? "Разрешить доступ" : "Отозвать доступ"}
      </button>}
    </div>}
    {access?.permitted && !row && <form onSubmit={event => { event.preventDefault(); void run("inspect"); }}>
      <p className={s.meta}>Введите данные из сверки платежей или чеков. Время указано по клубу.</p>
      <div className={s.fields}>
        <label>Номер записи
          <input name="bookingNumber" type="text" placeholder="MG-0001 или OP-0001-1…" autoComplete="off" spellCheck={false}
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
    {showTarget && <p className={s.target}><strong translate="no">№ {target.number}</strong>{" · "}
      {day(target.date)} · {target.start}</p>}
    <div role="status" aria-atomic="true">
      {busy ? <p className={c.progress}>{saving ? "Сохраняем…" : "Проверяем данные…"}</p> :
        message && <p tabIndex={-1} ref={notice} className={error ? c.warning : s.result}>{message}</p>}
    </div>
    {retry && <button type="button" onClick={() => void run(retry)}>Проверить ещё раз</button>}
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
        <button className={c.primary} type="button" disabled={!decision} onClick={() => void run("close")}>Закрыть расхождение</button>
      </>}
    </div>}
    {history && !busy && <>
      {history.entries.map(entry => <Event key={entry.sequence} entry={entry} history/>)}
      {history.hasEarlier && <button type="button"
        onClick={() => void run("history", history.entries.at(-1)?.sequence)}>Предыдущие решения</button>}
    </>}
    {row && canLook && <div className={s.actions}>
      <button type="button" onClick={() => void run("history")}>История решений</button>
      <button type="button" onClick={() => void run("inspect")}>Проверить запись</button>
    </div>}
  </dialog>;
}
