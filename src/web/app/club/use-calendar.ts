import { useEffect, useEffectEvent, useRef, useState } from "react";
import { useAccessChange } from "./access-change";
import { available } from "./coach-options";
import { occupiedRecord } from "./occupied-record";
import { checkedDeskRead, type CalendarReceipt } from "./desk-read";
import { transferComparison, type TransferComparison } from "./transfer-comparison";
import { useStaff } from "./staff/access";
import { staffView, requestClub } from "./contract";
import { adminPending, clientPending, type StorageProblem } from "./admin-pending";
import { comparisonPrice, draftPrice, readDraftPrice, type Draft } from "./draft-price";
import type { Actor, Booking, Calendar, Command, Pending, Slot } from "./contract";

export type { Draft } from "./draft-price";

export const roles = {
  player: "Игрок · Саша", guest: "Игрок · Женя", admin: "Администратор", coach: "Тренер",
};
export const actions = {
  book: "Забронировать корт", move: "Подтвердить перенос", cancel: "Отменить бронь",
  repair: "Закрыть на ремонт", attend: "Отметить посещение", pay: "Подтвердить тестовую оплату",
};
const outcomes = {
  book: "Бронь подтверждена", move: "Бронь перенесена", cancel: "Запись отменена",
  repair: "Корт закрыт на ремонт", attend: "Посещение отмечено", pay: "Тестовая оплата прошла",
};
const problems = {
  busy: "Это время уже заняли. Выберите другой корт или время.",
  stale: "Данные изменились. Проверьте расписание и сумму перед подтверждением.",
  invalid: "Не удалось выполнить действие. Проверьте время, стоимость и состояние записи.",
  denied: "Доступ ограничен. Откройте «Вход» и подтвердите профиль или смените роль.",
  reset: "Тестовый клуб перезапущен. Предыдущий запрос не перенесён. Выберите время заново.",
};

export const initial: Draft = { coach: false, repair: false, customer: "player" };
type Notice = {
  text: string;
  readFailed?: boolean;
  storage?: StorageProblem;
  error?: boolean;
  id?: string;
  shifted?: boolean;
  slotConflict?: boolean;
  transfer?: TransferComparison;
  lostLesson?: { date: string; start: string };
  previousPrice?: number;
  previousCourtPrice?: number;
  receipt?: CalendarReceipt;
  rechecked?: boolean;
};

export const amount = (slot: Slot, draft: Draft) => draft.coach ? slot.coachedPrice : slot.price;

function chosenSlot(calendar: Calendar, draft: Draft) {
  if (!draft.start) return;
  return calendar.slots.find(s => s.date === draft.date && s.start === draft.start && s.court === draft.court);
}

function selectable(calendar: Calendar, draft: Draft, slot: Slot) {
  const moving = draft.move && calendar.bookings.find(b => b.id === draft.move?.id);
  return available(slot, draft, moving);
}

export function selected(calendar: Calendar, draft: Draft) {
  const slot = chosenSlot(calendar, draft);
  return slot && selectable(calendar, draft, slot) ? slot : undefined;
}

// Retain the hour only as a search filter, never as the new draft or a retry command.
function lostLesson(draft: Draft) {
  if (draft.coach && draft.date && draft.start) return { date: draft.date, start: draft.start };
}

// A busy response may refer to a coach. The club clock and roster come from the same read.
function slotProblem(calendar: Calendar, draft: Draft) {
  if (draft.date && !calendar.days.includes(draft.date))
    return "Выбранный день больше не входит в расписание. Выберите время заново.";
  const slot = chosenSlot(calendar, draft);
  if (!slot) return "Этот час больше не входит в расписание. Выберите другое время.";
  if (slot.elapsed) return "Это время уже прошло. Выберите другой час.";
  if (slot.available && draft.coach && !selectable(calendar, draft, slot))
    return "В этот час тренер недоступен. Измените выбор тренера или времени.";
  return problems.busy;
}

// A stale command can refer to a different choice after a receipt lookup.
function matchesChoice(command: Command, draft: Draft) {
  return !draft.repair && command.action === (draft.move ? "move" : "book") &&
    command.id === draft.move?.id && command.version === draft.move?.version &&
    command.date === draft.date && command.start === draft.start && command.court === draft.court &&
    command.coach === draft.coach && command.coachId === draft.coachId &&
    (command.customer == null || command.customer === draft.customer);
}

