(() => {
  "use strict";

  const themes = new Set(["court", "night", "soft"]);
  const params = new URLSearchParams(location.search);
  const money = new Intl.NumberFormat("ru-RU", { style: "currency", currency: "RUB", maximumFractionDigits: 0 });
  const bookings = Object.freeze([
    { group: "upcoming", id: "MG-DEMO-05", court: 1, time: "5 января · 18:00–19:00", amount: 1800,
      booking: ["Подтверждена", "good"], payment: ["Оплачено", "good"], refund: ["Нет", ""], receipt: "Выдан" },
    { group: "upcoming", id: "MG-DEMO-08", court: 2, time: "8 января · 12:00–13:00", amount: 1500,
      booking: ["Удерживается", "warn"], payment: ["Ожидаем оплату", "warn"], refund: ["Нет", ""], receipt: "Не выпущен" },
    { group: "history", id: "MG-DEMO-21", court: 1, time: "21 декабря · 16:00–17:00", amount: 1700,
      booking: ["Отменена", ""], payment: ["Оплата получена", "good"], refund: ["На проверке", "warn"], receipt: "Чек оплаты выдан" },
    { group: "history", id: "MG-DEMO-19", court: 3, time: "19 декабря · 10:00–11:00", amount: 1500,
      booking: ["Срок истёк", ""], payment: ["Не подтверждено", "warn"], refund: ["Нет", ""], receipt: "Не выпущен" },
  ]);
  const theme = document.querySelector("#theme");
  const scenario = document.querySelector("#example");
  const records = document.querySelector("#records");
  const notice = document.querySelector("#notice");
  const template = document.querySelector("#record-template");
  const details = document.querySelector("#details");
  let opener;

  function setTheme(value) {
    const selected = themes.has(value) ? value : "court";
    document.documentElement.dataset.theme = selected;
    theme.value = selected;
    document.querySelectorAll("a[data-with-theme]").forEach(link => {
      const url = new URL(link.href);
      url.searchParams.set("theme", selected);
      link.href = url;
    });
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
    document.querySelector("#details-title").textContent = booking.id + " · Корт " + booking.court;
    document.querySelector("#details-time").textContent = booking.time + " по времени площадки";
    const data = document.querySelector("#details-data");
    data.replaceChildren();
    pair(data, "Сумма брони", money.format(booking.amount));
    states(data, booking);
    pair(data, "Чек", booking.receipt);
    details.showModal();
  }

  function render() {
    const view = document.querySelector("input[name=view]:checked").value;
    records.replaceChildren();
    const message = scenario.value === "empty" ? (view === "upcoming" ? "Нет предстоящих броней" : "История пока пуста")
      : scenario.value === "unavailable" ? "Список не загрузился. Наличие броней неизвестно."
      : "";
    notice.textContent = message;
    const selected = message ? [] : bookings.filter(b => b.group === view);
    selected.forEach(booking => {
      const card = template.content.cloneNode(true);
      card.querySelector(".reference").textContent = booking.id;
      card.querySelector("h3").textContent = "Корт " + booking.court;
      card.querySelector(".time").textContent = booking.time;
      card.querySelector(".price").textContent = money.format(booking.amount);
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
  theme.addEventListener("change", () => setTheme(theme.value));
  scenario.addEventListener("change", render);
  document.querySelector(".views").addEventListener("change", render);
  setTheme(params.get("theme"));
  render();
})();
