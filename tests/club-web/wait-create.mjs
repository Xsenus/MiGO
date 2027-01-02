// An occupied hour can carry two independent queues, with and without a trainer.
import assert from "node:assert/strict";
import { paintedFocus } from "./stand/painted-focus.mjs";

export const requiredStates = ["lost", "peer", "denied", "mismatch", "recovered", "empty", "late", "closed", "elapsed", "hidden"];
const sessions = new WeakMap();
const guid = n => "62000000-0000-4000-8000-" + String(n).padStart(12, "0");
const partition = guid(1), key = "migo.wait.decision." + partition, date = "2044-01-16";
const slot = { date, start: "14:00", court: 2, price: 180000, coachedPrice: 266000,
  available: false, elapsed: false, withCoach: false };
const policy = { order: "manual", minutes: 25, rejoin: false };
const row = { ...slot, policy, coach: true, id: guid(3), revision: 3, free: false, waitingCount: 1,
  nominees: ["guest"], waiting: false, reserved: false };
const sibling = { ...row, coach: false, id: guid(4), nominees: [], waitingCount: 0 };

export async function prepare(page) {
  const state = { run: guid(2), view: "a".repeat(32), partition, mode: "lost", writes: [], reads: [] };
  sessions.set(page, state);
  await page.route("**/club/staff/data", r => r.fulfill({ json: { actor: "admin", view: state.view,
    name: "Александра Сергеевна Константинова-Разумовская", calendarPartition: state.partition } }));
  await page.route("**/club/gateway", r => r.fulfill({ json: { run: state.run, key: null, result: null, lookup: false,
    calendar: { days: [date, "2044-01-17"], slots: [{ ...slot, elapsed: state.mode === "elapsed" }],
      bookings: [], coachName: "Алексей", zone: "Asia/Novosibirsk", coachAvailable: state.mode !== "hidden" } } }));
  await page.route("**/club/wait/data", r => {
    const body = r.request().postDataJSON(), view = r.request().headers()["x-club-view"];
    const { run, mode } = state;
    if (body.command) {
      state.writes.push({ body, view });
      return r.fulfill({ status: 503, json: { error: "unavailable" } });
    }
    if (body.lookup) {
      state.reads.push({ body, view });
      if (mode === "denied") return r.fulfill({ status: 403, json: { error: "denied" } });
      if (mode === "offline") return r.fulfill({ status: 503, json: { error: "unavailable" } });
      const reply = { key: body.lookup.key, lookup: true, run, confirmed: mode === "empty" ? null : row.id,
        calendarPartition: state.partition, queue: "court" };
      if (mode === "foreign") reply.calendarPartition = guid(20);
      if (mode === "shape") delete reply.queue;
      if (mode === "other") reply.queue = "seat";
      if (mode === "charge") reply.seatCharge = {};
      if (mode === "bad-id") reply.confirmed = "oops";
      return r.fulfill({ json: reply });
    }
    const board = [sibling];
    if (mode === "found") board.push(row);
    if (mode === "wrong") board.push({ ...row, coach: false });
    if (mode === "policy") board.push({ ...row, policy: { ...policy, minutes: 10 } });
    if (mode === "hour") board.push({ ...row, start: "13:00" });
    if (mode === "duplicate") board.push(row, row);
    return r.fulfill({ json: { run, key: null, changed: null, board, coachAvailable: mode !== "hidden" } });
  });
}