function changedPrice(slot: Slot | undefined, draft: Draft, baseline?: Draft["priceAtChoice"], command?: Command) {
  if (!slot || draft.repair || (command && !matchesChoice(command, draft))) return;
  const before = command ? command.price : baseline?.total;
  if (before == null || !Number.isSafeInteger(before) || before < 0) return;
  const sameTotal = before === amount(slot, draft);
  const court = command ? command.expectedCourtPrice : baseline?.court;
  // An older command may have no split. Never infer it from the current tariff.
  const knownCourt = draft.coach && court != null && Number.isSafeInteger(court) && court > 0 && court <= before;
  if (sameTotal && (!knownCourt || court === slot.price)) return;
  return {
    text: sameTotal ? "Изменились цена корта и доплата за тренера." : "Цена изменилась.",
    previousPrice: before,
    previousCourtPrice: knownCourt ? court : undefined,
  };
}

// Вкладки независимы. В хранилище только выбор и неподтверждённая команда
// синтетического клуба. Результат и права каждый раз приходят с сервера.
const prefix = () => "migo.local-club.v1." + (staffView() ?? "");
function read(name: string) {
  try { return JSON.parse(sessionStorage.getItem(prefix() + name) ?? "null"); }
  catch { return null; }
}

function save(name: string, value: unknown) {
  try {
    if (value) sessionStorage.setItem(prefix() + name, JSON.stringify(value));
    else sessionStorage.removeItem(prefix() + name);
    return true;
  } catch { return false; }
}

// The public view of a staff-enabled club only offers the two demo players.
export function publicCalendarRole() {
  return read("role") === "guest" ? "guest" : "player";
}

export function rememberCalendarRole(actor: Actor) {
  return save("role", actor);
}

// Only request browser protection while this tab is the sole copy of a pending write.
export function usePendingNavigation(unsafe: boolean) {
  useEffect(() => {
    if (!unsafe) return;
    const warn = (event: BeforeUnloadEvent) => {
      event.preventDefault();
      event.returnValue = true;
    };
    window.addEventListener("beforeunload", warn);
    return () => window.removeEventListener("beforeunload", warn);
  }, [unsafe]);
}

// Personal drafts are only opened after the API identifies the client. A public
// role choice (including a draft from an older browser build) has no such proof.
function draftKey(actor: Actor, partition?: string | null) {
  return partition && (actor === "player" || actor === "guest") ? "client." + partition + "." + actor : actor;
}

function restore(actor: Actor, partition?: string | null): Draft {
  const d = read(draftKey(actor, partition));
  if (!d) return initial;
  if (actor === "coach") {
    // Restore only the day of this staff view. Lessons come from a fresh read.
    return staffView() && typeof d.date === "string" && /^\d{4}-\d\d-\d\d$/.test(d.date)
      ? { ...initial, date: d.date } : initial;
  }
  const move = typeof d.move?.id === "string" && Number.isInteger(d.move.version)
    ? { id: d.move.id, version: d.move.version } : undefined;
  const repair = actor === "admin" && !move && d.repair === true;
  const choice: Draft = {
    date: typeof d.date === "string" ? d.date : undefined,
    court: Number.isInteger(d.court) ? d.court : undefined,
    start: typeof d.start === "string" ? d.start : undefined,
    customer: actor === "admin" && d.customer === "guest" ? "guest" : "player",
    coach: !repair && d.coach === true, move, repair,
    coachId: !repair && d.coach && Number.isInteger(d.coachId) ? d.coachId : undefined,
  };
  return { ...choice, priceAtChoice: readDraftPrice(d.priceAtChoice, actor, choice) };
}

// A price conflict alone does not mean another employee changed the booking.
function changedBooking(role: Actor, calendar: Calendar | undefined, previous?: Draft["move"]) {
  if (role !== "admin" || !calendar || !previous?.id || previous.version == null) return;
  const matches = calendar.bookings.filter(b => b.id === previous.id);
  if (matches.length === 1 && matches[0].version > previous.version) return matches[0];
}

