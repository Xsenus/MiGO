/* One offline demo booking. No messages, money or real court reservations. */
(() => {
  "use strict";
  const model = window.MiGO;
  const get = id => document.getElementById(id);
  const schedule = get("schedule");
  const slots = get("slot-options");
  const filter = get("court-filter");
  const showUnavailable = get("show-unavailable");
  const book = get("book");
  const dialog = get("booking-dialog");
  const conflict = get("conflict");
  const chooseAlternative = get("choose-alternative");
  const account = get("my-bookings-dialog");
  const court = id => model.courts.find(item => item.id === id);
  const day = id => model.days.find(item => item.id === id);
  let dayId = model.days[0].id;
  let selected = null;
  let pending = null;
  let suggested = null;
  let accountTrigger = null;
  // Конкурентная бронь меняет только этот экран, не тестовый календарь администратора.
  const busy = new Set();
  const available = item => item.status === "free" && !busy.has(item.id);
  const currentSlots = () => model.slots(dayId).filter(item => !filter.value || item.courtId === filter.value);
  const savedBooking = () => {
    const id = model.booking();
    return id ? model.slots(id.split("/")[0]).find(item => item.id === id) : null;
  };

  function renderSummary() {
    get("chosen-day").textContent = day(dayId).date + " · 60 мин";
    get("chosen-time").textContent = selected
      ? court(selected.courtId).name + " · " + selected.time
      : currentSlots().some(available) ? "Выберите время" : "Нет свободных слотов";
    get("chosen-price").textContent = selected ? model.money(selected.price) : "";
    book.disabled = !selected;
  }

  function renderSlots() {
    const courts = model.courts.filter(item => !filter.value || item.id === filter.value);
    const rows = currentSlots();
    if (selected && !rows.some(item => item.id === selected.id && available(item))) selected = null;
    const total = rows.filter(available).length;
    const visible = showUnavailable.checked ? rows : rows.filter(available);
    const times = [...new Set(visible.map(item => item.time))];
    get("slot-count").textContent = "Свободных слотов: " + total;
    get("slots-empty").hidden = total > 0;
    slots.style.setProperty("--courts", courts.length);
    slots.hidden = visible.length === 0;
    slots.innerHTML = times.length ? `
      <div class="slots-head" aria-hidden="true">
        <span>Время</span>${courts.map(item => `<span>${item.name}</span>`).join("")}
      </div>
      ${times.map(time => `<div class="hour">
        <span class="at" aria-hidden="true">${time}</span>
        ${courts.map(c => {
          const item = visible.find(slot => slot.courtId === c.id && slot.time === time);
          return item ? slotMarkup(item) : '<span class="slot-gap" aria-hidden="true"></span>';
        }).join("")}
      </div>`).join("")}` : "";
    renderSummary();
  }

  function slotMarkup(item) {
    const free = available(item);
    const name = court(item.courtId).name;
    const label = free ? model.money(item.price) : item.status === "blocked" ? "Закрыт" : "Занято";
    return `<label class="slot">
      <input type="radio" name="slot" data-slot="${item.id}" value="${item.id}"
        aria-label="${item.time}–${item.end}, ${name}, ${free ? "свободно, " : ""}${label}"
        ${selected?.id === item.id ? "checked" : ""} ${free ? "" : "disabled"}>
      <span class="slot-time">${item.time}</span>
      <span class="slot-name">${name}</span>
      <span class="price">${label}</span>
      <svg class="icon" aria-hidden="true"><use href="#check"/></svg>
    </label>`;
  }

  function clearConflict() {
    suggested = null;
    conflict.hidden = true;
    chooseAlternative.hidden = true;
  }

  function selectSlot(item) {
    selected = item;
    clearConflict();
    renderSummary();
  }

  function resetSelection() {
    selected = null;
    clearConflict();
    renderSlots();
  }

  function showReceipt(item, moveFocus) {
    schedule.hidden = true;
    document.querySelector(".summary").hidden = true;
    document.querySelector(".receipt").hidden = false;
    get("receipt-details").textContent = [
      day(item.dayId).date, item.time + "–" + item.end, court(item.courtId).name
    ].join(" · ");
    get("receipt-price").textContent = model.money(item.price);
    if (moveFocus) get("receipt-title").focus();
  }

  function offerAlternative(item) {
    busy.add(item.id);
    selected = null;
    const availableSlots = currentSlots().filter(available);
    suggested = availableSlots.find(slot => slot.time >= item.time) || availableSlots[0] || null;
    renderSlots();
    const detail = `${court(item.courtId).name} на ${item.time} недоступен. ` + (suggested
      ? "Можно выбрать другое время ниже или воспользоваться предложенным вариантом."
      : "Выберите другой день или корт.");
    if (window.MiGOFeedback?.notice) {
      const notice = window.MiGOFeedback.notice({ kind:"warning", title:"Это время уже заняли", detail });
      notice.querySelector(".ui-feedback-title").id = "conflict-title";
      notice.querySelector(".ui-feedback-detail").id = "conflict-copy";
      get("conflict-notice").replaceChildren(notice);
    } else get("conflict-copy").textContent = detail;
    if (suggested) {
      chooseAlternative.textContent = `Выбрать ${suggested.time}, ${court(suggested.courtId).name.toLowerCase()}`;
    }
    chooseAlternative.hidden = !suggested;
    conflict.hidden = false;
    conflict.focus({ preventScroll: true });
    conflict.scrollIntoView({ block: "nearest" });
  }

  get("day-options").innerHTML = model.days.map(item => `
    <label class="day">
      <input type="radio" name="day" value="${item.id}" aria-label="${item.label}, ${item.date}"
        ${dayId === item.id ? "checked" : ""}>
      <span>${item.label}</span><b>${item.date.split(" ")[0]}</b>
    </label>`).join("");
  for (const item of model.courts) filter.add(new Option(item.name, item.id));
  get("day-options").addEventListener("change", event => {
    dayId = event.target.value;
    resetSelection();
  });
  filter.addEventListener("change", resetSelection);
  showUnavailable.addEventListener("change", renderSlots);
  slots.addEventListener("change", event => {
    const item = currentSlots().find(slot => slot.id === event.target.value);
    if (!item || !available(item)) return;
    selectSlot(item);
  });
  chooseAlternative.addEventListener("click", () => {
    const item = currentSlots().find(slot => slot.id === suggested?.id && available(slot));
    if (!item) return;
    const field = Array.from(slots.querySelectorAll("[data-slot]")).find(input => input.value === item.id);
    if (!field) return;
    field.checked = true;
    selectSlot(item);
    field.focus();
  });

  book.addEventListener("click", () => {
    if (!selected || dialog.open) return;
    pending = selected;
    get("confirm-date").textContent = day(pending.dayId).date;
    get("confirm-time").textContent = pending.time + "–" + pending.end;
    get("confirm-court").textContent = court(pending.courtId).name;
    get("confirm-price").textContent = model.money(pending.price);
    dialog.showModal();
  });
  get("dismiss").addEventListener("click", () => dialog.close());
  dialog.addEventListener("close", () => {
    if (!dialog.open) pending = null;
    if (document.activeElement === document.body && !book.disabled && !schedule.hidden) book.focus();
  });

  function finish(simulateConflict) {
    if (!dialog.open || !pending) return;
    const requested = pending;
    pending = null;
    const success = !simulateConflict && available(requested) && model.book(requested.id);
    dialog.close();
    if (success) {
      updatePageLocation();
      showReceipt(requested, true);
    } else offerAlternative(requested);
  }
  get("simulate-conflict").addEventListener("click", () => finish(true));
  get("confirm").addEventListener("click", () => finish(false));

  for (const trigger of [get("my-bookings-link"), get("open-bookings")]) {
    trigger.addEventListener("click", () => {
      if (account.open) return;
      accountTrigger = trigger;
      const saved = savedBooking();
      get("my-bookings-empty").hidden = !!saved;
      get("my-bookings-record").hidden = !saved;
      if (saved) {
        get("my-bookings-date").textContent = day(saved.dayId).date;
        get("my-bookings-time").textContent = saved.time + "–" + saved.end;
        get("my-bookings-court").textContent = court(saved.courtId).name;
      }
      account.showModal();
    });
  }
  account.addEventListener("close", () => {
    accountTrigger?.focus();
    accountTrigger = null;
  });

  // Ссылка несёт только идентификатор синтетического слота и оформление, без авторизации или контактов.
  function updatePageLocation() {
    const { theme, host } = document.documentElement.dataset;
    const reset = new URL("player.html", location.href);
    reset.searchParams.set("theme", theme);
    reset.searchParams.set("host", host);
    get("new-demo").href = reset.href;
    const saved = model.booking();
    if (saved) {
      reset.searchParams.set("demoBooking", saved);
      try { history.replaceState(null, "", reset.href); } catch { /* file/WebView: адрес не нужен для локального режима */ }
    }
  }
  for (const picker of document.querySelectorAll("[data-theme-picker], [data-host-picker]")) {
    picker.addEventListener("change", updatePageLocation);
  }
  updatePageLocation();
  const saved = savedBooking();
  if (saved) showReceipt(saved, false);
  else renderSlots();
  window.MiGOPickers?.enhance();
})();
