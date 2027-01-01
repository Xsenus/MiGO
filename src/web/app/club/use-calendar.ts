import { useEffect, useEffectEvent, useRef, useState } from "react";
import { useAccessChange } from "./access-change";
import { useStaff } from "./staff/access";
import { staffView, requestClub } from "./contract";
import { adminPending, type StorageProblem } from "./admin-pending";
import { draftPrice, readDraftPrice, type Draft } from "./draft-price";
import type { Actor, Booking, Calendar, Command, Pending, ReceiptPrice, Slot } from "./contract";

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
  storage?: StorageProblem;
  error?: boolean;
  id?: string;
  shifted?: boolean;
  slotConflict?: boolean;
  previousPrice?: number;
  previousCourtPrice?: number;
  receiptVersion?: number;
  receiptPrice?: ReceiptPrice;
};

export const amount = (slot: Slot, draft: Draft) => draft.coach ? slot.coachedPrice : slot.price;

export function available(slot: Slot, draft: Draft, moving?: Booking) {
  if (slot.elapsed || !slot.available) return false;
  const sameLesson = moving?.coach && moving.date === slot.date && moving.start === slot.start &&
    (moving.coachId ?? undefined) === draft.coachId;
  const free = slot.availableCoaches == null ? slot.withCoach :
    draft.coachId != null && slot.availableCoaches.includes(draft.coachId);
  return !draft.coach || free || !!sameLesson;
}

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

