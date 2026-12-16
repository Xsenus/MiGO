/* One offline demo booking. No messages, money or real court reservations. */
(() => {
  "use strict";
  const model = window.MiGO;
  const get = id => document.getElementById(id);
  const schedule = get("schedule");
  const slots = get("slot-options");
  const entryFeedback = get("entry-feedback");
  const filter = get("court-filter");
  const showUnavailable = get("show-unavailable");
  const book = get("book");
  const dialog = get("booking-dialog");
  const confirm = get("confirm");
  const priceScenario = get("simulate-price-change");
  const quoteWarning = get("quote-warning");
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
  const available = item => item.status === "free";
  const currentSlots = () => model.slots(dayId).filter(item => !filter.value || item.courtId === filter.value);
  const amount = value => model.money(value);
  const duration = item => item.duration + " мин";

  function renderSummary() {
    get("chosen-day").textContent = day(dayId).date + (selected ? " · " + duration(selected) : "");
    get("chosen-time").textContent = selected
      ? court(selected.courtId).name + " · " + selected.time
      : currentSlots().some(available) ? "Выберите время" : "Нет свободных слотов";
    get("chosen-price").textContent = selected ? model.money(selected.price) : "";
    book.disabled = !selected;
  }

  function renderSlots() {
    const courts = model.courts.filter(item => !filter.value || item.id === filter.value);
    const rows = currentSlots();
    if (selected) selected = rows.find(item => item.id === selected.id && available(item)) || null;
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
    entryFeedback.textContent = "";
    clearConflict();
    renderSummary();
  }

  function resetSelection() {
    selected = null;
    entryFeedback.textContent = "";
    clearConflict();
    renderSlots();
  }

  function showReceipt(item, moveFocus) {
    schedule.hidden = true;
    document.querySelector(".summary").hidden = true;
    document.querySelector(".receipt").hidden = false;
    const cancelled = item.state === "cancelled";
    const stamp = get("receipt-stamp");
    stamp.dataset.state = item.state;
    stamp.querySelector("use").setAttribute("href", cancelled ? "#cancel" : "#check");
    get("receipt-title").textContent = cancelled ? "Запись отменена в демо"
      : item.id !== item.originalId ? "Запись перенесена в демо" : "Запись создана в демо";
    get("receipt-details").textContent = [
      day(item.dayId).date, item.time + "–" + item.end, duration(item), court(item.courtId).name
    ].join(" · ");
    get("receipt-price").textContent = amount(item.price);
    get("receipt-reference").textContent = item.reference;
    const values = model.finance(item);
    for (const [key, value] of Object.entries({payment:values.payment, refund:values.refund, check:values.receipt})) {
      get("receipt-test-" + key).hidden = !item.paid;
      get("receipt-" + key).textContent = value;
    }
    get("receipt-refund").dataset.tone = values.refundTone;
    if (moveFocus) get("receipt-title").focus();
  }

  function offerAlternative(item, outcome) {
    selected = null;
    const availableSlots = currentSlots().filter(available);
    suggested = availableSlots.find(slot => slot.time >= item.time) || availableSlots[0] || null;
    renderSlots();
    const detail = `${court(item.courtId).name} на ${item.time} недоступен. ` + (suggested
      ? "Можно выбрать другое время ниже или воспользоваться предложенным вариантом."
      : "Выберите другой день или корт.");
    const title = outcome === "conflict" ? "Это время уже заняли" : "Это время больше недоступно";
    if (window.MiGOFeedback?.notice) {
      const notice = window.MiGOFeedback.notice({ kind:"warning", title, detail });
      notice.querySelector(".ui-feedback-title").id = "conflict-title";
      notice.querySelector(".ui-feedback-detail").id = "conflict-copy";
      get("conflict-notice").replaceChildren(notice);
    } else {
      get("conflict-title").textContent = title;
      get("conflict-copy").textContent = detail;
    }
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

  function showReview() {
    const { slot, quotedPrice, previousPrice } = pending;
    const revised = previousPrice !== null;
    get("confirm-date").textContent = day(slot.dayId).date;
    get("confirm-time").textContent = slot.time + "–" + slot.end;
    get("confirm-duration").textContent = duration(slot);
    get("confirm-court").textContent = court(slot.courtId).name;
    get("confirm-price").textContent = amount(quotedPrice);
    quoteWarning.hidden = !revised;
    priceScenario.disabled = revised;
    confirm.textContent = revised
      ? `Подтвердить за ${amount(quotedPrice)}`
      : "Подтвердить демозапись";
    if (revised) {
      get("quote-old-price").textContent = amount(previousPrice);
      get("quote-new-price").textContent = amount(quotedPrice);
    }
    if (revised) confirm.setAttribute("aria-describedby", "quote-warning-copy");
    else confirm.removeAttribute("aria-describedby");
  }

  book.addEventListener("click", () => {
    if (!selected || dialog.open) return;
    const slot = currentSlots().find(item => item.id === selected.id && available(item));
    if (!slot) {
      offerAlternative(selected, "unavailable");
      return;
    }
    pending = { slot, quotedPrice:slot.price, previousPrice:slot.price === slot.basePrice ? null : slot.basePrice };
    showReview();
    dialog.showModal();
    get("confirm-title").focus({preventScroll:true});
  });
  for (const close of [get("dismiss"), get("review-back")]) {
    close.addEventListener("click", () => dialog.close());
  }
  dialog.addEventListener("close", () => {
    if (!dialog.open) pending = null;
    if (document.activeElement === document.body && !book.disabled && !schedule.hidden) book.focus();
  });

  function presentUpdatedQuote(price) {
    if (!pending || !Number.isSafeInteger(price) || price === pending.quotedPrice) return;
    pending = { ...pending, previousPrice:pending.quotedPrice, quotedPrice:price };
    renderSlots();
    showReview();
    quoteWarning.focus({preventScroll:true});
    quoteWarning.scrollIntoView({block:"nearest"});
  }

  function unavailable(requested, outcome) {
    pending = null;
    dialog.close();
    offerAlternative(requested, outcome);
  }

  priceScenario.addEventListener("click", () => {
    if (!dialog.open || !pending || pending.previousPrice !== null) return;
    const { slot, quotedPrice } = pending;
    // Симуляция использует прежнюю котировку, поэтому только показывает новую, не создавая бронь.
    const result = model.book(slot.id, { quotedPrice, revised:true });
    if (result.outcome === "price-changed") presentUpdatedQuote(result.price);
    else if (result.outcome === "conflict" || result.outcome === "unavailable") unavailable(slot, result.outcome);
  });

  get("simulate-conflict").addEventListener("click", () => {
    if (!dialog.open || !pending) return;
    const { slot, quotedPrice } = pending;
    const result = model.book(slot.id, { quotedPrice, conflict:true });
    unavailable(slot, result.outcome);
  });

  confirm.addEventListener("click", () => {
    if (!dialog.open || !pending) return;
    const { slot, quotedPrice, previousPrice } = pending;
    const result = model.book(slot.id, { quotedPrice, revised:previousPrice !== null });
    if (result.outcome === "price-changed") {
      presentUpdatedQuote(result.price);
      return;
    }
    if (result.outcome !== "booked") {
      unavailable(slot, result.outcome);
      return;
    }
    pending = null;
    dialog.close();
    updatePageLocation();
    showReceipt(result.booking, true);
  });

  for (const trigger of [get("my-bookings-link"), get("open-bookings")]) {
    trigger.addEventListener("click", () => {
      if (account.open) return;
      accountTrigger = trigger;
      const saved = model.receipt();
      get("my-bookings-empty").hidden = !!saved;
      get("my-bookings-record").hidden = !saved;
      if (saved) {
        get("my-bookings-date").textContent = day(saved.dayId).date;
        get("my-bookings-time").textContent = saved.time + "–" + saved.end;
        get("my-bookings-court").textContent = court(saved.courtId).name;
        get("my-bookings-duration").textContent = duration(saved);
        get("my-bookings-price").textContent = amount(saved.price);
        get("my-bookings-reference").textContent = saved.reference;
        const values = model.finance(saved);
        get("summary-test-payment").hidden = !saved.paid;
        get("summary-test-refund").hidden = !saved.paid;
        get("summary-payment").textContent = values.payment;
        get("summary-refund").textContent = values.refund;
        get("summary-refund").dataset.tone = values.refundTone;
      }
      account.showModal();
    });
  }
  account.addEventListener("close", () => {
    accountTrigger?.focus();
    accountTrigger = null;
  });

  // В ссылке только демонстрационный слот, вариант цены, источник и оформление, без контактов.
  function updatePageLocation() {
    const { theme, host } = document.documentElement.dataset;
    const reset = new URL("player.html", location.href);
    reset.searchParams.set("theme", theme);
    reset.searchParams.set("host", host);
    get("new-demo").href = reset.href;
    const saved = model.receipt();
    if (saved) {
      try { history.replaceState(null, "", model.writeHandoff(reset).href); } catch { /* file/WebView: адрес не нужен для локального режима */ }
    }
  }
  for (const picker of document.querySelectorAll("[data-theme-picker], [data-host-picker]")) {
    picker.addEventListener("change", updatePageLocation);
  }
  updatePageLocation();
  const saved = model.receipt();
  if (saved) showReceipt(saved, false);
  else {
    const choice = model.entryChoice();
    if (choice.slot) {
      // При переходе с витрины это черновик, не удержание или запись.
      dayId = choice.slot.dayId;
      filter.value = choice.slot.courtId;
      get("day-options").querySelector('input[value="' + dayId + '"]').checked = true;
      selectSlot(choice.slot);
    } else if (choice.requested) {
      entryFeedback.textContent = "Этот слот сейчас недоступен. Выберите другое время.";
    }
    renderSlots();
  }
  window.MiGOPickers?.enhance();
})();
