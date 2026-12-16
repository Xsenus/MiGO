/* Read-only projection of the same synthetic slots as player.html. */
(() => {
  "use strict";
  const {days, courts, slots, booking, money} = window.MiGO;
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
  let visible;
  const tests = {
    all: () => true,
    booked: slot => slot.status === "booked",
    unpaid: slot => slot.status === "booked" && !slot.paid,
    free: slot => slot.status === "free",
    blocked: slot => slot.status === "blocked"
  };
  const filterNames = Array.from(filter.options, option => option.text);
  const courtFor = slot => courts.find(item => item.id === slot.courtId);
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
    const name = [court.name, slot.time + "–" + slot.end, state(slot)];
    if (view === "list") button.append(node("strong", court.name, "court-name"));
    if (slot.status === "booked") {
      button.append(node("strong", slot.guest), paymentLabel(slot));
      name.push(slot.guest, payment(slot));
    } else if (slot.status === "free") {
      button.append(node("span",state(slot)), node("span",money(slot.price),"price"));
    } else {
      button.append(icon("block"),node("span",state(slot)));
    }
    if (slot.status !== "blocked") name.push(money(slot.price));
    button.setAttribute("aria-label",name.join(", "));
    button.addEventListener("click", () => {
      show(slot);
      if (!wide.matches) {
        sheet.append(inspector);
        sheet.showModal();
        get("dismiss").focus();
      }
    });
    return button;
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
    times.forEach(time => {
      const tr = body.insertRow();
      const heading = node("th",time);
      heading.scope = "row";
      tr.append(heading);
      courts.forEach(court => {
        const slot = visible.find(item => item.time === time && item.courtId === court.id);
        const td = tr.insertCell();
        if (slot) td.append(slotButton(slot));
        else td.append(node("span","–","filtered"));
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

  function show(slot) {
    selected = slot.id;
    for (const button of board.querySelectorAll("[data-slot]")) {
      button.setAttribute("aria-pressed", String(button.dataset.slot === selected));
    }
    const booked = slot.status === "booked";
    const court = courtFor(slot);
    get("detail-title").textContent = booked ? "Детали брони" : "Детали слота";
    get("hour").textContent = slot.time + "–" + slot.end;
    get("court-and-date").textContent = court.name + " · " + day.date;
    const info = get("information");
    const facts = node("dl","",slot.status === "blocked" ? "" : "has-price");
    info.replaceChildren(facts);
    function fact(key, value) {
      const field = node("dd");
      field.append(value);
      facts.append(node("dt",key),field);
    }
    if (booked) fact("Гость", slot.guest);
    fact("Корт", court.detail);
    fact("Бронь", state(slot));
    if (booked) fact("Оплата", paymentLabel(slot));
    if (slot.status !== "blocked") fact("Стоимость", money(slot.price));
    if (!booked) {
      info.append(node("p", slot.status === "free"
        ? "Это время доступно для записи на экране игрока."
        : "Корт закрыт для записи на этот час. Выберите другое время."));
    }
    const index = visible.indexOf(slot);
    get("position").textContent = (index + 1) + " из " + visible.length;
    get("prev").disabled = index === 0;
    get("next").disabled = index === visible.length - 1;
    const summary = [day.date, court.name, slot.time, state(slot)];
    if (booked) summary.push(slot.guest, payment(slot));
    get("announce").textContent = summary.join(", ");
  }

  function render() {
    const data = slots(day.id);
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
    board.replaceChildren();
    board.className = view;
    inspector.hidden = !visible.length;
    if (!visible.length) {
      board.append(node("p","По этому фильтру нет слотов. Выберите другой день или снимите фильтр."));
      get("announce").textContent = "Нет результатов";
      return;
    }
    const times = [...new Set(visible.map(slot => slot.time))];
    if (view === "grid") renderGrid(times);
    else renderList(times);
    show(visible.find(slot => slot.id === selected) || visible.find(tests.booked) || visible[0]);
  }

  for (const item of days) {
    const dayButton = node("button", item.label);
    dayButton.append(node("strong", item.id.slice(-2)));
    dayButton.dataset.day = item.id;
    dayButton.setAttribute("aria-label",item.label + ", " + item.date);
    dayButton.addEventListener("click", () => {
      day = item;
      if (day.id === booking()?.split("/")[0]) selected = booking();
      render();
    });
    get("days").append(dayButton);
  }
  for (const button of get("views").children) {
    button.addEventListener("click", () => { view = button.dataset.view; render(); });
  }
  filter.addEventListener("change",render);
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
    if (target) board.querySelectorAll("[data-slot]")[visible.indexOf(target)].focus();
  });
  get("dismiss").addEventListener("click", () => sheet.close());
  sheet.addEventListener("close", () => get("rail").append(inspector));
  wide.addEventListener("change", () => { if (wide.matches && sheet.open) sheet.close(); });
  for (const [id,step] of [["next",1],["prev",-1]]) {
    get(id).addEventListener("click", () => {
      const slot = visible[visible.findIndex(item => item.id === selected) + step];
      if (slot) show(slot);
      if (get(id).disabled) get(step === 1 ? "prev" : "next").focus();
      if (!sheet.open) board.querySelector('[aria-pressed="true"]').scrollIntoView({block:"nearest"});
    });
  }
  render();
})();
