/* One offline demo booking. Dates, prices and unavailable courts come from the shared fixture. */
(() => {
  "use strict";
  const model = window.MiGO;
  const get = id => document.getElementById(id);
  const schedule = get("schedule");
  const slots = get("slot-options");
  const filter = get("court-filter");
  const book = get("book");
  const dialog = get("booking-dialog");
  const conflict = get("conflict");
  const court = id => model.courts.find(item => item.id === id);
  const day = id => model.days.find(item => item.id === id);
  let dayId = model.days[0].id;
  let selected = null;
  let pending = null;
  // Конкурентная бронь меняет только этот экран, не тестовый календарь администратора.
  const busy = new Set();
  const available = item => item.status === "free" && !busy.has(item.id);

  function renderSummary() {
    get("chosen-day").textContent = day(dayId).date + " · 60 минут";
    get("chosen-time").textContent = selected
      ? court(selected.courtId).name + " · " + selected.time
      : "Нет свободного времени";
    get("chosen-price").textContent = selected ? model.money(selected.price) : "";
    book.disabled = !selected;
  }

  function renderSlots(preferredTime) {
    const courts = model.courts.filter(item => !filter.value || item.id === filter.value);
    const rows = model.slots(dayId).filter(item => !filter.value || item.courtId === filter.value);
    const times = [...new Set(rows.map(item => item.time))];
    const options = rows.filter(available);
    selected = options.find(item => item.id === selected?.id)
      || options.find(item => item.time >= preferredTime) || options[0] || null;
    slots.style.setProperty("--courts", courts.length);
    slots.innerHTML = `
      <div class="slots-head" aria-hidden="true">
        <span>Время</span>${courts.map(item => `<span>${item.name}</span>`).join("")}
      </div>
      ${times.map(time => `<div class="hour">
        <span class="at" aria-hidden="true">${time}</span>
        ${rows.filter(item => item.time === time).map(slotMarkup).join("")}
      </div>`).join("")}`;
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

  function showReceipt(item, moveFocus) {
    schedule.hidden = true;
    document.querySelector(".summary").hidden = true;
    document.querySelector(".receipt").hidden = false;
    get("receipt-details").textContent = [
      day(item.dayId).date, item.time + "–" + item.end, court(item.courtId).name, model.money(item.price)
    ].join(" · ");
    if (moveFocus) get("receipt-title").focus();
  }

  function offerAlternative(item) {
    busy.add(item.id);
    renderSlots(item.time);
    conflict.textContent = `${court(item.courtId).name} на ${item.time} уже занят. ` + (selected
      ? `Предлагаем: ${court(selected.courtId).name}, ${selected.time}. Проверь выбор.`
      : "Выбери другой корт или день.");
    conflict.hidden = false;
    conflict.focus();
    conflict.scrollIntoView({ block: "start" });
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
    conflict.hidden = true;
    renderSlots();
  });
  filter.addEventListener("change", () => {
    conflict.hidden = true;
    renderSlots(selected?.time);
  });
  slots.addEventListener("change", event => {
    const item = model.slots(dayId).find(slot => slot.id === event.target.value);
    if (!item || !available(item)) return;
    selected = item;
    conflict.hidden = true;
    renderSummary();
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
    if (success) showReceipt(requested, true);
    else offerAlternative(requested);
  }
  get("simulate-conflict").addEventListener("click", () => finish(true));
  get("confirm").addEventListener("click", () => finish(false));

  // Сброс примера сохраняет оформление и размер, но сбрасывает единственную демо-запись.
  function updateReset() {
    const { theme, host } = document.documentElement.dataset;
    const reset = new URL("player.html", location.href);
    reset.searchParams.set("theme", theme);
    reset.searchParams.set("host", host);
    get("new-demo").href = reset.href;
  }
  for (const picker of document.querySelectorAll("[data-theme-picker], [data-host-picker]")) {
    picker.addEventListener("change", updateReset);
  }
  updateReset();
  const saved = model.booking();
  if (saved) {
    const item = model.slots(saved.split("/")[0]).find(slot => slot.id === saved);
    showReceipt(item, false);
  } else renderSlots();
})();