function reconcile(calendar: Calendar, draft: Draft) {
  const date = draft.date && calendar.days.includes(draft.date) ? draft.date :
    calendar.slots.find(slot => available(slot, draft))?.date ?? calendar.days[0];
  if (!draft.move && !draft.repair && calendar.players?.length && !calendar.players.includes(draft.customer)) {
    return { draft: { ...draft, date, customer: calendar.players[0], start: undefined, coach: false, coachId: undefined },
      warning: "Игрок больше недоступен. Проверьте профиль и выберите время заново." };
  }
  const move = draft.move;
  if (move && !calendar.bookings.some(b => b.id === move.id && b.version === move.version && b.canChange)) {
    return { draft: { ...initial, date }, warning: "Исходная запись изменилась. Выберите её заново для переноса." };
  }
  if (draft.coach && (calendar.coachAvailable === false || (calendar.coaches
    ? !calendar.coaches.some(t => t.enabled && t.id === draft.coachId) : draft.coachId != null))) {
    return { draft: { ...draft, date, coach: false, coachId: undefined, start: undefined },
      warning: "Тренер больше недоступен. Выберите время заново." };
  }
  if (draft.start && !selected(calendar, draft)) {
    return { draft: { ...draft, date, start: undefined }, warning: slotProblem(calendar, draft), slotConflict: true };
  }
  return { draft: { ...draft, date } };
}

type Operation = { request: Pending; clientPartition?: string };

function legacyRequest(role: Actor): Pending | undefined {
  const previous = read(role + ".pending");
  // Older builds stored a bare command. It has no valid run and can only be checked.
  const command = previous?.command ?? previous;
  return command && typeof command.key === "string" && Object.hasOwn(actions, command.action)
    ? { command, run: previous?.run ?? "00000000-0000-0000-0000-000000000000" } : undefined;
}

// A receipt can grow above the focused control after a read has finished.
function revealFocus(node: HTMLElement) {
  const { top, bottom, height } = node.getBoundingClientRect();
  if (top < 12 || bottom > window.innerHeight - 12) {
    node.scrollIntoView({ block: height + 24 > window.innerHeight ? "start" : "center", behavior: "instant" });
  }
}