function changedPrice(updated: Calendar, draft: Draft, previous?: Calendar, command?: Command) {
  const slot = selected(updated, draft);
  if (!slot || draft.repair || (command && !matchesChoice(command, draft))) return;
  const old = previous && selected(previous, draft);
  const before = command ? command.price : draft.priceAtChoice?.total ?? (old && amount(old, draft));
  if (before == null || !Number.isSafeInteger(before) || before < 0) return;
  const sameTotal = before === amount(slot, draft);
  const court = command ? command.expectedCourtPrice : draft.priceAtChoice?.court ?? old?.price;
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

function restore(actor: Actor): Draft {
  const d = read(actor);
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

export function useCalendar(closeReview: () => void) {
  const staff = useStaff();
  const stored = staff?.actor === "admin" ? adminPending(staff.calendarPartition, staff.view) : undefined;
  const [actor, setActor] = useState<Actor>("player");
  const [calendar, setCalendar] = useState<Calendar & { run?: string }>();
  const [draft, setDraft] = useState<Draft>(initial);
  const [pending, setPending] = useState<Pending>();
  const [checking, setChecking] = useState(false);
  const [missing, setMissing] = useState(false);
  const session = useRef<string | undefined>(undefined);
  const [busy, setBusy] = useState(true);
  const [notice, setNotice] = useState<Notice>();
  const [volatile, setVolatile] = useState(false);
  const [connection, setConnection] = useState<"online" | "offline" | "reconnected">("online");
  const disconnects = useRef(0);
  const seq = useRef(0);
  const writing = useRef(false);
  const feedback = useRef<HTMLDivElement>(null);
  const restoreFocus = useRef<HTMLElement | null>(null);

  // An existing warning or pending request already offers its own recovery action.
  useEffect(() => {
    if (connection === "reconnected" && document.activeElement === document.body) feedback.current?.focus();
  }, [connection]);

  // React may commit the response after the next animation frame. Wait for the actual status node.
  useEffect(() => {
    if (busy) return;
    if (feedback.current) feedback.current.focus();
    else if (document.activeElement === document.body && restoreFocus.current) {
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

  function saveDraft(next: Draft, role: Actor, priceAtChoice?: Draft["priceAtChoice"]) {
    const saved = { ...next, priceAtChoice };
    setDraft(saved);
    if (!save(role, role === "coach" ? { date: next.date } : saved)) setVolatile(true);
  }

  function change(next: Draft) {
    const slot = calendar && selected(calendar, next);
    saveDraft(next, actor, draftPrice(actor, next, calendar?.run, slot));
    // Only the user's new choice resolves a slot conflict. Keep receipts and other warnings.
    setNotice(current => current?.shifted || current?.previousPrice != null ||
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

  async function run(role: Actor, choice: Draft, attempt?: Pending, lookup = false, retry = false) {
    if (writing.current) return;
    if (staff && staffView() !== staff.view) return;
    const generation = disconnects.current;
    const token = ++seq.current;
    const command = attempt?.command;
    restoreFocus.current = document.activeElement instanceof HTMLElement && document.activeElement !== document.body
      ? document.activeElement : null;
    const key = role + ".pending";
    setChecking(lookup);
    setMissing(false);
    if (attempt && stored) {
      const problem = lookup ? stored.verify(attempt, false) : stored.stage(attempt, retry);
      if (problem) return storageIssue(problem, !lookup && !retry);
    }
    if (attempt && !lookup) {
      writing.current = true;
      if (!stored && !save(key, attempt)) setVolatile(true);
      setPending(attempt);
    }
    setBusy(true);
    setNotice(undefined);
    try {
      const { calendar: updated, error, result, receiptPrice, run: current, unresolved } = await requestClub(role, attempt, lookup);
      if (token !== seq.current || (staff && staffView() !== staff.view)) return;
      if (attempt && stored) {
        const complete = !unresolved && !(lookup && !error && !result);
        const problem = stored.verify(attempt, complete);
        if (problem) return storageIssue(problem);
      }
      const previous = role === actor && current === session.current ? calendar : undefined;
      if (unresolved) {
        setCalendar(undefined);
        session.current = undefined;
        setNotice({ error: true, text: error === "denied"
          ? "Доступ ограничен. После восстановления доступа проверьте результат исходного запроса."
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
      if (lookup && !error && !result) {
        setMissing(true);
        saveDraft(reconcile(updated!, choice).draft, role);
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
        setNotice({ text: outcome + " · № " + result.number, id: result.id, receiptVersion: result.version, receiptPrice });
        if (command.date) next = { ...initial, date: command.date };
      } else if (error) {
        const row = error === "stale" ? changedBooking(role, updated, command) : undefined;
        const conflict = row && (
          row.status === "cancelled" ? "Эту запись уже отменили." :
          row.status === "attended" ? "Посещение уже отмечено." :
          command?.action === "move" ? "Перенос не выполнен." :
          command?.action === "cancel" ? "Отмена не выполнена." :
          command?.action === "attend" ? "Посещение не отмечено." : undefined
        );
        const text = error === "busy" && updated && command && matchesChoice(command, choice)
          ? slotProblem(updated, choice) : problems[error];
        setNotice(row && conflict ? { text: "Данные изменились. " + conflict, error: true, id: row.id }
          : { text, error: true, slotConflict: error === "busy" });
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
        const baseline = !command && !warning ? checked.priceAtChoice : undefined;
        saveDraft(checked, role, baseline ?? draftPrice(role, checked, current, selected(updated, checked)));
        // The server can reject a price before checking occupancy. If the refreshed
        // calendar also lost this exact slot, the next action is to choose a new one.
        const lostSlot = error === "stale" && slotConflict && command && matchesChoice(command, next);
        if (warning && !result && (!error || lostSlot)) {
          const id = !checked.move ? changedBooking(role, updated, next.move)?.id : undefined;
          setNotice({ text: warning, error: true, id, slotConflict });
        } else if (shifted && !result && !error) {
          setNotice({ text: "Выбранный день больше не входит в расписание.", shifted: true });
        } else if (!warning && role !== "coach" &&
            (error === "stale" || (!command && !error && (previous || baseline)))) {
          const difference = changedPrice(updated, checked, previous, command);
          if (difference) {
            const outcome = !command ? "" : command.action === "move" ? " Перенос не выполнен." : " Бронь не создана.";
            setNotice({ ...difference, error: true, text: difference.text + outcome });
          }
        }
      }
    } catch {
      if (token === seq.current && !command) {
        setNotice({ text: "Не удалось обновить расписание. Проверьте соединение и повторите запрос.", error: true });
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
    const existing = stored?.load();
    if (typeof existing === "string") return storageIssue(existing);
    const previous = stored ? existing : read(role + ".pending");
    // Older builds stored a bare command. It has no valid run and can only be checked, never resubmitted.
    const command = previous?.command ?? previous;
    const saved = stored ? existing : command && typeof command.key === "string" && Object.hasOwn(actions, command.action)
      ? { command, run: previous?.run ?? "00000000-0000-0000-0000-000000000000" } : undefined;
    setPending(saved);
    const choice = restore(role);
    setDraft(choice);
    void run(role, choice, saved, !!saved);
  }

  const restoreRole = useEffectEvent(() => {
    const saved = staff === null ? publicCalendarRole() : staff?.actor ?? read("role");
    switchRole(typeof saved === "string" && Object.hasOwn(roles, saved) ? saved as Actor : "player");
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
    network();
    window.addEventListener("offline", network);
    window.addEventListener("online", network);
    return () => {
      seq.current++;
      window.removeEventListener("offline", network);
      window.removeEventListener("online", network);
    };
  }, []);

  return {
    actor, calendar, draft, change, pending, checking, missing, busy, volatile, feedback, notice, switchRole,
    offline: connection === "offline", needsRefresh: connection === "reconnected",
    refresh: () => run(actor, draft),
    restorePending: () => switchRole(actor),
    checkPending: () => pending && run(actor, draft, pending, true),
    retry: () => pending && missing && run(actor, draft, pending, false, true),
    submit: (command: Command) => {
      if (session.current && connection === "online" && navigator.onLine)
        return run(actor, draft, { command, run: session.current });
    },
  };
}