export async function inspectStates(page, capture) {
  const state = sessions.get(page);
  const main = page.locator("main[data-club-wait]");
  const message = main.locator(":scope > div[role=status]");
  const button = name => main.getByRole("button", { name, exact: true });
  const enter = name => button(name).and(page.locator("button:enabled")).press("Enter");
  const ready = () => main.locator("fieldset[data-wait-ready]:enabled").waitFor();
  const saved = () => page.evaluate(k => sessionStorage.getItem(k), key);
  const check = "Проверить заявку", finish = "Завершить сверку", access = "Проверить вход";
  async function show(label, text) {
    await message.filter({ hasText: text }).waitFor();
    await paintedFocus(message);
    await capture(label, { ready: "main[data-club-wait] > div[role=status]" });
  }
  async function create() {
    state.mode = "lost";
    await enter("Обновить");
    await ready();
    await main.locator("select[name=order]").selectOption("manual");
    await main.locator("input[name=minutes]").fill("25");
    await main.locator("input[name=rejoin]").uncheck();
    await enter("Открыть очередь");
    await message.filter({ hasText: "Ответ не получен" }).waitFor();
    const { body, view } = state.writes.at(-1);
    const command = { action: "create", date, start: "14:00", court: 2, coach: true, policy, key: body.command.key };
    assert.deepEqual(body, { actor: "admin", run: state.run, command });
    assert.equal(view, state.view);
    const raw = await saved();
    assert.ok(raw, "Save this queue creation for the signed administrator");
    assert.deepEqual(JSON.parse(raw), body);
    assert.equal(await main.locator("[data-wait-ready]").isVisible(), false);
    assert.match(await message.innerText(), /С тренером.*25 мин/);
    assert.equal(await button("Повторить запрос").count(), 0);
    return raw;
  }
  async function login(view, scope) {
    state.view = view.repeat(32);
    state.partition = scope;
    await page.reload();
  }
  const raw = await create();
  await show("lost", "Ответ не получен");
  state.run = guid(5);
  for (const [view, scope] of [["b", guid(6)], ["c", guid(7)]]) {
    await login(view, scope);
    await ready();
    assert.equal(state.reads.length, 0);
    assert.equal(await saved(), raw);
  }
  await capture("peer");
  state.mode = "denied";
  await login("d", partition);
  await show("denied", "Проверьте вход");
  assert.doesNotMatch(await message.innerText(), /14:00|25 мин/);
  let next = access;
  for (const mode of ["foreign", "bad-id", "shape", "other", "charge", "offline", "wrong", "policy", "hour", "duplicate", "absent"]) {
    state.mode = mode;
    const before = state.reads.length;
    await Promise.all([page.waitForResponse(r => r.url().endsWith("/wait/data") && !!r.request().postDataJSON().lookup), enter(next)]);
    next = mode === "foreign" ? access : check;
    await button(next).waitFor();
    assert.equal(state.reads.length, before + 1);
    assert.equal(await saved(), raw);
    assert.equal(state.writes.length, 1);
    assert.equal(await main.getByRole("article").count(), 0);
    if (mode === "policy") await show("mismatch", "Не удалось проверить");
  }
  state.mode = "found";
  await enter(check);
  await show("recovered", "Клуб открыл очередь на корт с тренером");
  assert.equal(await saved(), null);
  assert.equal(await main.getByRole("article").count(), 2);
  await main.getByText("Ожидают Женя").waitFor();
  for (const read of state.reads) assert.deepEqual(read, {
    view: state.view, body: { actor: "admin", run: state.run, lookup: JSON.parse(raw).command } });
  await create();
  state.mode = "empty";
  await enter(check);
  await show("empty", "В журнале клуба нет");
  state.mode = "found";
  await enter(finish);
  await show("late", "Клуб открыл очередь");
  assert.equal(await saved(), null);
  await create();
  state.mode = "empty";
  await enter(check);
  await enter(finish);
  await show("closed", "Сверка завершена");
  assert.equal(await saved(), null);
  for (const [mode, text] of [["elapsed", "Время уже наступило"], ["hidden", "Тренер недоступен"]]) {
    await create();
    state.mode = mode;
    await enter(check);
    await show(mode, text);
    assert.equal(await saved(), null);
  }
  assert.equal(state.writes.length, 5);
  assert.equal(state.reads.length, 19);
  assert.equal(new URL(page.url()).pathname, "/club/wait");
}
