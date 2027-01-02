"use client";

import { useEffect, useLayoutEffect, useRef, useState } from "react";
import { StaffHeader, useStaff, type Staff } from "../staff/access";
import { usePendingNavigation } from "../use-calendar";
import { price } from "../club-schedule";
import { amountLabel, checkJournal, Denial, minor, paymentLabels, plus, readDay, reasons, request, stamp, when,
  type Entry, type History, type Log, type Policy, type Snapshot, type Terms, type Trainer, type Write } from "./contract";
import { RuleForm, TermsSummary } from "./rule-form";
import { CoachStatement } from "./statement";
import { operationJournal, reference, type Dismissal, type Receipt, type Reference } from "./operation-journal";
import c from "../club.module.css";
import s from "./pay.module.css";

type Review = {body: Write; title: string; detail: string; terms?: Terms};
type Panel = {kind:"rule"; current?:Policy} | {kind:"lesson"; row:Entry} | {kind:"history"};
type Feedback = {text:string; error?:boolean; pageError?:boolean; reload?:boolean; terms?:Terms; today?:string;
  lookupError?:boolean; dismiss?:Dismissal};
type Pending = {day:string; detail:string; terms?:Terms; ref:Reference; partition:string};

export default function CoachPay() {
  const user = useStaff();
  return user?.actor==="owner" ? <Owner key={user.view} user={user}/> : null;
}

// Keep this independent of the failed request. Editing the date must never
// retarget "Повторить загрузку" or change the date printed in the alert.
function AnotherDay({failed,today,load}:{failed:string; today?:string; load:(date:string)=>void}) {
  const [date,select] = useState(failed);
  const min = today ? plus(today,-365) : "0001-01-01";
  const max = today ? plus(today,365) : "9999-12-31";
  const outside = !!date && (date.length!==10 || date<min || date>max);
  const valid = !!date && date!==failed && !outside;
  return <form className={s.actions+" "+s.otherDay} onSubmit={event=>{
    event.preventDefault();
    if (valid) load(date);
  }}>
    <label>Другой день занятий
      <input type="date" name="day" required min={min} max={max} value={date}
        aria-describedby="day-range" aria-invalid={outside || undefined}
        onChange={event=>select(event.target.value)}/>
    </label>
    <button type="submit" className={c.primary} disabled={!valid}>Показать</button>
    <p className={s.note} id="day-range">{today ? "С "+when(min)+" по "+when(max) :
      "Можно выбрать день в пределах 365 дней до или после сегодняшней даты клуба."}</p>
  </form>;
}

