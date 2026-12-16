/* Local synthetic calendar: the same days, courts and price facts on both screens. */
(() => {
  "use strict";
  const days = Object.freeze([
    { id:"2026-12-19",label:"Сб",date:"19 декабря" },
    { id:"2026-12-20",label:"Вс",date:"20 декабря" },
    { id:"2026-12-21",label:"Пн",date:"21 декабря" },
    { id:"2026-12-22",label:"Вт",date:"22 декабря" },
    { id:"2026-12-23",label:"Ср",date:"23 декабря" },
  ].map(Object.freeze));
  const courts = Object.freeze([
    { id:"court-1",name:"Корт 1",detail:"Крытый · центральный" },
    { id:"court-2",name:"Корт 2",detail:"Крытый · у окна" },
    { id:"court-3",name:"Корт 3",detail:"Крытый · мягкое покрытие" },
  ].map(Object.freeze));
  const examples = [[0,1,0,0,2,1,0,1],[1,0,0,1,0,1,0,2],[0,2,1,0,0,0,1,0]];
  const timeAt = h => String(h).padStart(2,"0")+":00";
  let booked = null;
  function slots(dayId) {
    const d = days.findIndex(day => day.id === dayId);
    if (d < 0) return [];
    const result = [];
    for (let h = 0; h < 8; h++) {
      courts.forEach((court,c) => {
        const type = examples[c][(h + d) % 8];
        const id = dayId + "/" + court.id + "/" + timeAt(h+10);
        const isDemo = id === booked;
        const status = isDemo ? "booked" : ["free","booked","blocked"][type];
        result.push(Object.freeze({
          id,
          dayId, courtId:court.id, time:timeAt(h+10), end:timeAt(h+11),
          price:(h >= 5 ? 1900 : 1500) + (c === 0 ? 300 : 0),
          status, paid:!isDemo && status === "booked" && ((h+c+d) % 3 !== 0),
          guest:isDemo ? "Игрок (демо)" : status === "booked" ? "Игрок " + String(1+h*3+c).padStart(2,"0") : "",
        }));
      });
    }
    return Object.freeze(result);
  }
  const format = new Intl.NumberFormat("ru-RU");


  const themes = new Set(["court","night","soft"]);
  const hosts = new Set(["web","telegram","max"]);
  const params = new URLSearchParams(location.search);
  function freeSlot(id) {
    if (typeof id !== "string" || id.length !== 24) return false;
    return slots(id.split("/")[0]).some(slot => slot.id === id && slot.status === "free");
  }
  if (freeSlot(params.get("demoBooking"))) booked = params.get("demoBooking");
  function updateLinks() {
    const theme = document.documentElement.dataset.theme || "court";
    document.querySelectorAll("a[data-surface-link]").forEach(link => {
      const url = new URL(link.getAttribute("href"), location.href);
      url.searchParams.set("theme",theme);
      if (booked) url.searchParams.set("demoBooking",booked);
      else url.searchParams.delete("demoBooking");
      link.href = url.href;
    });
  }
  window.MiGO = Object.freeze({
    days,courts,slots,money:value => format.format(value)+" ₽",
    booking:() => booked,
    book(id) {
      if (booked || !freeSlot(id)) return false;
      booked = id;
      updateLinks();
      return true;
    }
  });
  let theme = params.get("theme");
  if (!themes.has(theme)) {
    try { theme = sessionStorage.getItem("migo-preview-theme"); } catch { /* file/WebView fallback */ }
  }
  function pickTheme(value, persist=false) {
    const theme = themes.has(value) ? value : "court";
    document.documentElement.dataset.theme = theme;
    document.querySelectorAll("[data-theme-picker]").forEach(picker => { picker.value = theme; });
    updateLinks();
    if (persist) {
      try { sessionStorage.setItem("migo-preview-theme",theme); } catch { /* theme is still shown */ }
    }
  }
  function pickHost(value) {
    const host = hosts.has(value) ? value : "web";
    document.documentElement.dataset.host = host;
    document.querySelectorAll("[data-host-picker]").forEach(picker => { picker.value = host; });
  }
  pickTheme(theme);
  pickHost(params.get("host"));
  document.querySelectorAll("[data-theme-picker]").forEach(picker => {
    picker.addEventListener("change", () => pickTheme(picker.value,true));
  });
  document.querySelectorAll("[data-host-picker]").forEach(picker => {
    picker.addEventListener("change", () => pickHost(picker.value));
  });
})();
