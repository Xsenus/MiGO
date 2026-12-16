(() => {
  "use strict";

  const model = window.MiGO;
  const get = id => document.getElementById(id);
  const day = get("day");
  const court = get("court");
  const scenario = get("scenario");
  const feedback = get("feedback");
  const schedule = get("schedule");
  const list = get("slots");
  const recovery = get("recovery");
  const retry = get("retry-schedule");
  const template = get("slot-template");
  let loadNumber = 0;
  let failed = false;
  let emptySelection = null;

  const shortDate = new Intl.DateTimeFormat("ru-RU", { day:"numeric", month:"short", timeZone:"UTC" });
  for (const item of model.days) day.add(new Option(item.label + ", " + shortDate.format(new Date(item.id)), item.id));
  for (const item of model.courts) court.add(new Option(item.name, item.id));

  function card(slot, { theme, courtName }) {
    const item = template.content.cloneNode(true);
    const row = item.querySelector("li");
    const action = item.querySelector(".slot-action");
    const times = slot.time + "–" + slot.end;
    const available = slot.status === "free";
    row.dataset.kind = slot.status;
    item.querySelector(".slot-time").textContent = times;
    item.querySelector(".slot-state").textContent = available ? "Свободно" : slot.status === "blocked" ? "Закрыт" : "Занято";
    if (!available) {
      action.remove();
      return item;
    }
    item.querySelector(".slot-price").textContent = model.money(slot.price);
    // Передаём выбор, не бронь и не цену. Форма прочитает этот слот из того же календаря.
    const next = new URL("player.html", location.href);
    next.searchParams.set("theme", theme);
    next.searchParams.set("demoPick", slot.id);
    next.hash = "schedule";
    action.href = next.href;
    action.setAttribute("aria-label", "Выбрать " + times + ", " + courtName);
    return item;
  }

  function load({ simulateFailure = false, fromRetry = false } = {}) {
    const thisLoad = ++loadNumber;
    failed = false;
    const context = { date: day.value, court: court.value, empty: emptySelection === day.value + "/" + court.value };
    list.replaceChildren();
    feedback.textContent = "Загружаем расписание…";
    schedule.setAttribute("aria-busy", "true");
    recovery.hidden = !fromRetry;
    retry.setAttribute("aria-disabled", "true");

    // Сообщения и ответы существуют только в демонстрационном контроллере.
    setTimeout(() => {
      if (thisLoad !== loadNumber) return;
      schedule.setAttribute("aria-busy", "false");
      failed = simulateFailure;
      if (fromRetry && !failed && document.activeElement === retry) get("availability").focus();
      recovery.hidden = !failed;
      retry.setAttribute("aria-disabled", String(!failed));
      if (failed) {
        feedback.textContent = "Расписание не загрузилось. Доступность кортов неизвестна.";
        return;
      }
      const rows = context.empty ? []
        : model.slots(context.date).filter(slot => slot.courtId === context.court);
      const free = rows.filter(slot => slot.status === "free").length;
      feedback.textContent = free ? "Свободных слотов: " + free
        : "На эту дату свободных слотов нет. Выберите другой день или корт.";
      const courtName = model.courts.find(item => item.id === context.court).name;
      const theme = document.documentElement.dataset.theme;
      for (const slot of rows) list.append(card(slot, { theme, courtName }));
    }, 180);
  }

  retry.addEventListener("click", () => {
    if (failed) load({ fromRetry: true });
  });
  for (const control of [day, court]) control.addEventListener("change", () => load());
  scenario.addEventListener("change", () => {
    emptySelection = scenario.value === "empty" ? day.value + "/" + court.value : null;
    load({ simulateFailure: scenario.value === "error" });
  });
  get("theme").addEventListener("change", () => {
    // Тема меняет ссылки, но не повторяет чтение и не сбрасывает отказ.
    const theme = document.documentElement.dataset.theme;
    list.querySelectorAll("a").forEach(link => {
      const url = new URL(link.href);
      url.searchParams.set("theme", theme);
      link.href = url.href;
    });
  });
  load();
})();
