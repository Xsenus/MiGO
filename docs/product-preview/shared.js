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
      id:slot.id, originalId:slot.id, state:"confirmed", revision:1, price:slot.basePrice + (version === "v2" ? priceIncrease : 0),
      reference:"MG-" + slot.dayId.slice(-2) + "-" + slot.courtId.slice(-1) + "-" + slot.time.replace(":",""),
      source, version, dayId:slot.dayId, courtId:slot.courtId,
      time:slot.time, end:slot.end, duration:slot.duration, paid:false, refund:"none"
    });
  }
  function moveRecord(record, slot, moveFromRevision = record.revision) {
    // Снимок цены и номер относятся к исходной записи, а не к новому часу.
    return Object.freeze({
      ...record, id:slot.id, dayId:slot.dayId, courtId:slot.courtId,
      time:slot.time, end:slot.end, duration:slot.duration, revision:record.revision + 1, moveFromRevision,
    });
  }
  // Фиксированная шкала площадки демо, а не часы ОС. Для 19.12 в 10:00 это 24:01, 24:00 и 23:59.
  const cancellationClocks = Object.freeze({
    early:Object.freeze({label:"18 декабря, 09:59", instant:Date.parse("2026-12-18T09:59:00+03:00")}),
    boundary:Object.freeze({label:"18 декабря, 10:00", instant:Date.parse("2026-12-18T10:00:00+03:00")}),
    late:Object.freeze({label:"18 декабря, 10:01", instant:Date.parse("2026-12-18T10:01:00+03:00")}),
  });
  function cancellationOutcome(record, clockKey) {
    if (!record.paid) return "none";
    if (!Object.hasOwn(cancellationClocks, clockKey)) return null;
    const startsAt = Date.parse(record.dayId + "T" + record.time + ":00+03:00");
    return startsAt - cancellationClocks[clockKey].instant >= 24 * 60 * 60 * 1000 ? "requested" : "manual";
  }
  const cancelRecord = (record, clockKey) => Object.freeze({
    ...record, state:"cancelled", refund:cancellationOutcome(record, clockKey), revision:record.revision + 1,
    ...(record.paid ? { cancellationClock:clockKey } : {}),
  });
  const markDemoPayment = record => Object.freeze({
    ...record, paid:true, revision:record.revision + 1,
  });
  const markDemoRefund = record => Object.freeze({
    ...record, refund:"confirmed", revision:record.revision + 1,
  });
  function finance(record) {
    return {
      payment: record.paid ? "Оплачено в демо" : "Не оплачено",
      refund: {none:"Нет", requested:"Возврат запрошен, ожидает подтверждения", manual:"Ручной разбор, запрос не создан", confirmed:"Возвращено в демо"}[record.refund],
      refundTone: ["requested", "manual"].includes(record.refund) ? "warn" : record.refund === "confirmed" ? "good" : "",
      receipt: record.paid ? "Учебный чек оплаты" : "Не выпущен",
    };
  }
  function slots(dayId) {
    const d = days.findIndex(day => day.id === dayId);
    if (d < 0) return [];
    const result = [];
    for (let h = 0; h < 8; h++) {
      courts.forEach((court,c) => {
        const type = examples[c][(h + d) % 8];
        const id = dayId + "/" + court.id + "/" + timeAt(h+10);
        const isDemo = booked?.state === "confirmed" && id === booked.id;
        const isClaimed = claimedElsewhere.has(id);
        const basePrice = (h >= 5 ? 1900 : 1500) + (c === 0 ? 300 : 0);
        const status = isDemo || isClaimed ? "booked" : ["free","booked","blocked"][type];
        result.push(Object.freeze({
          id,
          dayId, courtId:court.id, time:timeAt(h+10), end:timeAt(h+11),
          basePrice, price:isDemo ? booked.price : basePrice + (neededQuote.has(id) ? priceIncrease : 0),
          duration:60, reference:isDemo ? booked.reference : null,
          status, paid:isDemo ? booked.paid : !isClaimed && status === "booked" && ((h+c+d) % 3 !== 0),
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
  const movedId = params.get("demoMove"), movedAt = params.get("demoMoveAt");
  const cancellation = params.get("demoCancel"), recordedClock = params.get("demoCancelAt");
  const demoPaid = params.get("demoPaid"), demoRefunded = params.get("demoRefund");
  const destination = movedId === null ? null : findSlot(movedId);
  const cancelClock = recordedClock ?? "early";
  const cancelledSlot = destination ?? handoff;
  const canConfirmRefund = demoPaid === "1" && cancellation === "1" && cancelledSlot
    && cancellationOutcome({ ...cancelledSlot, paid:true }, cancelClock) === "requested";
  const handoffKeys = ["demoBooking", "demoQuote", "demoFrom", "demoMove", "demoMoveAt", "demoCancel", "demoCancelAt", "demoPaid", "demoRefund"];
  if (handoffKeys.every(key => params.getAll(key).length <= 1) &&
      handoff?.status === "free" &&
      (encodedVersion === null || encodedVersion === "v1" || encodedVersion === "v2") &&
      (encodedSource === null || encodedSource === "player" || encodedSource === "admin") &&
      (movedId === null || destination?.status === "free" && destination.id !== handoff.id) &&
      (movedAt === null || destination && (movedAt === "1" || movedAt === "2" && demoPaid === "1")) &&
      (cancellation === null || cancellation === "1") &&
      (demoPaid === null || demoPaid === "1") &&
      (recordedClock === null || demoPaid === "1" && cancellation === "1" && Object.hasOwn(cancellationClocks, recordedClock)) &&
      (demoRefunded === null || demoRefunded === "1" && canConfirmRefund)) {
    booked = receiptFor(handoff, encodedVersion || "v1", encodedSource || "player");
    if (movedAt === "2") booked = markDemoPayment(booked);
    if (destination) {
      // Старая ссылка с оплатой и переносом не доказывает, какое событие было первым.
      const knownRevision = movedAt !== null || !demoPaid ? booked.revision : null;
      booked = moveRecord(booked, destination, knownRevision);
    }
    if (demoPaid && !booked.paid) booked = markDemoPayment(booked);
    if (cancellation) booked = cancelRecord(booked, cancelClock);
    if (demoRefunded) booked = markDemoRefund(booked);
  }

  function writeHandoff(url) {
    for (const key of handoffKeys) url.searchParams.delete(key);
    if (!booked) return url;
    url.searchParams.set("demoBooking", booked.originalId);
    url.searchParams.set("demoQuote", booked.version);
    url.searchParams.set("demoFrom", booked.source);
    if (booked.id !== booked.originalId) {
      url.searchParams.set("demoMove", booked.id);
      if (Number.isInteger(booked.moveFromRevision)) url.searchParams.set("demoMoveAt", String(booked.moveFromRevision));
    }
    if (booked.state === "cancelled") {
      url.searchParams.set("demoCancel", "1");
      if (booked.paid) url.searchParams.set("demoCancelAt", booked.cancellationClock);
    }
    if (booked.paid) url.searchParams.set("demoPaid", "1");
    if (booked.refund === "confirmed") url.searchParams.set("demoRefund", "1");
    return url;
  }

  function updateLinks() {
    const theme = document.documentElement.dataset.theme || "court";
    document.querySelectorAll("a[data-surface-link]").forEach(link => {
      const url = new URL(link.getAttribute("href"), location.href);
      url.searchParams.set("theme",theme);
      link.href = writeHandoff(url).href;
    });
  }

  // В демо один перенос и одна отмена; номер и версия команды отличают повтор от устаревшей операции.
  function changeBooking(reference, revision, targetId, { conflict = false, clockKey = "early" } = {}) {
    if (!booked || reference !== booked.reference) return {outcome:"unavailable"};
    const cancel = targetId === null;
    const transferred = booked.id !== booked.originalId;
    const repeatsMove = !cancel && booked.state === "confirmed" && transferred && booked.id === targetId;
    const repeatsCancellation = cancel && booked.state === "cancelled" && booked.refund !== "confirmed"
      && (!booked.paid || booked.cancellationClock === clockKey);
    const repeatMatches = repeatsMove && Number.isInteger(booked.moveFromRevision) && revision === booked.moveFromRevision
      || repeatsCancellation && revision === booked.revision - 1;
    if (repeatMatches) return {outcome:"repeat", booking:booked};
    if (booked.revision !== revision || booked.state !== "confirmed") return {outcome:"stale"};
    if (cancel) {
      if (cancellationOutcome(booked, clockKey) === null) return {outcome:"unavailable"};
      booked = cancelRecord(booked, clockKey);
    } else {
      if (transferred || targetId === booked.id) return {outcome:"unavailable"};
      const target = findSlot(targetId);
      if (!target || target.status === "blocked") return {outcome:"unavailable"};
      if (target.status !== "free" || conflict) return {outcome:"conflict"};
      booked = moveRecord(booked, target);
    }
    updateLinks();
    return {outcome:cancel ? "cancelled" : "transferred", booking:booked};
  }
  function demoFinanceEvent(reference, revision, event) {
    if (!booked || booked.reference !== reference) return {outcome:"unavailable"};
    if (booked.revision !== revision) return {outcome:"stale"};
    if (event === "payment" && booked.state === "confirmed" && !booked.paid) {
      booked = markDemoPayment(booked);
    } else if (event === "refund" && booked.state === "cancelled" && booked.paid && booked.refund === "requested") {
      booked = markDemoRefund(booked);
    } else {
      // Повтор или неподходящий переход не создают событий и не двигают версию.
      return {outcome:"unavailable"};
    }
    updateLinks();
    return {outcome:"recorded", booking:booked};
  }
  window.MiGO = Object.freeze({
    days,courts,slots,money:value => format.format(value)+" ₽",
    booking:() => booked?.id || null,
    receipt:() => booked,
    changeBooking, writeHandoff, finance, demoFinanceEvent, cancellationClocks, cancellationOutcome,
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
