// An administrator's personal game creation survives the loss of the acknowledgement and a replacement login.
import assert from "node:assert/strict";
import { paintedFocus } from "./stand/painted-focus.mjs";

export const requiredStates = ["lost", "peer", "denied", "mismatch", "recovered", "empty", "late", "closed", "historical"];
const sessions = new WeakMap();
const guid = n => "51000000-0000-4000-8000-" + String(n).padStart(12, "0");
const partition = guid(1), key = "migo.play.decision." + partition, date = "2044-01-16";
const trainer = "Валентина Александровна Константинова-Разумовская";
const slot = { date, start: "14:00", court: 2, price: 180000, coachedPrice: 266000, available: true, elapsed: false,
  withCoach: true, availableCoaches: [5, 6] };
const terms = { minimum: 2, capacity: 4, fee: 75000, cutoffMinutes: 60, seats: { order: "manual", minutes: 15, rejoin: false } };
const base = { date, court: 2, start: "14:00", terms, coach: true, coachId: 6, phase: "open", revision: 1,
  deadline: date + "T13:00:00+07:00", count: 0, waitingCount: 0, waiting: false, registered: false, participants: [],
  reserved: false, refunded: 0, refunds: 0 };

export async function prepare(page) {
  const state = { run: guid(2), view: "a".repeat(32), partition, mode: "lost", game: guid(3),
    writes: [], reads: [], pages: [] };
  sessions.set(page, state);
  await page.route("**/club/staff/data", r => r.fulfill({ json: { actor: "admin", view: state.view,
    name: "Александра Сергеевна Константинова-Разумовская", calendarPartition: state.partition } }));
  await page.route("**/club/gateway", r => r.fulfill({ json: { run: state.run, key: null, result: null, lookup: false,
    calendar: { days: state.mode === "past" ? ["2044-01-17", "2044-01-18"] : ["2044-01-15", date],
      slots: state.mode === "past" ? [] : [slot], bookings: [], coachName: "Алексей", zone: "Asia/Novosibirsk",
      coachAvailable: true, coaches: [5, 6].map(id => ({ id, enabled: true, hours: Array(14).fill(0),
        name: id === 6 ? trainer : "Алексей" })) } } }));
  await page.route("**/club/play/data", r => {
    const body = r.request().postDataJSON(), view = r.request().headers()["x-club-view"];
    const { run, game, mode } = state;
    if (body.command) {
      state.writes.push({ body, view });
      return r.fulfill({ status: 503, json: { error: "unavailable" } });
    }
    if (body.lookup) {
      state.reads.push({ body, view });
      if (mode === "denied") return r.fulfill({ status: 403, json: { error: "denied" } });
      const reply = { lookup: true, key: body.lookup.key, run, calendarPartition: state.partition,
        confirmed: mode === "empty" ? null : mode === "bad-id" ? "wrong" : game };
      if (mode === "foreign") reply.calendarPartition = guid(50);
      if (mode === "charge") reply.seatCharge = { amount: 75000, currency: "RUB", provider: "local" };
      return r.fulfill({ json: reply });
    }
    let board = [];
    if (body.from) {
      state.pages.push({ body, view });
      if (mode === "offline") return r.fulfill({ status: 503, json: { error: "unavailable" } });
      if (mode === "reset") return r.fulfill({ status: 409, json: { error: "reset" } });
      const row = { ...base, id: game };
      if (mode === "wrong") row.coachId = 5;
      if (mode === "terms") row.terms = { ...terms, seats: { ...terms.seats, rejoin: true } };
      if (mode === "price") row.terms = { ...terms, fee: 76000 };
      if (mode === "hour") row.start = "15:00";
      if (mode === "other") row.id = guid(11);
      if (mode === "cancelled") Object.assign(row, { phase: "cancelled", revision: 3 });
      if (mode === "auto") row.coachId = 5;
      if (mode !== "past" && mode !== "missing") board = mode === "duplicate" ? [row, row] : [row];
    }
    return r.fulfill({ json: { run, key: null, changed: null, board, providers: ["local"] } });
  });
}

