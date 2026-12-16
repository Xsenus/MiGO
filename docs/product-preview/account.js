(() => {
  "use strict";

  const model = window.MiGO;
  const saved = model.receipt();
  const savedFinance = saved && model.finance(saved);
  // Не создаём вторую бронь: кабинет читает тот же снимок демозаписи.
  const fromReceipt = saved && Object.freeze({
    group: saved.state === "cancelled" ? "history" : "upcoming", id: saved.reference, fromReceipt: true,
    court: model.courts.find(court => court.id === saved.courtId).name,
    time: model.days.find(day => day.id === saved.dayId).date + " · " + saved.time + "–" + saved.end,
    duration: saved.duration, amount: saved.price,
    booking: saved.state === "cancelled" ? ["Отменена в демо", ""]
      : saved.id !== saved.originalId ? ["Перенесена в демо", "good"] : ["Подтверждена в демо", "good"],
    payment: [savedFinance.payment, saved.paid ? "good" : "warn"],
    refund: [savedFinance.refund, ["requested", "manual"].includes(saved.refund) ? "warn" : saved.refund === "confirmed" ? "good" : ""],
    receipt: savedFinance.receipt,
  });
  const bookings = Object.freeze([
    { group: "upcoming", id: "MG-DEMO-05", court: "Корт 1", time: "5 января · 18:00–19:00", amount: 1800,
      booking: ["Подтверждена", "good"], payment: ["Оплачено", "good"], refund: ["Нет", ""], receipt: "Выдан" },
    { group: "upcoming", id: "MG-DEMO-08", court: "Корт 2", time: "8 января · 12:00–13:00", amount: 1500,
      booking: ["Удерживается", "warn"], payment: ["Ожидаем оплату", "warn"], refund: ["Нет", ""], receipt: "Не выпущен" },
    { group: "history", id: "MG-DEMO-21", court: "Корт 1", time: "21 декабря · 16:00–17:00", amount: 1700,
      booking: ["Отменена", ""], payment: ["Оплата получена", "good"], refund: ["На проверке", "warn"], receipt: "Чек оплаты выдан" },
    { group: "history", id: "MG-DEMO-19", court: "Корт 3", time: "19 декабря · 10:00–11:00", amount: 1500,
      booking: ["Срок истёк", ""], payment: ["Не подтверждено", "warn"], refund: ["Нет", ""], receipt: "Не выпущен" },
  ]);
  const scenario = document.querySelector("#example");
  const records = document.querySelector("#records");
  const notice = document.querySelector("#notice");
  const template = document.querySelector("#record-template");
  const details = document.querySelector("#details");
  const retryArea = document.querySelector("#retry-area");
  const retry = document.querySelector("#retry-bookings");
  let opener;
  let viewState = { kind: "ready", rows: [] };
  let mode = "normal";
  let failNextRead = false;
  let readNumber = 0;

  function load({ fromRetry = false } = {}) {
    const currentRead = ++readNumber;
    const requestedMode = mode;
    const shouldFail = failNextRead;
    failNextRead = false;
    viewState = { kind: "loading", fromRetry };
    render();

    // Короткая отложенная выдача даёт видимое состояние загрузки. Никакой сети.
    setTimeout(() => {
      if (currentRead !== readNumber) return;
      viewState = shouldFail
        ? { kind: "error" }
        : {
            kind: "ready",
            rows: requestedMode === "empty" ? [] : [...(fromReceipt ? [fromReceipt] : []), ...bookings],
          };
      if (fromRetry && document.activeElement === retry) {
        document.querySelector("#board-title").focus();
      }
      render();
    }, 180);
  }

  function pair(list, key, value, tone = "") {
    const group = document.createElement("div");
    const term = document.createElement("dt");
    const description = document.createElement("dd");
    term.textContent = key;
    description.textContent = value;
    description.dataset.tone = tone;
    group.append(term, description);
    list.append(group);
  }

  function states(list, booking) {
    // Отмена брони никогда не изображается как успешно выполненный возврат.
    pair(list, "Бронь", ...booking.booking);
    pair(list, "Оплата", ...booking.payment);
    pair(list, "Возврат", ...booking.refund);
  }

  function openDetails(booking, button) {
    opener = button;
    document.querySelector("#details-title").textContent = booking.id + " · " + booking.court;
    document.querySelector("#details-time").textContent = booking.time + " по времени площадки";
    const data = document.querySelector("#details-data");
    data.replaceChildren();
    if (booking.duration) pair(data, "Длительность", booking.duration + " мин");
    pair(data, "Сумма брони", model.money(booking.amount));
    states(data, booking);
    pair(data, "Чек", booking.receipt);
    details.showModal();
  }

  function render() {
    const view = document.querySelector("input[name=view]:checked").value;
    records.replaceChildren();
    const selected = viewState.kind === "ready" ? viewState.rows.filter(booking => booking.group === view) : [];
    const loading = viewState.kind === "loading";
    const error = viewState.kind === "error";
    const message = loading ? "Загружаем брони…"
      : error ? "Список не загрузился. Наличие броней неизвестно."
      : selected.length ? ""
      : view === "upcoming" ? "Нет предстоящих броней" : "История пока пуста";
    notice.textContent = message;
    records.setAttribute("aria-busy", String(loading));
    retryArea.hidden = !(error || (loading && viewState.fromRetry));
    retry.setAttribute("aria-disabled", String(!error));
    selected.forEach(booking => {
      const card = template.content.cloneNode(true);
      card.querySelector(".reference").textContent = booking.id;
      card.querySelector(".from-receipt").hidden = !booking.fromReceipt;
      card.querySelector("h3").textContent = booking.court;
      card.querySelector(".time").textContent = booking.time;
      card.querySelector(".price").textContent = model.money(booking.amount);
      states(card.querySelector(".record-states"), booking);
      const button = card.querySelector(".details-button");
      button.setAttribute("aria-label", "Подробнее о брони " + booking.id);
      button.addEventListener("click", () => openDetails(booking, button));
      records.append(card);
    });
  }

  details.addEventListener("close", () => {
    if (opener?.isConnected) opener.focus();
  });
  scenario.addEventListener("change", () => {
    mode = scenario.value === "empty" ? "empty" : "normal";
    failNextRead = scenario.value === "unavailable";
    load();
  });
  retry.addEventListener("click", () => {
    if (viewState.kind === "error") load({ fromRetry: true });
  });
  document.querySelector(".views").addEventListener("change", render);
  if (fromReceipt?.group === "history") document.querySelector('input[name=view][value=history]').checked = true;
  load();
})();
