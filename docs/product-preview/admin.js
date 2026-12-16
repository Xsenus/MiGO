/* Offline schedule and explicit draft review using the same synthetic slots as player.html. */
(() => {
  "use strict";
  const demo = window.MiGO;
  const {days, courts, slots, booking, money} = demo;
  const get = id => document.getElementById(id);
  const wide = matchMedia("(min-width: 1120px)");
  const phone = matchMedia("(max-width: 699px)");
  const filter = get("filter");
  const board = get("board");
  const inspector = get("inspector");
  const sheet = get("sheet");
  const calendar = new Intl.DateTimeFormat("ru-RU", {weekday:"long",timeZone:"UTC"});
  let selected = booking();
  let day = days.find(item => item.id === selected?.split("/")[0]) || days[0];
  let view = phone.matches ? "list" : "grid";
  let visible = [];
  let preferred = slots(day.id).find(slot => slot.id === selected);
  let sheetTrigger;
  let review = null;
  let notice = "";
  let calendarPhase = "ready";
  let operation = null;
  const operationDialog = get("booking-operation");
  const operationConfirm = get("operation-confirm");
  const operationFeedback = get("operation-feedback");
  const retryCalendar = get("retry-calendar");
  const tests = {
    all: () => true,
    booked: slot => slot.status === "booked",
    unpaid: slot => slot.status === "booked" && !slot.paid,
    free: slot => slot.status === "free",
    blocked: slot => slot.status === "blocked"
  };
  const filterNames = Array.from(filter.options, option => option.text);
  const courtFor = slot => courts.find(item => item.id === slot.courtId);
  const dayFor = slot => days.find(item => item.id === slot.dayId);
  const findSlot = id => id && slots(id.split("/")[0]).find(slot => slot.id === id);
  const receipt = () => demo.receipt?.() || null;
  const supportsBooking = typeof demo.receipt === "function";
  const minutes = time => time.split(":").reduce((hours, next) => hours * 60 + Number(next), 0);
  const duration = slot => slot.duration ?? (minutes(slot.end) - minutes(slot.time));
  const interval = slot => slot.time + "–" + slot.end;
  const slotDate = slot => dayFor(slot).date + " " + slot.dayId.slice(0, 4);
  function receiptFor(slot) {
    const record = receipt();
    return slot.status === "booked" && record?.id === slot.id ? record : null;
  }
  const payment = slot => slot.paid ? "Оплачено" : "Не оплачено";
  const state = slot => ({booked:"Забронировано",free:"Свободно",blocked:"Недоступно"})[slot.status];

  function node(tag, text = "", css = "") {
    const el = document.createElement(tag);
    el.className = css;
    el.textContent = text;
    return el;
  }

  function icon(name) {
    const svg = document.createElementNS("http://www.w3.org/2000/svg", "svg");
    const use = document.createElementNS(svg.namespaceURI, "use");
    svg.setAttribute("aria-hidden","true");
    use.setAttribute("href", "#" + name);
    svg.append(use);
    return svg;
  }

  function paymentLabel(slot) {
    const label = node("span", payment(slot), slot.paid ? "paid" : "unpaid");
    label.prepend(icon(slot.paid ? "check" : "clock"));
    return label;
  }

  function slotButton(slot) {
    const button = node("button", "", "slot");
    button.dataset.slot = slot.id;
    button.dataset.status = slot.status;
    const court = courtFor(slot);
    const record = receiptFor(slot);
    const name = [court.name, interval(slot), state(slot)];
    if (view === "list") button.append(node("strong", court.name, "court-name"));
    if (slot.status === "booked") {
      const person = node("span", "", "slot-person");
      person.append(node("strong", slot.guest));
      if (record) {
        button.dataset.demoBooking = "";
        person.append(node("small", record.reference, "slot-reference"));
        name.push("Демо-бронь " + record.reference);
      }
      button.append(person, paymentLabel(slot));
      name.push(slot.guest, payment(slot));
    } else if (slot.status === "free") {
      button.append(node("span",state(slot)), node("span",money(slot.price),"price"));
    } else {
      button.append(icon("block"),node("span",state(slot)));
    }
    if (slot.status !== "blocked") name.push(money(slot.price));
    button.setAttribute("aria-label",name.join(", "));
    button.addEventListener("click", () => openSlot(slot, button));
    return button;
  }

  function clearReview() {
    review = null;
    notice = "";
  }

  function openSlot(slot, trigger, draft = slot.status === "free") {
    clearReview();
    if (trigger.dataset.slot) preferred = slot;
    if (draft) review = {id:slot.id, price:slot.price};
    show(slot, false);
    if (wide.matches) {
      get("detail-title").focus({preventScroll:true});
      return;
    }
    sheetTrigger = trigger;
    sheet.append(inspector);
    sheet.showModal();
    get("dismiss").focus();
  }

  function renderReceipt() {
    const record = receipt();
    const slot = findSlot(record?.id);
    const strip = get("receipt-strip");
    strip.hidden = !slot;
    get("finance-tools").hidden = !slot;
    if (!slot) return;
    get("receipt-reference").textContent = record.reference;
    get("receipt-summary").textContent = [dayFor(slot).date, interval(slot), courtFor(slot).name, money(record.price)].join(" · ");
    const cancelled = record.state === "cancelled";
    const transferred = record.id !== record.originalId;
    const values = demo.finance(record);
    get("receipt-state").textContent = record.paid
      ? (cancelled ? "Отменена в демо" : transferred ? "Перенесена в демо" : "Подтверждена в демо")
      : cancelled ? "Отменена · Не оплачено, возврат не нужен"
        : transferred ? "Перенесена · Не оплачено" : "Подтверждена в демо · Не оплачено";
    get("receipt-finance").hidden = !record.paid;
    get("admin-payment-state").textContent = values.payment;
    get("admin-refund-state").textContent = values.refund;
    get("admin-refund-state").dataset.tone = values.refundTone;
    get("admin-check-state").textContent = values.receipt;
    get("demo-paid-event").disabled = calendarPhase !== "ready" || cancelled || record.paid;
    get("demo-refund-event").disabled = calendarPhase !== "ready" || record.refund !== "requested";
    get("receipt-open").hidden = cancelled;
    get("move-booking").hidden = cancelled || transferred;
    get("cancel-booking").hidden = cancelled;
    for (const id of ["receipt-open", "move-booking", "cancel-booking"]) get(id).disabled = calendarPhase !== "ready";
  }

  function fillTargetSlots() {
    const field = get("operation-slot");
    field.replaceChildren(new Option("Выберите время", ""));
    const dayId = get("operation-day").value;
    const courtId = get("operation-court").value;
    for (const slot of slots(dayId).filter(slot => slot.courtId === courtId)) {
      const rejected = slot.id === operation?.rejected;
      const allowed = slot.status === "free" && !rejected;
      const option = new Option(interval(slot) + (rejected ? " · занято" : allowed ? "" : " · " + state(slot)), slot.id);
      option.disabled = !allowed;
      field.add(option);
    }
    operationFeedback.textContent = "";
    operationConfirm.disabled = true;
  }

  function renderRefundPreview() {
    const record = receipt();
    if (!record?.paid || operation?.kind !== "cancel") return;
    const refund = demo.cancellationOutcome(record, get("operation-clock").value);
    const preview = get("operation-refund-preview");
    preview.dataset.tone = refund === "manual" ? "warn" : "";
    preview.textContent = refund === "requested"
      ? "Не менее 24 часов до игры. Создастся учебный запрос на полный возврат; он не считается исполненным."
      : "Менее 24 часов до игры. Потребуется ручной разбор, запрос на возврат не создастся.";
  }

  function startOperation(kind, trigger) {
    const record = receipt();
    if (!record || record.state === "cancelled" || calendarPhase !== "ready" || operationDialog.open) return;
    operation = { kind, trigger, reference:record.reference, revision:record.revision, rejected:null };
    const move = kind === "move";
    get("operation-title").textContent = move ? "Перенос демо-брони" : "Отмена демо-брони";
    get("operation-description").textContent = move
      ? "Проверьте новое время. Номер и согласованная стоимость не изменятся. Если новый слот занят, прежнее время останется за записью."
      : record.paid
        ? "Слот освободится, номер и сумма останутся в истории. Выберите фиксированное время отмены для учебной проверки."
        : "Подтвердите отмену: слот освободится, а номер и сведения о записи останутся в истории. Оплата не проводилась.";
    get("operation-current").textContent = record.reference + " · " + get("receipt-summary").textContent;
    get("operation-target").hidden = !move;
    get("operation-refund-clock").hidden = move || !record.paid;
    get("operation-clock").value = "early";
    renderRefundPreview();
    operationFeedback.textContent = "";
    get("operation-race").checked = false;
    operationConfirm.textContent = move ? "Подтвердить перенос" : "Подтвердить отмену";
    if (move) {
      get("operation-day").value = record.dayId;
      get("operation-court").value = record.courtId;
      fillTargetSlots();
    } else operationConfirm.disabled = false;
    operationDialog.showModal();
  }

  function commitOperation() {
    if (!operation || operationConfirm.disabled || calendarPhase !== "ready") return;
    const move = operation.kind === "move";
    const target = move ? get("operation-slot").value : null;
    operationConfirm.disabled = true;
    const result = demo.changeBooking(operation.reference, operation.revision, target, {
      conflict: move && get("operation-race").checked,
      clockKey: get("operation-clock").value,
    });
    if (result.outcome === "conflict") {
      operation.rejected = target;
      operationFeedback.textContent = "Новое время уже заняли. Прежняя бронь сохранена. Выберите другой слот.";
      get("operation-race").checked = false;
      const field = get("operation-slot");
      const option = field.selectedOptions[0];
      option.text += " · занято";
      option.disabled = true;
      field.focus();
      return;
    }
    if (!["transferred", "cancelled", "repeat"].includes(result.outcome)) {
      operationFeedback.textContent = "Не удалось изменить демо-бронь. Вернитесь и откройте её заново.";
      get("operation-close").focus();
      return;
    }
    get("receipt-operation-status").textContent = result.outcome === "transferred"
      ? "Демо-бронь перенесена. День и фильтр календаря сохранены."
      : result.outcome === "cancelled"
        ? (result.booking.refund === "requested" ? "Демо-бронь отменена. Возврат запрошен, подтверждения пока нет."
          : result.booking.refund === "manual" ? "Демо-бронь отменена. Нужен ручной разбор; запрос на возврат не создан."
          : "Демо-бронь отменена, слот свободен. Запись осталась в истории.")
        : "Эта команда уже выполнена.";
    persistReceiptLocation();
    operationDialog.close();
    render();
    window.MiGOPickers?.refresh?.(filter);
  }

  function persistReceiptLocation() {
    const url = demo.writeHandoff(new URL(location.href));
    try { history.replaceState(null, "", url.href); } catch { /* ссылки сохраняют демо даже без History API */ }
  }

  for (const kind of ["payment", "refund"]) {
    const button = get(kind === "payment" ? "demo-paid-event" : "demo-refund-event");
    button.addEventListener("click", () => {
      const record = receipt();
      if (button.disabled || !record || calendarPhase !== "ready") return;
      const result = demo.demoFinanceEvent(record.reference, record.revision, kind);
      if (result.outcome !== "recorded") return;
      if (document.activeElement === button) get("receipt-strip").focus();
      get("receipt-operation-status").textContent = kind === "payment"
        ? "Тестовый статус оплаты получен. Реальных списаний нет."
        : "Возврат подтверждён демособытием. Реального перевода не было.";
      persistReceiptLocation();
      render();
      window.MiGOPickers?.refresh?.(filter);
    });
  }

  const clockField = get("operation-clock");
  for (const [id, clock] of Object.entries(demo.cancellationClocks)) clockField.add(new Option(clock.label, id));
  clockField.addEventListener("change", renderRefundPreview);

  for (const item of days) get("operation-day").add(new Option(item.label + ", " + item.date, item.id));
  for (const item of courts) get("operation-court").add(new Option(item.name, item.id));
  for (const id of ["operation-day", "operation-court"]) get(id).addEventListener("change", fillTargetSlots);
  get("operation-slot").addEventListener("change", event => {
    const chosen = event.target.value;
    operationConfirm.disabled = !chosen || chosen === operation?.rejected;
    if (!operationConfirm.disabled) operationFeedback.textContent = "";
  });
  for (const kind of ["move", "cancel"]) {
    get(kind + "-booking").addEventListener("click", event => startOperation(kind, event.currentTarget));
  }
  operationConfirm.addEventListener("click", commitOperation);
  get("operation-close").addEventListener("click", () => operationDialog.close());
  operationDialog.addEventListener("close", () => {
    // close доставляется позже: событие старого или уже обработанного окна ничего не меняет.
    if (operationDialog.open || !operation) return;
    const trigger = operation.trigger;
    operation = null;
    if (trigger?.isConnected && !trigger.hidden && !trigger.disabled) trigger.focus();
    else get("receipt-strip").focus();
  });

  function submitReview(slot) {
    if (!supportsBooking || review?.id !== slot.id || receipt()) return;
    const result = demo.book(slot.id, {quotedPrice:review.price, source:"admin"});
    if (result.outcome === "price-changed") {
      notice = "Стоимость изменилась с " + money(review.price) + " на " + money(result.price) + ". Проверьте сумму и подтвердите заново.";
      review.price = result.price;
      show(findSlot(slot.id) || slot, false);
      get("create-demo-booking")?.focus();
      return;
    }
    clearReview();
    notice = result.outcome === "booked"
      ? "Демо-бронь создана. Оплата не проводилась."
      : result.outcome === "conflict"
        ? "Время уже занято. Демо-бронь не создана."
        : "Не удалось создать демо-бронь. Выберите другое время.";
    render(findSlot(slot.id));
    get("detail-title").focus();
  }

  function renderGrid(times) {
    const table = node("table");
    table.append(node("caption", "Слоты по кортам, " + day.date, "sr"));
    const row = table.createTHead().insertRow();
    const timeTitle = node("th","Время");
    timeTitle.scope = "col";
    row.append(timeTitle);
    courts.forEach(court => {
      const heading = node("th");
      heading.scope = "col";
      heading.append(icon("court"), node("strong",court.name), node("small",court.detail));
      row.append(heading);
    });
    const body = table.createTBody();
    const matches = new Map(visible.map(slot => [slot.time + "/" + slot.courtId, slot]));
    times.forEach(time => {
      const tr = body.insertRow();
      tr.dataset.time = time;
      const heading = node("th",time);
      heading.scope = "row";
      tr.append(heading);
      courts.forEach(court => {
        const slot = matches.get(time + "/" + court.id);
        const td = tr.insertCell();
        if (slot) {
          td.append(slotButton(slot));
        } else {
          const dash = node("span", "·", "filtered");
          dash.setAttribute("aria-hidden", "true");
          td.append(dash, node("span", "Скрыто фильтром", "sr"));
        }
      });
    });
    board.append(table);
  }

  function renderList(times) {
    for (const time of times) {
      const group = visible.filter(slot => slot.time === time);
      board.append(node("h2",time + " – " + group[0].end));
      group.forEach(slot => board.append(slotButton(slot)));
    }
  }

  function show(slot, announce = true) {
    selected = slot.id;
    for (const button of board.querySelectorAll("[data-slot]")) {
      button.setAttribute("aria-pressed", String(button.dataset.slot === selected));
    }
    const booked = slot.status === "booked";
    const record = receiptFor(slot);
    const draft = review?.id === slot.id && slot.status === "free";
    const canCreate = supportsBooking && !receipt();
    const court = courtFor(slot);
    get("detail-title").textContent = booked
      ? record ? "Демо-бронь" : "Детали брони"
      : draft && canCreate ? "Проверка демо-брони" : "Детали слота";
    get("hour").textContent = interval(slot);
    get("court-and-date").textContent = court.name + " · " + slotDate(slot);
    get("review-message").textContent = notice;
    const info = get("information");
    const facts = node("dl","",slot.status === "blocked" ? "" : "has-price");
    info.replaceChildren(facts);
    function fact(key, value, id) {
      const field = node("dd");
      if (id) field.id = id;
      field.append(value);
      facts.append(node("dt",key),field);
    }
    if (record) {
      fact("Номер брони", record.reference, "booking-reference");
      if (record.source === "admin") fact("Создано", "Администратором");
      else if (record.source === "player") fact("Создано", "На экране игрока");
    }
    if (booked) fact("Гость", slot.guest);
    fact("Дата", slotDate(slot));
    fact("Время", interval(slot));
    fact("Длительность", duration(slot) + " мин", "booking-duration");
    fact("Корт", court.name + " · " + court.detail);
    fact("Бронь", state(slot), "booking-status");
    if (booked) fact("Оплата", paymentLabel(slot), "booking-payment");
    if (slot.status !== "blocked") {
      fact(booked ? "Итого" : "Стоимость", money(record?.price ?? (draft ? review.price : slot.price)), "booking-total");
    }
    if (slot.status === "free" && canCreate) {
      const actions = node("div", "", "review-actions");
      const create = node("button", draft ? "Создать демо-бронь" : "Проверить бронь", "review-submit");
      create.id = "create-demo-booking";
      create.type = "button";
      actions.append(create);
      if (draft) {
        actions.append(node("p", "Слот пока свободен. Подтверждение создаст только демо-бронь, без оплаты и данных клиента."));
        create.addEventListener("click", () => submitReview(slot));
      } else {
        create.addEventListener("click", () => {
          review = {id:slot.id, price:slot.price};
          notice = "";
          show(slot, false);
          get("detail-title").focus();
        });
      }
      info.append(actions);
    } else if (slot.status === "free" && supportsBooking) {
      info.append(node("p", "В этом сценарии уже есть одна демо-бронь. Другие слоты можно просматривать."));
    } else if (slot.status === "blocked") {
      info.append(node("p", "Корт закрыт для записи на этот час. Выберите другое время."));
    }
    const index = visible.findIndex(item => item.id === slot.id);
    get("inspector-stepper").hidden = index < 0;
    get("position").textContent = (index + 1) + " из " + visible.length;
    get("prev").disabled = index <= 0;
    get("next").disabled = index < 0 || index === visible.length - 1;
    get("detail-context").textContent = slot.dayId !== day.id
      ? "Открыта запись за другой день. Выбранный день не изменён."
      : index < 0 ? "Эта запись скрыта текущим фильтром." : "";
    if (announce && wide.matches) {
      const summary = [slotDate(slot), court.name, slot.time, state(slot)];
      if (booked) summary.push(slot.guest, payment(slot));
      get("announce").textContent = summary.join(", ");
    }
  }

  function render(keepSlot = null) {
    const data = slots(day.id);
    renderReceipt();
    const weekday = calendar.format(new Date(day.id));
    get("day-copy").textContent = weekday[0].toUpperCase() + weekday.slice(1) + ", " + day.date + " · Время клуба";
    for (const button of get("days").children) {
      button.setAttribute("aria-pressed",String(button.dataset.day === day.id));
    }
    for (const button of get("views").children) {
      button.setAttribute("aria-pressed",String(button.dataset.view === view));
    }
    board.hidden = calendarPhase !== "ready";
    board.setAttribute("aria-busy", String(calendarPhase === "loading"));
    get("calendar-recovery").hidden = calendarPhase === "ready";
    retryCalendar.setAttribute("aria-disabled", String(calendarPhase === "loading"));
    for (const option of filter.options) {
      option.text = filterNames[option.index] + (board.hidden ? "" : " · " + data.filter(tests[option.value]).length);
    }
    if (board.hidden) {
      inspector.hidden = true;
      board.replaceChildren();
      visible = [];
      get("board-count").textContent = calendarPhase === "loading" ? "Загружаем расписание…"
        : "Расписание не загрузилось. Свободные слоты неизвестны.";
      get("board-guide").textContent = "День и фильтр сохранены. Изменение демо-брони пока недоступно.";
      return;
    }
    visible = data.filter(tests[filter.value]);
    const scrollLeft = board.scrollLeft;
    board.replaceChildren();
    board.className = view;
    inspector.hidden = !visible.length && !keepSlot;
    get("board-count").textContent = visible.length
      ? "Показано " + visible.length + " из " + data.length
      : "По этому фильтру нет слотов";
    get("board-guide").textContent = view === "grid" && filter.value !== "all"
      ? "Точка обозначает ячейку, скрытую фильтром."
      : "";

    if (view === "grid") {
      board.tabIndex = 0;
      board.setAttribute("role", "region");
      board.setAttribute("aria-label", "Сетка по кортам и времени");
      renderGrid([...new Set(data.map(slot => slot.time))]);
      board.scrollLeft = scrollLeft;
    } else {
      board.removeAttribute("tabindex");
      board.removeAttribute("role");
      board.removeAttribute("aria-label");
      renderList([...new Set(visible.map(slot => slot.time))]);
      if (!visible.length) board.append(node("p", "Выберите другой день или измените фильтр.", "empty-list"));
    }

    if (!visible.length && !keepSlot) {
      selected = null;
      return;
    }
    // Временный фильтр не стирает явно выбранный рабочий час и корт.
    const match = keepSlot || visible.find(slot => slot.time === preferred?.time && slot.courtId === preferred?.courtId)
      || visible.find(slot => slot.time === preferred?.time)
      || visible.find(slot => slot.courtId === preferred?.courtId)
      || visible.find(tests.booked)
      || visible[0];
    if (!preferred) preferred = match;
    show(match, false);
  }

  for (const item of days) {
    const dayButton = node("button", item.label);
    dayButton.append(node("strong", item.id.slice(-2)));
    dayButton.dataset.day = item.id;
    dayButton.setAttribute("aria-label",item.label + ", " + item.date);
    dayButton.addEventListener("click", () => {
      day = item;
      clearReview();
      render();
      window.MiGOPickers?.refresh?.(filter);
    });
    get("days").append(dayButton);
  }
  for (const button of get("views").children) {
    button.addEventListener("click", () => { view = button.dataset.view; render(findSlot(selected)); });
  }
  filter.addEventListener("change", () => { clearReview(); render(); });
  get("simulate-calendar-error").addEventListener("click", () => {
    if (calendarPhase !== "ready") return;
    calendarPhase = "error";
    clearReview();
    render();
    window.MiGOPickers?.refresh?.(filter);
    retryCalendar.focus();
  });
  retryCalendar.addEventListener("click", () => {
    if (calendarPhase !== "error") return;
    calendarPhase = "loading";
    render();
    // Здесь только новый проход по локальной фикстуре, без сетевого запроса.
    setTimeout(() => {
      calendarPhase = "ready";
      if (document.activeElement === retryCalendar) get("schedule").focus();
      render();
      window.MiGOPickers?.refresh?.(filter);
    }, 180);
  });
  get("receipt-open").addEventListener("click", event => {
    const slot = findSlot(receipt()?.id);
    if (slot) openSlot(slot, event.currentTarget, false);
  });
  // Нативный фокус может оставить ячейку под закреплённой осью. Прокрутка
  // учитывает scroll-padding сетки и оставляет время и активную ячейку видимыми.
  board.addEventListener("focusin", event => {
    if (view === "grid" && event.target.matches(".slot:focus-visible")) {
      event.target.scrollIntoView({block:"nearest", inline:"nearest"});
    }
  });
  // Таблица остаётся нативной: Tab доступен на каждой ячейке, стрелки ускоряют обход.
  board.addEventListener("keydown", event => {
    if (event.altKey || event.ctrlKey || event.metaKey || event.shiftKey) return;
    const step = {ArrowRight:1,ArrowLeft:-1,ArrowDown:1,ArrowUp:-1}[event.key];
    const current = visible.find(item => item.id === event.target.dataset.slot);
    if (!step || !current) return;
    const lane = view === "list" ? visible : visible.filter(slot =>
      event.key === "ArrowRight" || event.key === "ArrowLeft"
        ? current.time === slot.time : current.courtId === slot.courtId);
    const target = lane[lane.indexOf(current) + step];
    event.preventDefault();
    if (target) board.querySelectorAll("[data-slot]")[visible.indexOf(target)]?.focus({preventScroll:view === "grid"});
  });
  get("dismiss").addEventListener("click", () => sheet.close());
  sheet.addEventListener("close", () => {
    get("rail").append(inspector);
    const replacement = [...board.querySelectorAll("[data-slot]")].find(el => el.dataset.slot === sheetTrigger?.dataset.slot);
    const returnTo = sheetTrigger?.isConnected ? sheetTrigger
      : replacement || get("views").querySelector('[aria-pressed="true"]');
    sheetTrigger = null;
    if (review) {
      const slot = findSlot(review.id);
      clearReview();
      if (slot) show(slot, false);
    }
    returnTo?.focus({preventScroll:true});
  });
  wide.addEventListener("change", () => { if (wide.matches && sheet.open) sheet.close(); });
  for (const [id,step] of [["next",1],["prev",-1]]) {
    get(id).addEventListener("click", () => {
      const slot = visible[visible.findIndex(item => item.id === selected) + step];
      if (slot) {
        preferred = slot;
        clearReview();
        show(slot);
      }
      if (get(id).disabled) get(step === 1 ? "prev" : "next").focus();
      if (!sheet.open) board.querySelector('[aria-pressed="true"]')?.scrollIntoView({block:"nearest",inline:"nearest"});
    });
  }
  render();
  window.MiGOPickers?.enhance();
})();