export function useCalendar(closeReview: () => void, reviewing: boolean) {
  const staff = useStaff();
  const adminStore = staff?.actor === "admin" ? adminPending(staff.calendarPartition, staff.view) : undefined;
  const [actor, setActor] = useState<Actor>("player");
  const [calendar, setCalendar] = useState<Calendar & { run?: string }>();
  const [draft, setDraft] = useState<Draft>(initial);
  const [pending, setPending] = useState<Operation>();
  const [checking, setChecking] = useState(false);
  const [missing, setMissing] = useState<false | "retry" | "previous">(false);
  const session = useRef<string | undefined>(undefined);
  const [busy, setBusy] = useState(true);
  const [notice, setNotice] = useState<Notice>();
  const [volatile, setVolatile] = useState(false);
  const [connection, setConnection] = useState<"online" | "offline" | "reconnected">("online");
  const disconnects = useRef(0);
  const seq = useRef(0);
  const writing = useRef(false);
  const returning = useRef(false);
  const feedback = useRef<HTMLDivElement>(null);
  const restoreFocus = useRef<HTMLElement | null>(null);

  // An existing warning or pending request already offers its own recovery action.
  useEffect(() => {
    if (connection === "reconnected" && document.activeElement === document.body) feedback.current?.focus();
  }, [connection]);

  // React may commit the response after the next animation frame. Wait for the actual status node.
  useEffect(() => {
    if (busy) return;
    const node = feedback.current;
    if (returning.current) {
      returning.current = false;
      const before = restoreFocus.current;
      // An automatic read should not steal focus from an edit or a new destination.
      const active = document.activeElement;
      if (active !== document.body && active !== before) {
        if (active instanceof HTMLElement && active.matches(":focus-visible")) revealFocus(active);
        restoreFocus.current = null;
        return;
      }
      if (!notice?.error && (!before || (before.isConnected && !before.matches(":disabled")))) {
        before?.focus({ preventScroll: true });
        if (before?.matches(":focus-visible")) revealFocus(before);
        restoreFocus.current = null;
        return;
      }
    }
    if (node) {
      // WebKit can leave the outline above the viewport after the confirmation dialog closes.
      node.focus({ preventScroll: true });
      revealFocus(node);
    } else if (document.activeElement === document.body && restoreFocus.current) {
      if (restoreFocus.current.isConnected) restoreFocus.current.focus();
      // The retry button disappears on success. Resume on the selected shift or date.
      else if (actor === "coach") {
        document.querySelector<HTMLElement>('[data-club-calendar] button[aria-pressed="true"]')?.focus();
      } else {
        document.querySelector<HTMLElement>('[data-club-calendar] input[name="date"]:checked')?.focus();
      }
    }
    restoreFocus.current = null;
  }, [busy, notice, pending, actor]);

  function saveDraft(next: Draft, role: Actor, partition: Calendar["clientPartition"], priceAtChoice?: Draft["priceAtChoice"]) {
    const saved = { ...next, priceAtChoice };
    setDraft(saved);
    if (!save(draftKey(role, partition), role === "coach" ? { date: next.date } : saved)) setVolatile(true);
  }

  function change(next: Draft) {
    const slot = calendar && selected(calendar, next);
    saveDraft(next, actor, calendar?.clientPartition, draftPrice(actor, next, calendar?.run, slot));
    // Keep comparisons while navigating to the record, until the next concrete choice.
    setNotice(current => current?.shifted || current?.previousPrice != null ||
      (calendar?.clientPartition && current?.receipt && !current.error && (next.start || next.move)) ||
      (current?.transfer && (next.move || next.start || next.repair)) ||
      (current?.slotConflict && (next.start || next.date !== draft.date || next.coach !== draft.coach ||
        next.coachId !== draft.coachId)) ? undefined : current);
  }

  function finishRequest() {
    writing.current = false;
    setBusy(false);
  }

  function invalidateCalendar() {
    seq.current++;
    finishRequest();
    session.current = undefined;
    setMissing(false);
    setCalendar(undefined);
  }

  function storageIssue(problem: StorageProblem, beforeSend = false) {
    invalidateCalendar();
    setPending(undefined);
    const text = problem === "damaged"
      ? "Не удалось прочитать сохранённую заявку. Сверьте записи с клубом перед новой отправкой."
      : problem === "changed" ? "Сохранённая заявка изменилась. Проверьте её состояние."
      : "Хранилище вкладки недоступно. Разрешите сохранение данных и повторите проверку.";
    setNotice({ error: true, storage: problem, text: (beforeSend ? "Новый запрос не отправлен. " : "") + text });
  }

  async function run(role: Actor, choice: Draft, operation?: Operation,
    mode: "send" | "retry" | "check" | "finish" | "recheck" | "return" = "send", observedRun?: string): Promise<void> {
    if (writing.current) return;
    if (staff && staffView() !== staff.view) return;
    const attempt = operation?.request;
    const client = role === "player" || role === "guest";
    const currentProfile = client && role === actor && session.current ? calendar?.clientPartition : undefined;
    const partition = attempt ? operation?.clientPartition : currentProfile ?? undefined;
    const receipt = (mode === "recheck" || mode === "return") && (role === "admin" || currentProfile) && !attempt
      ? notice?.receipt : undefined;
    if (mode === "recheck" && (!receipt?.canRecheck || pending || busy)) return;
    const stored = partition && client ? clientPending(partition, role) : adminStore;
    const lookup = mode === "check" || mode === "finish";
    const finishRun = mode === "finish" ? session.current : undefined;
    const generation = disconnects.current;
    const token = ++seq.current;
    const active = () => token === seq.current && (!staff || staffView() === staff.view);
    const command = attempt?.command;
    returning.current = mode === "return";
    restoreFocus.current = document.activeElement instanceof HTMLElement && document.activeElement !== document.body
      ? document.activeElement : null;
    const key = role + ".pending";
    setChecking(lookup || !!receipt);
    setMissing(false);
    if (attempt && stored) {
      const problem = lookup ? stored.verify(attempt, false) : stored.stage(attempt, mode === "retry");
      if (problem) return storageIssue(problem, mode === "send");
    }
    if (attempt && !lookup) {
      writing.current = true;
      if (!stored && !save(key, attempt)) setVolatile(true);
      setPending(operation);
    }
    setBusy(true);
    setNotice(undefined);
    // A personal client calendar was just read before opening its private tab slot.
    // An observed run may replace the old one for lookup only, never on a write.
    const recovered = partition && lookup && attempt && observedRun && observedRun !== attempt.run
      ? { run: observedRun, command: attempt.command } : undefined;
    let restarted = !!recovered;
    try {
      // Another tab can sign in while the dialog is open, even without a BroadcastChannel event.
      const profile = client && attempt ? partition ?? null : partition;
      let reply = await requestClub(role, recovered ?? attempt, lookup, profile);
      if (!active()) return;
      if ((!attempt && currentProfile && reply.error === "denied") ||
          (client && attempt && !partition && reply.calendar?.clientPartition)) {
        invalidateCalendar();
        setPending(undefined);
        setDraft(initial);
        setNotice({ error: true, text: "Профиль изменился или сеанс завершён. Проверьте профиль в разделе «Вход» и обновите расписание." });
        return;
      }
      if (!attempt && currentProfile && !reply.calendar) throw new Error("unverified client calendar");
      if (!attempt && client && reply.calendar) {
        // Resolve the current client before choosing between a public and a personal
        // request. Both may be present in one tab, even for the same role.
        const clientPartition = reply.calendar.clientPartition ?? undefined;
        if (!session.current || role !== actor || clientPartition !== (calendar?.clientPartition ?? undefined)) {
          choice = restore(role, clientPartition);
        }
        const request = clientPartition ? clientPending(clientPartition, role).load() : legacyRequest(role);
        if (typeof request === "string") return storageIssue(request);
        if (request) {
          // A tab return never starts a receipt lookup or resubmits a stored command.
          if (mode === "return") return storageIssue("changed");
          const saved = { request, clientPartition };
          setPending(saved);
          setCalendar(undefined);
          session.current = undefined;
          return run(role, choice, saved, "check", reply.run);
        }
      }
      // D2 receipts survive a process restart. Only a read may cross that boundary.
      // Leave the original run on the saved command, even when the read finds nothing.
      if (stored && attempt && reply.error === "reset" && reply.run) {
        if (restarted) throw new Error("club restarted during receipt lookup");
        const problem = stored.verify(attempt, false);
        if (problem) return storageIssue(problem);
        restarted = true;
        setChecking(true);
        reply = await requestClub(role, { run: reply.run, command: attempt.command }, true, profile);
        if (!active()) return;
        if (reply.error === "reset") throw new Error("club restarted during receipt lookup");
      }
      const { calendar: updated, error, result, receiptPrice, run: current, unresolved } = reply;
      const absent = (lookup || restarted) && !error && result === null;
      const finished = absent && restarted && !!finishRun && current === finishRun;
      if (attempt && stored) {
        const complete = !unresolved && (!absent || finished);
        const problem = stored.verify(attempt, complete);
        if (problem) return storageIssue(problem);
      }
      const previous = role === actor && current === session.current &&
        (!client || updated?.clientPartition === calendar?.clientPartition) ? calendar : undefined;
      const verified = (role === "admin" || currentProfile) && previous && updated && !attempt
        ? checkedDeskRead(previous.bookings, updated.bookings, receipt) : undefined;
      if (unresolved) {
        setCalendar(undefined);
        session.current = undefined;
        const denied = partition
          ? "Для сверки откройте «Вход» и подтвердите тот же профиль по коду. Затем вернитесь к расписанию в этой вкладке."
          : client ? "Доступ ограничен. Заявка создана без входа. Для сверки вернитесь к той же тестовой роли без входа по коду."
          : "Доступ ограничен. После восстановления доступа проверьте результат исходного запроса.";
        setNotice({ error: true, text: error === "denied" ? denied
          : "Статус запроса не подтверждён. Проверьте результат без повторной отправки." });
        return;
      }
      if (error === "denied") setCalendar(undefined);
      else if (updated) {
        // A response already in flight at disconnect cannot clear the need for a fresh read.
        if (generation === disconnects.current && navigator.onLine) setConnection("online");
        session.current = current;
        setCalendar({ ...updated, run: current });
      }
      if (absent && updated) {
        if (restarted) {
          const date = command?.date ?? updated.bookings.find(b => b.id === command?.id)?.date;
          saveDraft(reconcile(updated, { ...initial, date }).draft, role, updated.clientPartition);
          if (finished) setPending(undefined);
          else setMissing("previous");
          setNotice({ error: true, text: finished
            ? "Сверка завершена. Квитанция не найдена. Запрос не повторялся."
            : "После перезапуска квитанция не найдена. Сверьте расписание. Завершение сверки уберёт заявку из вкладки без повторной отправки." });
        } else {
          setMissing("retry");
          saveDraft(reconcile(updated, choice).draft, role, updated.clientPartition);
        }
        return;
      }
      if (command) {
        if (!stored && !save(key, null)) setVolatile(true);
        setPending(undefined);
      }
      let next = choice;
      if (command && result) {
        const row = updated?.bookings.find(b => b.id === result.id);
        const outcome = !row ? "Запрос выполнен" : row.version !== result.version ? "Запрос уже обработан" :
          command.action === "cancel" && row.payment === "review" ? "Запись отменена. Возврат на проверке" :
          command.action === "cancel" && row.payment === "requested" ?
            "Запись отменена. Возврат запрошен. Обновите расписание через несколько секунд" :
          command.action === "cancel" && row.payment === "refunded" ? "Запись отменена. Тестовая сумма возвращена" :
          outcomes[command.action];
        const prefix = restarted ? "После перезапуска найдена квитанция. " : "";
        setNotice({ text: prefix + outcome + " · № " + result.number, id: result.id,
          receipt: { id: result.id, number: result.number, version: result.version, price: receiptPrice,
            canRecheck: (role === "admin" || !!partition) && !!row && (command.action === "book" || command.action === "move") } });
        if (command.date) next = { ...initial, date: command.date };
      } else if (receipt && !error) {
        setNotice(verified ? { text: "Сверка с квитанцией · №\u00a0" + receipt.number, id: verified.id, receipt, rechecked: true }
          : { error: true, text: previous ? "Запись недоступна в текущем расписании."
            : "Тестовый клуб перезапущен. Найдите запись заново." });
      } else if (error) {
        const row = error === "stale" ? changedBooking(role, updated, command) : undefined;
        const conflict = row && (
          row.status === "cancelled" ? "Эту запись уже отменили." :
          row.status === "attended" ? "Посещение уже отмечено." :
          command?.action === "move" ? "Перенос не выполнен." :
          command?.action === "cancel" ? "Отмена не выполнена." :
          command?.action === "attend" ? "Посещение не отмечено." : undefined
        );
        const occupied = error === "busy" ? occupiedRecord(role, updated, command) : undefined;
        const text = error === "busy" && updated && command && matchesChoice(command, choice)
          ? slotProblem(updated, choice) : problems[error];
        setNotice(row && conflict ? { text: "Данные изменились. " + conflict, error: true, id: row.id,
          transfer: mode === "send" ? transferComparison(previous, attempt, row) : undefined }
          : { text, ...occupied, error: true, slotConflict: error === "busy",
            lostLesson: error === "busy" ? lostLesson(choice) : undefined });
        if (error === "busy") next = { ...choice, start: undefined };
        if (error === "reset") next = initial;
      }
      if (updated) {
        if (!command && next.priceAtChoice && next.priceAtChoice.run !== current) {
          next = initial;
          setNotice({ text: "Тестовый клуб перезапущен. Выберите время заново.", error: true });
        }
        const shifted = role === "coach" && next.date && !updated.days.includes(next.date);
        if (shifted || (!next.date && (role === "admin" || role === "coach"))) {
          next = { ...next, date: updated.days[0] };
        }
        const { draft: checked, warning, slotConflict } = reconcile(updated, next);
        const slot = selected(updated, checked);
        const baseline = !command && !warning
          ? comparisonPrice(role, checked, current, slot, previous && selected(previous, checked)) : undefined;
        saveDraft(checked, role, updated.clientPartition, baseline ?? draftPrice(role, checked, current, slot));
        // The server can reject a price before checking occupancy. If the refreshed
        // calendar also lost this exact slot, the next action is to choose a new one.
        const lostSlot = error === "stale" && slotConflict && command && matchesChoice(command, next);
        if (warning && !result && (!error || lostSlot)) {
          const id = !checked.move ? changedBooking(role, updated, next.move)?.id : undefined;
          setNotice({ text: warning, error: true, id, slotConflict,
            lostLesson: slotConflict ? lostLesson(next) : undefined });
        } else if (shifted && !result && !error) {
          setNotice({ text: "Выбранный день больше не входит в расписание.", shifted: true });
        } else if (!warning && role !== "coach" &&
            (error === "stale" || (!command && !error && baseline))) {
          const difference = changedPrice(slot, checked, baseline, command);
          if (difference) {
            const outcome = !command ? "" : command.action === "move" ? " Перенос не выполнен." : " Бронь не создана.";
            setNotice({ ...difference, error: true, text: difference.text + outcome });
          }
        }
      }
    } catch {
      if (!active()) return;
      if (restarted) {
        setCalendar(undefined);
        session.current = undefined;
        setNotice({ error: true, text: "Не удалось сверить квитанцию после перезапуска. Заявка сохранена. Проверьте результат ещё раз." });
      } else if (receipt) {
        setNotice({ text: "Не удалось сверить запись. Сохранённое расписание не обновлено.", error: true, receipt,
          readFailed: !!currentProfile });
      } else if (!command) {
        setNotice({ text: "Не удалось обновить расписание. Проверьте соединение и повторите запрос.", error: true,
          readFailed: !!currentProfile });
      }
    } finally {
      if (token === seq.current) finishRequest();
    }
  }

  useAccessChange(kind => {
    if (kind === "access" && actor !== "player" && actor !== "guest") return;
    invalidateCalendar();
    setNotice({ error: true, text: kind === "directory" ?
      "Состав клуба изменился. Обновите расписание." : "Условия входа изменились. Проверьте профиль и обновите расписание." });
  });

  function switchRole(role: Actor) {
    if (writing.current || !Object.hasOwn(roles, role)) return;
    setActor(role);
    rememberCalendarRole(role);
    setCalendar(undefined);
    session.current = undefined;
    const client = role === "player" || role === "guest";
    const request = client ? undefined : adminStore ? adminStore.load() : legacyRequest(role);
    if (typeof request === "string") return storageIssue(request);
    const saved = request ? { request } : undefined;
    setPending(saved);
    const choice = client ? initial : restore(role);
    setDraft(choice);
    void run(role, choice, saved, saved ? "check" : "send");
  }

  const restoreRole = useEffectEvent(() => {
    const saved = staff === null ? publicCalendarRole() : staff?.actor ?? read("role");
    switchRole(typeof saved === "string" && Object.hasOwn(roles, saved) ? saved as Actor : "player");
  });
  const onReturn = useEffectEvent(() => {
    // The public role picker is not evidence of a signed client session.
    const desk = staff?.actor === "admin" && actor === "admin";
    const personal = !staff && (actor === "player" || actor === "guest") && calendar?.clientPartition;
    if ((!desk && !personal) || !calendar || !session.current ||
        busy || pending || reviewing || returning.current || connection !== "online" || !navigator.onLine ||
        (notice && (notice.error || !notice.receipt?.canRecheck))) return;
    void run(actor, draft, undefined, "return");
  });
  const updateConnection = useEffectEvent(() => {
    if (navigator.onLine) {
      setConnection(current => current === "offline" ? "reconnected" : current);
    } else {
      disconnects.current++;
      closeReview();
      setConnection("offline");
    }
  });

  useEffect(() => {
    restoreRole();
    const network = () => updateConnection();
    let hidden = document.hidden;
    const visibility = () => {
      const resumed = hidden && !document.hidden;
      hidden = document.hidden;
      if (resumed) onReturn();
    };
    network();
    document.addEventListener("visibilitychange", visibility);
    window.addEventListener("offline", network);
    window.addEventListener("online", network);
    return () => {
      seq.current++;
      document.removeEventListener("visibilitychange", visibility);
      window.removeEventListener("offline", network);
      window.removeEventListener("online", network);
    };
  }, []);

  return {
    actor, calendar, draft, change, pending: pending?.request, checking, missing, busy, volatile, feedback, notice, switchRole,
    offline: connection === "offline", needsRefresh: connection === "reconnected" || !!notice?.readFailed,
    refresh: () => run(actor, draft),
    recheck: () => run(actor, draft, undefined, "recheck"),
    restorePending: () => switchRole(actor),
    checkPending: () => pending && run(actor, draft, pending, "check"),
    finishCheck: () => pending && missing === "previous" && run(actor, draft, pending, "finish"),
    retry: () => pending && missing === "retry" && run(actor, draft, pending, "retry"),
    submit: (command: Command) => {
      if (session.current && connection === "online" && navigator.onLine)
        return run(actor, draft, { request: { command, run: session.current },
          clientPartition: calendar?.clientPartition ?? undefined });
    },
  };
}