export async function inspectStates(page, capture) {
  const state = sessions.get(page);
  const main = page.locator("main[data-club-play]");
  const message = main.locator(":scope > div[role=status]");
  const button = name => main.getByRole("button", { name, exact: true });
  const enter = name => button(name).and(page.locator("button:enabled")).press("Enter");
  const ready = () => main.locator("fieldset[data-play-ready]:enabled").waitFor();
  const saved = () => page.evaluate(k => sessionStorage.getItem(k), key);
  const check = "Проверить заявку", finish = "Завершить сверку", access = "Проверить вход";
  async function show(label, text) {
    await message.filter({ hasText: text }).waitFor();
    await paintedFocus(message);
    await capture(label, { ready: "main[data-club-play] > div[role=status]" });
  }
  async function create(coach) {
    await ready();
    await main.locator("select[name=court]").selectOption("2");
    await main.locator("select[name=coachId]").selectOption(coach);
    await main.locator("select[name=start]").selectOption("14:00");
    await main.locator("input[name=rubles]").fill("750");
    await main.locator("select[name=order]").selectOption("manual");
    await main.locator("input[name=rejoin]").uncheck();
    await enter("Создать игру");
    await message.filter({ hasText: "Ответ не получен" }).waitFor();
    const { body, view } = state.writes.at(-1);
    const command = { action: "create", date, start: "14:00", court: 2, coach: coach !== "none",
      ...(coach === "6" ? { coachId: 6 } : {}), terms, shortWindow: false, key: body.command.key };
    assert.deepEqual(body, { actor: "admin", run: state.run, command });
    assert.equal(view, state.view);
    const raw = await saved();
    assert.ok(raw, "Save an unacknowledged game for the administrator assignment");
    assert.deepEqual(JSON.parse(raw), body);
    assert.equal(await main.locator("[data-play-ready]").isVisible(), false, "Hide stale games until verification");
    assert.match(await message.innerText(), /Минимум 2 · Всего мест 4/);
    assert.equal(await button("Повторить запрос").count(), 0);
    return raw;
  }
  const login = async (id, scope) => {
    state.view = id.repeat(32); state.partition = scope;
    await page.reload();
  };
  const raw = await create("6");
  await show("lost", "Ответ не получен");
  assert.match((await message.innerText()).replace(/\s/g, ""), /750₽/);
  state.run = guid(4);
  for (const [view, scope] of [["b", guid(5)], ["c", guid(6)]]) {
    await login(view, scope); await ready();
    assert.equal(state.reads.length, 0); assert.equal(await saved(), raw);
  }
  await capture("peer");
  state.mode = "denied"; await login("d", partition);
  await button(access).waitFor();
  await show("denied", "Проверьте вход");
  assert.doesNotMatch(await message.innerText(), /14:00|₽/);
  let next = access;
  for (const mode of ["foreign", "bad-id", "charge", "offline", "wrong", "terms", "price", "hour", "duplicate",
    "missing", "other", "reset"]) {
    state.mode = mode;
    const before = state.reads.length;
    await Promise.all([page.waitForResponse(r => r.url().endsWith("/play/data") && !!r.request().postDataJSON().lookup),
      enter(next)]);
    next = mode === "foreign" || mode === "reset" ? access : check;
    await button(next).waitFor();
    assert.equal(state.reads.length, before + 1);
    assert.equal(await saved(), raw);
    assert.equal(state.writes.length, 1);
    assert.equal(await main.getByRole("article").count(), 0);
    if (mode === "wrong") await show("mismatch", "Не удалось проверить");
  }
  state.mode = "cancelled"; state.run = guid(7);
  await enter(next);
  await show("recovered", "Клуб создал игру");
  await main.getByText("Отменена", { exact: true }).waitFor();
  assert.ok((await main.getByRole("article").innerText()).includes(trainer));
  assert.equal(await saved(), null);
  for (const [i, read] of state.reads.entries()) assert.deepEqual(read, {
    view: state.view, body: { actor: "admin", run: i === state.reads.length - 1 ? state.run : guid(4),
      lookup: JSON.parse(raw).command } });
  for (const [i, read] of state.pages.entries()) assert.deepEqual(read, {
    view: state.view, body: { actor: "admin", run: i === state.pages.length - 1 ? state.run : guid(4), from: state.game } });

  state.game = guid(8);
  await create("auto"); state.mode = "empty"; await enter(check);
  await show("empty", "В журнале клуба нет");
  state.mode = "auto"; await enter(finish);
  await show("late", "Клуб создал игру");
  assert.ok((await main.getByRole("article").innerText()).includes("Алексей"));
  await create("none"); state.mode = "empty"; await enter(check); await enter(finish);
  await show("closed", "Сверка завершена");
  assert.equal(await saved(), null);
  state.game = guid(9);
  await create("6"); state.mode = "past"; await enter(check);
  await show("historical", "День игры уже прошёл");
  assert.equal(await main.getByRole("article").count(), 0);
  assert.equal(await saved(), null);
  assert.equal(state.writes.length, 4);
  assert.equal(new URL(page.url()).pathname, "/club/play");
}
