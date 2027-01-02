// Two clubs and two administrators. Re-login changes the view even for the same author.
import assert from "node:assert/strict";
import { paintedFocus } from "./stand/painted-focus.mjs";

export const requiredStates = ["lost", "peer", "denied", "failed", "cancelled", "missing", "held", "closed",
  "stale-board", "refreshed"];
const sessions = new WeakMap();
const guid = n => "46000000-0000-4000-8000-" + String(n).padStart(12, "0");
const partition = guid(1), game = guid(2), date = "2044-01-16";
const name = "Александра Константинова-Разумовская";
const base = { id: game, revision: 3, date, start: "15:00", court: 1, coach: false, waitingCount: 0,
  terms: { minimum: 2, capacity: 2, fee: 47000, cutoffMinutes: 60, seats: { order: "fifo", rejoin: true, minutes: 15 } },
  count: 1, phase: "decision", canHold: true, deadline: date + "T14:00:00+07:00",
  participants: ["player"], waiting: false, reserved: false, refunds: 0, refunded: 0 };
const key = "migo.play.decision." + partition;

export async function prepare(page) {
  const state = { run: guid(3), partition, view: "a".repeat(32), writes: [], reads: [], mode: "lost", row: base };
  sessions.set(page, state);
  await page.route("**/club/staff/data", r => r.fulfill({ json: {
    actor: "admin", view: state.view, name, calendarPartition: state.partition } }));
  await page.route("**/club/gateway", r => r.fulfill({ json: {
    run: state.run, key: null, result: null, lookup: false, calendar: {
      days: ["2044-01-15", date], slots: [], bookings: [], coachName: name, zone: "Asia/Novosibirsk" } } }));
  await page.route("**/club/play/data", r => {
    const body = r.request().postDataJSON();
    const view = r.request().headers()["x-club-view"];
    const { run } = state;
    if (body.command) {
      state.writes.push({ body, view });
      return r.fulfill({ status: 503, json: { error: "unavailable" } });
    }
    if (!body.lookup && state.mode === "no-board") return r.fulfill({ status: 503, json: { error: "unavailable" } });
    if (!body.lookup) return r.fulfill({ json: { run, key: null, changed: null, board: [state.row], providers: ["local"] } });
    state.reads.push({ body, view });
    if (state.mode === "denied") return r.fulfill({ status: 403, json: { error: "denied" } });
    if (state.mode === "offline") return r.fulfill({ status: 503, json: { error: "unavailable" } });
    const answer = { key: body.lookup.key, lookup: true, confirmed: state.mode === "missing" ? null : body.lookup.id,
      run, calendarPartition: state.partition };
    if (state.mode === "foreign") answer.calendarPartition = guid(90);
    if (state.mode === "wrong") answer.confirmed = guid(91);
    if (state.mode === "extra") answer.board = [];
    return r.fulfill({ json: answer });
  });
}

