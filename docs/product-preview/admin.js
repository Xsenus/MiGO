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
    if (!slot) return;
    get("receipt-reference").textContent = record.reference;
    get("receipt-summary").textContent = [dayFor(slot).date, interval(slot), courtFor(slot).name, money(record.price)].join(" · ");
  }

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
    for (const option of filter.options) {
      option.text = filterNames[option.index] + " · " + data.filter(tests[option.value]).length;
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
  get("receipt-open").addEventListener("click", event => {
    const slot = findSlot(receipt()?.id);
    if (slot) openSlot(slot, event.currentTarget, false);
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
    if (target) board.querySelectorAll("[data-slot]")[visible.indexOf(target)]?.focus();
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