function Owner({user}:{user:Staff}) {
  const [data,setData] = useState<Snapshot>();
  const [trainers,setTrainers] = useState<Trainer[]>([]);
  const [busy,setBusy] = useState(true);
  const [feedback,say] = useState<Feedback>();
  const [panel,show] = useState<Panel>();
  const [review,check] = useState<Review>();
  const [uncertain,setUncertain] = useState(false);
  const [lost,setLost] = useState(false);
  const [reconcile,setReconcile] = useState<Pending>();
  const [logs,setLogs] = useState<Log[]>([]);
  const [history,setHistory] = useState<History[]>([]);
  const [pageStart,setPageStart] = useState(-1);
  const firstAdded = useRef<HTMLElement>(null);
  const [more,setMore] = useState(false);
  const [correction,setCorrection] = useState("");
  const [reason,setReason] = useState("rate_error");
  const [day,pick] = useState("");
  const [statement,setStatement] = useState(false);
  const dialog = useRef<HTMLDialogElement>(null);
  const message = useRef<HTMLDivElement>(null);
  const progress = useRef<HTMLParagraphElement>(null);
  const prompt = useRef<HTMLHeadingElement>(null);
  const opening = useRef<HTMLButtonElement|null>(null);
  const reviewTrigger = useRef<HTMLElement|null>(null);
  const latest = useRef(0);
  const posting = useRef(false);
  const view = user.view;
  const name = (id:number|null) => id===null ? "Весь клуб" :
    trainers.find(t=>t.person===id)?.name ?? "Тренер № "+id;
  usePendingNavigation(!!reconcile || (!!review && (busy || uncertain)));

  function close(focus = true) {
    ++latest.current;
    say(undefined);
    reviewTrigger.current=null;
    dialog.current?.close();
    show(undefined);
    check(undefined);
    setUncertain(false);
    setLogs([]);
    setBusy(false);
    if (focus) opening.current?.focus();
  }

  function denied() {
    close(false);
    setData(undefined);
    setTrainers([]);
    setHistory([]);
    setReconcile(undefined);
    setStatement(false);
    setLost(true);
    const lostReply = reconcile || uncertain;
    say({text:"Доступ изменился. Вернитесь в кабинет и проверьте роль."+
      (lostReply ? " После входа сверьте историю перед повторной записью." : ""),error:true});
  }

  async function load(date?:string, note?:string, saved=false, dismiss?:Dismissal, pending=reconcile) {
    // A reply may be lost after commit. Re-read only the affected day, even after a failed read.
    const target = pending?.day ?? date;
    const index = ++latest.current;
    // Hide the previous day's amounts as soon as the owner requests a read.
    setData(undefined);
    pick(target ?? "");
    setBusy(true);
    say(undefined);
    let checking=false;
    try {
      const [initial, roster] = await Promise.all([
        readDay(view,target),
        request<{members:(Trainer & {role:string})[]}>(view,{action:"team"},true),
      ]);
      if (latest.current!==index) return;
      checking=true;
      let next=initial;
      const journal=operationJournal(initial);
      const ref=journal.load();
      if (pending) {
        if (pending.partition!==initial.coachPayPartition) throw new Error("Changed owner");
        journal.ensure(pending.ref);
      }
      let verified;
      if (ref) {
        const reply=await request<Receipt>(view,{action:"lookup",run:next.run,...ref});
        if (latest.current!==index) return;
        // The posting can commit between the first day read and this lookup.
        // Its sequence is local to the lesson, not the revision of the rule book.
        if (reply.saved!==null && ("sequence" in ref || reply.saved>initial.revision)) {
          next=await readDay(view,initial.day,initial.run);
          if (latest.current!==index) return;
          if (next.coachPayPartition!==initial.coachPayPartition) throw new Error("Changed owner");
        }
        verified=operationJournal(next).resolve(ref,reply,dismiss);
      }
      const people = roster.members.filter(m=>m.role==="coach");
      setTrainers(people);
      setData(next);
      setHistory(next.history);
      pick(next.day);
      if (verified?.dismiss) {
        say({...verified,error:true,reload:true});
      } else if (pending && verified) {
        setReconcile(undefined);
        say({text:"Данные обновлены. "+verified.text+" Сверьте историю с запросом. "+pending.detail,terms:pending.terms});
      } else if (verified) {
        say(verified);
      } else if (note) say({text:note});
    } catch (e) {
      if (latest.current!==index) return;
      if (e instanceof Denial && e.message==="denied") return denied();
      if (checking) {
        say({text:"Не удалось проверить запись. Проверьте соединение и доступ к хранилищу вкладки. Повторите загрузку.",
          error:true,reload:true,lookupError:true});
        return;
      }
      const reason = e instanceof Denial ? e.message : "";
      const issue = reason==="upgrade_required" ? "Этой копии клуба нужно обновление для работы с начислениями." :
        reason==="inconsistent" ? "Данные не сходятся. Проверьте бронь, оплату, тариф и правило начисления." :
        reason==="invalid" ? "Дата вне доступного периода. Выберите другой день." :
        reason==="limit" ? "Слишком много записей для расчёта за день." : "Не удалось получить данные. Повторите загрузку.";
      say({text:(saved ? note+" " : "")+issue,error:true,reload:reason!=="upgrade_required",
        today:data?.today ?? feedback?.today});
    } finally {
      if (latest.current===index) setBusy(false);
    }
  }

  useEffect(()=>{
    void load();
    return ()=>{++latest.current;};
  },[view]);

  useLayoutEffect(()=>{
    if (panel) {
      if (!dialog.current?.open) dialog.current?.showModal();
      const trigger=reviewTrigger.current;
      if (!review && trigger?.isConnected && !trigger.matches(":disabled")) {
        trigger.focus();
      } else {
        prompt.current?.focus();
      }
    }
  },[panel,review]);

  // Returning from a statement or retrying a failed day removes the triggering button.
  useLayoutEffect(()=>{
    if (busy && !data && day) progress.current?.focus();
  },[busy,data,day]);

  // WebKit can leave the page scrolled to the dialog opener on Escape,
  // even when the new message has focus. Reveal the whole notice and retry.
  useLayoutEffect(()=>{
    const notice = message.current;
    if (!feedback || busy || !notice) return;
    notice.focus({preventScroll:true});
    notice.scrollIntoView({block:"nearest",behavior:"instant"});
  },[feedback,busy]);

  useLayoutEffect(()=>{
    if (pageStart>=0) firstAdded.current?.focus();
  },[pageStart]);

  function open(next:Panel, trigger:HTMLButtonElement) {
    // A pointer click in WebKit need not focus the button that opened the dialog.
    opening.current = trigger;
    say(undefined);
    show(next);
    setHistory(data?.history ?? []);
    setCorrection("");
    setReason("rate_error");
    setLogs([]);
    setPageStart(-1);
    setMore(next.kind==="history" && (data?.history.at(-1)?.revision ?? 0)>1);
    if (next.kind==="lesson" && next.row.posted) void older(next);
  }

  async function older(which:Panel) {
    if (!data) return;
    const index=++latest.current;
    setBusy(true);
    say(undefined);
    try {
      if (which.kind==="lesson") {
        const response = await request<{run:string; journal:Log[]}>(view,{action:"journal",run:data.run,
          entry:which.row.id,before:logs.at(-1)?.sequence});
        if (latest.current!==index) return;
        if (response.run!==data.run || !which.row.posted) throw new Denial("stale");
        checkJournal(response.journal,which.row.posted,logs.at(-1));
        if (logs.length || feedback?.pageError) setPageStart(logs.length);
        setLogs(old=>[...old,...response.journal]);
        setMore(response.journal.at(-1)!.sequence>1);
      } else {
        const next = await readDay(view,data.day,data.run,history.at(-1)?.revision);
        if (latest.current!==index) return;
        if (next.revision!==data.revision) throw new Denial("stale");
        setPageStart(history.length);
        setHistory(old=>[...old,...next.history]);
        setMore((next.history.at(-1)?.revision ?? 0)>1);
      }
    } catch (e) {
      if (latest.current!==index) return;
      if (e instanceof Denial && e.message==="denied") return denied();
      if (e instanceof Denial) {
        close(false);
        say({text:"Данные изменились. Обновите день перед продолжением.",error:true,reload:true});
      } else {
        setMore(true);
        say({text:"Не удалось загрузить историю. Повторите запрос.",error:true,pageError:true});
      }
    } finally {
      if (latest.current===index) setBusy(false);
    }
  }

  function reviewChange(trigger:HTMLElement|null, action:string, fields:object, title:string, detail:string, terms?:Terms) {
    if (busy || !data) return;
    say(undefined);
    reviewTrigger.current=trigger;
    check({body:{action,key:crypto.randomUUID(),run:data.run,revision:data.revision,...fields},title,detail,terms});
  }

  async function confirm() {
    if (!review || !data || posting.current) return;
    const body = review.body;
    const ref=reference(body);
    let journal;
    try {
      journal=operationJournal(data);
      if (uncertain) journal.ensure(ref);
      else journal.stage(ref);
    } catch {
      say({error:true,text:"Запрос не отправлен. Проверьте хранилище вкладки и обновите день перед новой операцией."});
      return;
    }
    const index = ++latest.current;
    posting.current=true;
    setBusy(true);
    say(undefined);
    try {
      const response = await request<{run:string; saved:number}>(view,body);
      if (index!==latest.current) return;
      const expected = typeof body.sequence==="number" ? body.sequence+1 : body.revision+1;
      if (response.run!==body.run || response.saved!==expected) throw new Error();
      journal.clear(ref);
      const changedRule = typeof body.from==="string";
      const chosen = typeof body.from==="string" ? body.from : data.day;
      close(false);
      const ruleStatus = body.action==="stop" ? "Правило остановлено" : "Правило сохранено";
      const result = body.reason==="void" ? "Начисление аннулировано" :
        body.action==="correct" ? "Исправление сохранено" : "Начисление записано";
      await load(chosen,changedRule ? ruleStatus+". Редакция "+expected+"." :
        result+". Версия "+expected+".",true);
    } catch (e) {
      if (index!==latest.current) return;
      if (e instanceof Denial) {
        if (e.message==="denied") return denied();
        // A reset or conflict on a retry cannot disprove the first commit.
        if (uncertain) return reconcileReply(review,data.day);
        try { journal.clear(ref); }
        catch { return reconcileReply(review,data.day); }
        if (e.message==="invalid") {
          check(undefined);
          setUncertain(false);
          say({error:true,text:"Проверьте сумму, дату и назначение тренера."});
        } else {
          close(false);
          say({error:true,reload:true,text:"Данные изменились. Обновите день и проверьте текущее состояние."});
        }
      } else {
        setUncertain(true);
        say({error:true,text:"Ответ не получен. Проверьте запись в журнале без повторного сохранения."});
      }
    } finally {
      posting.current=false;
      if (index===latest.current) setBusy(false);
    }
  }

  const item = panel?.kind==="lesson" ? panel.row : undefined;
  function post(trigger:HTMLElement|null, row:Entry, action:string, title:string, amount:number) {
    if (!data) return;
    const before = row.posted ? "Было "+price(row.posted.amount)+". "+reasons[reason as keyof typeof reasons]+". " : "";
    reviewChange(trigger,action,{day:data.day,entry:row.id,version:row.version,sequence:row.posted?.sequence ?? 0,
      amount,...(action==="correct" ? {reason} : {})},title,
      name(row.coachId)+" · "+row.number+" · "+when(data.day)+" в "+row.start+". "+before+"Итог "+price(amount)+".");
  }

  const notice = feedback && <div tabIndex={-1} ref={message} role={feedback.error ? "alert" : "status"}
    className={feedback.error ? c.warning : c.success}>
    <p>{feedback.text}
      {feedback.reload && !data && day && <> День занятий — <time dateTime={day}>{when(day)}</time></>}
    </p>
    {reconcile && <p>{reconcile.detail}</p>}
    {reconcile?.terms && <TermsSummary terms={reconcile.terms}/>}
    {feedback.terms && <TermsSummary terms={feedback.terms}/>}
    {uncertain && review && data && <button className={c.primary} disabled={busy} onClick={()=>reconcileReply(review,data.day,true)}>
      Проверить запись</button>}
    {feedback.reload && <button disabled={busy} onClick={()=>void load(day || undefined,"Данные обновлены.")}>
      Повторить загрузку</button>}
    {feedback.dismiss && <button disabled={busy} onClick={()=>void load(day || undefined,undefined,false,feedback.dismiss)}>
      Завершить сверку</button>}
    {lost && <a href="/club/staff">В кабинет</a>}
  </div>;
  const active = data?.effective.filter(r=>r.terms) ?? [];
  const locked = busy || !!reconcile || !!feedback?.reload || day!==data?.day;
  function reconcileReply(change:Review, lessonDay:string, now=false) {
    if (!data) return;
    const target = typeof change.body.from==="string" ? change.body.from : lessonDay;
    const pending={day:target,detail:change.title+" · "+change.detail,terms:change.terms,
      ref:reference(change.body),partition:data.coachPayPartition};
    setReconcile(pending);
    pick(target);
    close(false);
    if (now) return void load(target,undefined,false,undefined,pending);
    say({text:"Результат сохранения неизвестен. Ниже показаны прежние данные. Нажмите «Повторить загрузку» и сверьте историю.",error:true,reload:true});
  }
  function dismiss() {
    if (busy) return;
    if (uncertain && review && data) reconcileReply(review,data.day);
    else if (review) check(undefined);
    else close();
  }
  if (statement && data) return <div className={c.club}>
    <a className={c.skip} href="#pay">К ведомости</a>
    <StaffHeader user={user}/>
    <main className={c.main+" "+s.pay} id="pay" tabIndex={-1} data-coach-pay="">
      <CoachStatement view={view} snapshot={data} trainers={trainers} name={name} denied={denied}
        back={()=>{
          // Another owner may have changed the amounts while the statement was open.
          setStatement(false);
          void load(data.day,"Данные обновлены.");
        }}/>
    </main>
  </div>;
  return <div className={c.club}>
    <a className={c.skip} href="#pay">К начислениям</a>
    <StaffHeader user={user}/>
    <main className={c.main+" "+s.pay} id="pay" tabIndex={-1} data-coach-pay="">
      <div className={s.title}>
        <div><h1>Начисления тренерам</h1><p className={s.note}>Время клуба · Новосибирск. Тестовые суммы без выплат.</p></div>
        {data && <div className={s.actions}>
          <label>День занятий<input type="date" disabled={busy || !!reconcile} min={plus(data.today,-365)} max={plus(data.today,365)}
            value={day} onChange={e=>pick(e.target.value)}/></label>
          <button disabled={busy || !!reconcile || !day || day<plus(data.today,-365) || day>plus(data.today,365)}
            onClick={()=>void load(day, "Показаны данные за "+when(day))}>
            {day===data.day ? "Обновить" : "Показать"}</button>
          <button disabled={locked} onClick={()=>{say(undefined);setStatement(true);}}>Ведомость за период</button>
        </div>}
      </div>
      {!panel && notice}
      {!data && !busy && !lost && !reconcile && feedback?.reload && !feedback.lookupError &&
        <AnotherDay failed={day} today={feedback.today}
          load={date=>void load(date,"Показаны данные за "+when(date))}/>}
      {data && !busy && !reconcile && data.day!==day && <p className={s.note} role="status">
        Открыт день {when(data.day)} Нажмите «Показать», чтобы перейти к выбранной дате.</p>}
      {busy && !panel && <p ref={progress} tabIndex={-1} role="status" className={c.progress}>
        <span>Обновляем начисления{!data && day ? <> за <time dateTime={day}>{when(day)}</time></> : "…"}</span>
      </p>}
      {data && <div className={s.grid} aria-busy={busy}>
        <section className={s.lessons} aria-labelledby="lessons">
          <div className={s.total}>
            <h2 id="lessons">{when(data.day)}</h2>
            <dl><div><dt>По правилам</dt><dd>{price(data.preview.total)}</dd></div>
              <div><dt>Подтверждено</dt><dd>{price(data.preview.recorded)}</dd></div></dl>
          </div>
          <div className={s.list}>
            <h2>Занятия</h2>
            {!data.preview.rows.length && <p className={s.note}>За этот день нет персональных занятий с тренером.</p>}
            {data.preview.rows.map(row=><article className={s.row} key={row.id}>
              <div>
                <h3>{name(row.coachId)}</h3>
                <p>{row.start} · Корт {row.court} · {row.number}</p>
                <p className={s.note}>{reasons[row.estimate.reason]} · Работа тренера {price(row.estimate.fee)}</p>
              </div>
              <div className={s.money}>
                <span>{row.posted?.reason==="void" ? "Аннулировано" : row.posted ? "Подтверждено" : "По правилу"}</span>
                <b>{amountLabel(row.posted?.amount ?? row.estimate.amount)}</b>
              </div>
              <button disabled={locked} aria-haspopup="dialog" aria-label={"Расчёт "+row.number}
                onClick={e=>open({kind:"lesson",row},e.currentTarget)}>Расчёт</button>
            </article>)}
          </div>
        </section>
        <section className={s.rules} aria-labelledby="rules">
          <div className={s.line}><h2 id="rules">Правила на день</h2>
            <button aria-haspopup="dialog" disabled={locked} onClick={e=>open({kind:"history"},e.currentTarget)}>История</button></div>
          {!active.length && <p className={s.note}>Правил пока нет. Задайте условия для клуба или одного тренера.</p>}
          {active.map(rule=><div key={rule.revision} className={s.rule}>
            <div className={s.line}><h3>{name(rule.coachId)}</h3>
              <button disabled={locked} onClick={e=>open({kind:"rule",current:rule},e.currentTarget)}
                aria-label={"Изменить правило · "+name(rule.coachId)} aria-haspopup="dialog">Изменить</button></div>
            <p className={s.note}>С {when(rule.from)} · Редакция {rule.revision}</p>
            <TermsSummary terms={rule.terms!}/>
          </div>)}
          <button disabled={locked} aria-haspopup="dialog" className={c.primary}
            onClick={e=>open({kind:"rule"},e.currentTarget)}>Добавить правило</button>
          <p className={s.note}>Для тренера с личными условиями действует его правило. Для остальных — общее.</p>
        </section>
      </div>}
      {panel && data && <dialog ref={dialog} aria-labelledby="panel-title" className={s.dialog}
        onCancel={event=>{
          event.preventDefault();
          dismiss();
        }}>
        <div className={s.line}>
          <h2 ref={prompt} tabIndex={-1} id="panel-title">{review ? "Проверьте данные" :
            panel.kind==="rule" ? "Правило начислений" : item ? "Расчёт "+item.number : "История правил"}</h2>
          <button disabled={busy} onClick={dismiss}>{review && !uncertain ? "Назад" : "Закрыть"}</button>
        </div>
        {!feedback?.pageError && notice}
        {busy && <p role="status" className={c.progress}>{review ? "Сохраняем…" : "Загружаем историю…"}</p>}
        {review && <div className={s.review}>
          <p>{review.detail}</p>
          {review.terms && <TermsSummary terms={review.terms}/>}
          <p className={s.note}>{uncertain ? "При повторе отправим те же данные с прежним ключом." :
            "Сохраним новую запись в истории."} Деньги не перечисляются.</p>
          <button className={uncertain ? undefined : review.body.action==="stop" || review.body.reason==="void" ? c.danger : c.primary}
            disabled={busy} onClick={()=>void confirm()}>{uncertain ? "Повторить тот же запрос" : review.title}</button>
        </div>}
        <div hidden={!!review}>
          {panel.kind==="rule" && <RuleForm day={data.day} today={data.today} trainers={trainers} current={panel.current}
            busy={busy} review={reviewChange} name={name}/>}
          {panel.kind==="history" && <>
            {!history.length && <p>Пока нет изменений.</p>}
            {history.map((rule,index)=><article className={s.rule} key={rule.revision}
              ref={index===pageStart ? firstAdded : undefined} tabIndex={-1}>
              <h3>{name(rule.coachId)} · с {when(rule.from)}</h3>
              {rule.terms ? <TermsSummary terms={rule.terms}/> : <p>Правило остановлено</p>}
              <p className={s.note}>Редакция {rule.revision} · {rule.author} · {stamp(rule.at)}</p>
            </article>)}
          </>}
          {item && <div className={s.details}>
            <h3>{name(item.coachId)}</h3>
            <p>{when(data.day)} · {item.start} · Корт {item.court}</p>
            <p>{Object.hasOwn(paymentLabels,item.payment) ? paymentLabels[item.payment] : "Статус оплаты неизвестен"} · {
              item.status==="attended" ? "Посещение отмечено" : item.status==="cancelled" ? "Занятие отменено" : "Запись подтверждена"}</p>
            <p>Работа тренера {price(item.estimate.fee)} · Тариф № {item.tariffRevision}</p>
            <p>{reasons[item.estimate.reason]} · По правилу {amountLabel(item.estimate.amount)}</p>
            {item.estimate.ruleRevision && <p className={s.note}>Редакция правила {item.estimate.ruleRevision}</p>}
            {item.canRecord && item.estimate.amount!==null && <button disabled={busy} className={c.primary}
              onClick={e=>post(e.currentTarget,item,"record","Подтвердить начисление",item.estimate.amount!)}>
              Начислить {price(item.estimate.amount)}</button>}
            {!item.posted && !item.canRecord && item.estimate.amount!==null &&
              <p className={s.note}>Подтверждение станет доступно после окончания занятия.</p>}
            {item.noShowAmount!==null && <button disabled={busy}
              onClick={e=>post(e.currentTarget,item,"record_no_show","Подтвердить неявку и начисление",item.noShowAmount!)}>
              Неявка · {price(item.noShowAmount)}</button>}
            {item.posted && logs.length>0 && <>
              <h3>{item.posted.reason==="void" ? "Аннулировано" : "Подтверждено"} {price(item.posted.amount)}</h3>
              <form className={s.edit} onSubmit={e=>{
                e.preventDefault();
                const value=reason==="void" ? 0 : minor(correction);
                if (value==null || value>100000000 || value===item.posted!.amount) {
                  say({text:value===item.posted!.amount ? "Сумма не изменилась." :
                    "Укажите новую сумму от 0 до 1 000 000 ₽ с точностью до копейки.",error:true});
                  return;
                }
                post((e.nativeEvent as SubmitEvent).submitter,item,"correct","Сохранить исправление",value);
              }}>
                <label>Причина исправления<select value={reason} onChange={e=>setReason(e.target.value)} disabled={busy}>
                  <option value="rate_error">Исправление суммы</option>
                  <option value="attendance_error">Исправление посещения</option>
                  <option value="void">Аннулирование</option>
                </select></label>
                {reason!=="void" && <label>Новая сумма, ₽<input required inputMode="decimal" value={correction}
                  disabled={busy} onChange={e=>setCorrection(e.target.value)}/></label>}
                <button disabled={busy || reason==="void" && item.posted.amount===0}>Проверить исправление</button>
              </form>
              <h3>Журнал начислений</h3>
              {logs.map((log,index)=><article className={s.rule} key={log.sequence}
                ref={index===pageStart ? firstAdded : undefined} tabIndex={-1}>
                <strong>{reasons[log.reason]} · {price(log.amount)}</strong>
                <p>Изменение {log.delta>0 ? "+" : ""}{price(log.delta)}</p>
                <p className={s.note}>{log.author} · {stamp(log.at)} · Версия {log.sequence}</p>
                <p>Работа тренера {price(log.fee)} · Цена из версии брони {log.quoteVersion}</p>
                <p className={s.note}>{log.personalCoach===null ? "Клуб" : "Тренер"} · Правило № {log.ruleRevision} с {when(log.from)}</p>
                <TermsSummary terms={log.terms}/>
              </article>)}
            </>}
          </div>}
          {feedback?.pageError && notice}
          {more && <button disabled={busy} onClick={()=>void older(panel)}>{feedback?.pageError ? "Повторить загрузку" : "Показать ещё"}</button>}
        </div>
      </dialog>}
    </main>
  </div>;
}