export async function inspectStates(page, capture) {
  const state = sessions.get(page);
  const root = "main[data-club-play]";
  const ready = root + " [data-play-ready]";
  const status = root + " > div[role=status]";
  const message = page.locator(status);
  const button = name => page.getByRole("button", { name, exact: true });
  // The new game card arrives before its calendar. The fieldset remains disabled until both readbacks finish.
  const enter = name => button(name).and(page.locator("button:enabled")).press("Enter");
  const check = "Проверить заявку", finish = "Завершить сверку", access = "Проверить вход";
  const saved = () => page.evaluate(k => sessionStorage.getItem(k), key);
  const personal = async (label, text) => {
    await message.filter({ hasText: text }).waitFor();
    await paintedFocus(message);
    await capture(label, { ready: status });
  };
  const submit = async action => {
    if (action === "cancel") {
      await enter("Отменить игру");
      await enter("Подтвердить отмену");
    } else await enter("Провести игру");
    await message.filter({ hasText: "Ответ не получен" }).waitFor();
    const { body, view } = state.writes.at(-1);
    assert.deepEqual(body, { actor: "admin", run: state.run,
      command: { action, id: state.row.id, revision: state.row.revision, key: body.command.key } });
    assert.equal(view, state.view);
    const raw = await saved();
    assert.ok(raw, "Save this decision for the same D2 administrator after a replacement login");
    assert.deepEqual(JSON.parse(raw), { ...body, slot: { date, court: 1, start: "15:00" } });
    assert.equal(await button("Повторить запрос").count(), 0);
    return raw;
  };
  const change = async (n, target) => {
    state.view = n.repeat(32);
    state.partition = target;
    await page.reload();
  };
  const raw = await submit("cancel");
  await personal("lost", "Ответ не получен");
  state.run = guid(4);
  state.row = { ...base, revision: 4, phase: "cancelled", participants: [], count: 0, refunded: 47000 };
  for (const [view, other] of [["b", guid(5)], ["c", guid(6)]]) {
    await change(view, other);
    await page.locator(ready).waitFor();
    assert.equal(state.reads.length, 0);
    assert.equal(await saved(), raw);
    assert.equal(await message.count(), 0);
  }
  await capture("peer");
  state.mode = "denied";
  await change("d", partition);
  await button(access).waitFor();
  assert.equal(await saved(), raw);
  assert.doesNotMatch(await message.innerText(), /15:00|470|₽/);
  await personal("denied", "Проверьте вход");
  state.mode = "foreign";
  await Promise.all([page.waitForResponse(r => r.url().endsWith("/play/data") && !!r.request().postDataJSON().lookup), enter(access)]);
  await button(access).waitFor();
  assert.equal(await saved(), raw);
  for (const mode of ["offline", "wrong", "extra"]) {
    state.mode = mode;
    await Promise.all([page.waitForResponse(r => r.url().endsWith("/play/data") && !!r.request().postDataJSON().lookup),
      enter(mode === "offline" ? access : check)]);
    await button(check).waitFor();
    assert.equal(await saved(), raw);
  }
  await personal("failed", "Не удалось проверить");
  state.mode = "found";
  await enter(check);
  await personal("cancelled", "Клуб принял ваше решение отменить игру");
  await page.getByText(/Возвращено.*470/).waitFor();
  assert.equal(await saved(), null);
  assert.equal(state.reads.length, 6);
  for (const read of state.reads) assert.deepEqual(read, {
    view: state.view, body: { actor: "admin", run: state.run, lookup: JSON.parse(raw).command } });
  assert.equal(state.writes.length, 1);

  state.row = { ...base, id: guid(7) };
  await enter("Обновить");
  const held = await submit("hold");
  state.mode = "missing";
  await change("e", partition);
  await button(finish).waitFor();
  assert.equal(await saved(), held);
  await personal("missing", "В журнале клуба нет");
  state.mode = "found";
  state.row = { ...state.row, revision: 4, phase: "running" };
  await enter(finish);
  await personal("held", "Клуб принял ваше решение провести игру");
  await page.getByText("Игра состоится", { exact: true }).waitFor();
  assert.equal(await saved(), null);
  state.row = { ...base, id: guid(8) };
  await enter("Обновить");
  await submit("cancel");
  state.mode = "missing";
  state.run = guid(9);
  await change("f", partition);
  await enter(finish);
  await personal("closed", "Сверка завершена");
  assert.equal(await saved(), null);
  assert.equal(state.reads.length, 10);
  assert.equal(state.writes.length, 3);

  // In the same tab and run the previous card is still mounted when the journal answers.
  await submit("cancel");
  state.mode = "no-board";
  state.row = { ...state.row, revision: 4, phase: "cancelled", participants: [], count: 0, refunded: 47000 };
  await enter(check);
  await message.filter({ hasText: "Клуб принял ваше решение отменить игру" }).waitFor();
  assert.equal(await saved(), null);
  assert.equal(await page.locator(ready).count(), 0, "Never offer another decision on a stale game");
  await personal("stale-board", "Список игр не обновился");
  state.mode = "found";
  await enter("Обновить список");
  await page.getByText(/Возвращено.*470/).waitFor();
  await personal("refreshed", "Список обновлён. Проверьте состояние игры.");
  assert.equal(await button("Провести игру").count(), 0);
  assert.equal(await button("Отменить игру").count(), 0);
  assert.equal(state.reads.length, 11);
  assert.equal(state.writes.length, 4);
  assert.equal(new URL(page.url()).pathname, "/club/play");
}
