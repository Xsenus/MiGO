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
  const priceIncrease = 300;
  const neededQuote = new Set();
  const claimedElsewhere = new Set();
  let booked = null;

  // Одна подтверждённая запись в памяти. Ссылка несёт лишь синтетический слот и вариант цены.
  function receiptFor(slot, version, source) {
    return Object.freeze({
      id:slot.id, price:slot.basePrice + (version === "v2" ? priceIncrease : 0),
      reference:"MG-" + slot.dayId.slice(-2) + "-" + slot.courtId.slice(-1) + "-" + slot.time.replace(":",""),
      source, version, dayId:slot.dayId, courtId:slot.courtId,
      time:slot.time, end:slot.end, duration:slot.duration, paid:false
    });
  }
  function slots(dayId) {
    const d = days.findIndex(day => day.id === dayId);
    if (d < 0) return [];
    const result = [];
    for (let h = 0; h < 8; h++) {
      courts.forEach((court,c) => {
        const type = examples[c][(h + d) % 8];
        const id = dayId + "/" + court.id + "/" + timeAt(h+10);
        const isDemo = id === booked?.id, isClaimed = claimedElsewhere.has(id);
        const basePrice = (h >= 5 ? 1900 : 1500) + (c === 0 ? 300 : 0);
        const status = isDemo || isClaimed ? "booked" : ["free","booked","blocked"][type];
        result.push(Object.freeze({
          id,
          dayId, courtId:court.id, time:timeAt(h+10), end:timeAt(h+11),
          basePrice, price:isDemo ? booked.price : basePrice + (neededQuote.has(id) ? priceIncrease : 0),
          duration:60, reference:isDemo ? booked.reference : null,
          status, paid:!isDemo && !isClaimed && status === "booked" && ((h+c+d) % 3 !== 0),
          guest:isDemo ? "Игрок (демо)" : isClaimed ? "Другой игрок (демо)" :
            status === "booked" ? "Игрок " + String(1+h*3+c).padStart(2,"0") : "",
        }));
      });
    }
    return Object.freeze(result);
  }
  const format = new Intl.NumberFormat("ru-RU");


  const themes = new Set(["court","night","soft"]);
  const hosts = new Set(["web","telegram","max"]);
  const params = new URLSearchParams(location.search);
  function findSlot(id) {
    if (typeof id !== "string" || id.length !== 24) return null;
    return slots(id.split("/")[0]).find(slot => slot.id === id) || null;
  }
  const handoff = findSlot(params.get("demoBooking")), encodedVersion = params.get("demoQuote");
  const encodedSource = params.get("demoFrom");
  const handoffKeys = ["demoBooking", "demoQuote", "demoFrom"];
  if (handoffKeys.every(key => params.getAll(key).length <= 1) &&
      handoff?.status === "free" &&
      (encodedVersion === null || encodedVersion === "v1" || encodedVersion === "v2") &&
      (encodedSource === null || encodedSource === "player" || encodedSource === "admin")) {
    booked = receiptFor(handoff, encodedVersion || "v1", encodedSource || "player");
  }
  function updateLinks() {
    const theme = document.documentElement.dataset.theme || "court";
    document.querySelectorAll("a[data-surface-link]").forEach(link => {
      const url = new URL(link.getAttribute("href"), location.href);
      url.searchParams.set("theme",theme);
      if (booked) {
        url.searchParams.set("demoBooking",booked.id);
        url.searchParams.set("demoQuote",booked.version);
        url.searchParams.set("demoFrom",booked.source);
      } else {
        for (const key of handoffKeys) url.searchParams.delete(key);
      }
      link.href = url.href;
    });
  }
  window.MiGO = Object.freeze({
    days,courts,slots,money:value => format.format(value)+" ₽",
    booking:() => booked?.id || null,
    receipt:() => booked,
    entryChoice() {
      const choices = params.getAll("demoPick");
      const slot = choices.length === 1 ? findSlot(choices[0]) : null;
      return { requested: choices.length > 0, slot: slot?.status === "free" ? slot : null };
    },
    book(id, {quotedPrice, revised=false, conflict=false, source="player"} = {}) {
      if (booked) return {outcome:"unavailable"};
      const slot = findSlot(id);
      if (!slot || slot.status === "blocked") return {outcome:"unavailable"};
      if (slot.status !== "free" || conflict) {
        if (conflict && slot.status === "free") claimedElsewhere.add(id);
        return {outcome:"conflict"};
      }
      if (revised) neededQuote.add(id);
      const version = neededQuote.has(id) ? "v2" : "v1";
      const candidate = receiptFor(slot,version,source === "admin" ? "admin" : "player");
      if (quotedPrice !== candidate.price) return {outcome:"price-changed",price:candidate.price};
      booked = candidate;
      updateLinks();
      return {outcome:"booked",price:booked.price,booking:booked};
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
