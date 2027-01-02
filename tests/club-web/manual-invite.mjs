// Same synthetic target on two boards. Only an authenticated author may reconcile the offer.
import assert from "node:assert/strict";
import { paintedFocus } from "./stand/painted-focus.mjs";

export const requiredStates = ["lost", "peer", "denied", "failed", "confirmed", "missing", "late", "closed", "stale-board", "refreshed"];
const sessions = new WeakMap();
const guid = n => "61000000-0000-4000-8000-" + String(n).padStart(12, "0");
const partition = guid(1), id = guid(2), date = "2044-01-16";
const policy = { order: "manual", minutes: 15, rejoin: true };
const base = { id, revision: 3, date, start: "15:00", court: 1, coach: false, waitingCount: 2,
  waiting: false, reserved: false, nominees: ["player", "guest"] };
const rows = {
  play: { ...base, count: 0, phase: "open", deadline: date + "T14:00:00+07:00", refunds: 0, refunded: 0,
    terms: { minimum: 1, capacity: 1, fee: 47000, cutoffMinutes: 60, seats: policy } },
  wait: { ...base, free: true, booked: false, price: 250000, policy },
};

export async function prepare(page) {
  const state = { run: guid(3), partition, view: "a".repeat(32), writes: [], reads: [], mode: "lost", answered: false };
  sessions.set(page, state);
  const name = "Александра Константинова-Разумовская";
  await page.route("**/club/staff/data", r => r.fulfill({ json: {
    actor: "admin", view: state.view, name, calendarPartition: state.partition } }));
  await page.route("**/club/gateway", r => r.fulfill({ json: {
    run: state.run, key: null, result: null, lookup: false, calendar: {
      days: ["2044-01-15", date], slots: [], bookings: [], coachName: name, zone: "Asia/Novosibirsk" } } }));
  await page.route(/\/club\/(play|wait)\/data$/, r => {
    const section = new URL(r.request().url()).pathname.split("/")[2];
    const body = r.request().postDataJSON();
    const view = r.request().headers()["x-club-view"];
    const { run, mode } = state;
    const failure = () => r.fulfill({ status: 503, json: { error: "unavailable" } });
    if (body.command) {
      state.writes.push({ section, body, view });
      return failure();
    }
    if (!body.lookup) {
      if (mode === "no-board") return failure();
      const row = state.answered ? { ...rows[section], revision: 5, nominees: [], waitingCount: 0 } : rows[section];
      return r.fulfill({ json: { run, key: null, changed: null, board: [row], providers: ["local"] } });
    }
    state.reads.push({ section, body, view });
    if (mode === "denied") return r.fulfill({ status: 403, json: { error: "denied" } });
    if (mode === "offline") return failure();
    const { nominee, revision, key } = body.lookup;
    const queue = section === "wait" ? "court" : "seat";
    const answer = { key, lookup: true, confirmed: mode === "missing" ? null : id, run,
      invitation: { queue, nominee, revision }, calendarPartition: state.partition };
    if (mode === "foreign") answer.calendarPartition = guid(90);
    if (mode === "other") answer.confirmed = guid(91);
    if (mode === "queue") answer.invitation.queue = queue === "court" ? "seat" : "court";
    if (mode === "nominee") answer.invitation.nominee = "player";
    if (mode === "revision") answer.invitation.revision++;
    if (mode === "extra") answer.board = [];
    return r.fulfill({ json: answer });
  });
}

export async function inspectStates(page, capture) {
  const state = sessions.get(page);
  const section = new URL(page.url()).pathname.split("/")[2];
  const court = section === "wait";
  const queue = court ? "court" : "seat";
  const root = "main[data-club-" + section + "]";
  const ready = root + " [data-" + section + "-ready]";
  const status = root + " > div[role=status]";
  const message = page.locator(status);
  if (court) {
    const text = await page.locator(root).innerText();
    assert.match(text, /Игрок сам подтверждает бронь корта/);
    assert.doesNotMatch(text, /Корт закрепится за вами/);
  }
  const button = name => page.getByRole("button", { name, exact: true });
  const enter = name => button(name).and(page.locator("button:enabled")).press("Enter");
  const check = "Проверить заявку", finish = "Завершить сверку", access = "Проверить вход";
  const success = "Клуб оформил приглашение " + (court ? "на корт" : "на место в игре");
  const saved = () => page.evaluate(k => sessionStorage.getItem(k), "migo." + section + ".decision." + partition);
  const personal = async (label, text) => {
    await message.filter({ hasText: text }).waitFor();
    await paintedFocus(message);
    await capture(label, { ready: status });
  };
  const submit = async (player = false) => {
    const nominee = player ? "player" : "guest", who = player ? "Саша" : "Женя";
    await enter("Пригласить · " + who);
    await message.filter({ hasText: "Ответ не получен" }).waitFor();
    const { body, view, section: target } = state.writes.at(-1);
    assert.deepEqual(body, { actor: "admin", run: state.run,
      command: { action: "invite", nominee, id, revision: 3, key: body.command.key } });
    assert.equal(view, state.view);
    assert.equal(target, section);
    const raw = await saved();
    assert.ok(raw, "Save this invitation for the same D2 administrator after a replacement login");
    assert.deepEqual(JSON.parse(raw), { ...body, slot: { date, court: 1, start: "15:00" }, queue });
    assert.ok((await message.innerText()).includes(who));
    assert.equal(await button("Повторить запрос").count(), 0);
    return raw;
  };
  const change = async (v, target) => {
    state.view = v.repeat(32);
    state.partition = target;
    await page.reload();
  };
  const raw = await submit();
  await personal("lost", "Ответ не получен");
  state.run = guid(4);
  state.answered = true;
  for (const [view, other] of [["b", guid(5)], ["c", guid(6)]]) {
    await change(view, other);
    await page.locator(ready + ":enabled").waitFor();
    assert.equal(state.reads.length, 0);
    assert.equal(await saved(), raw);
    assert.equal(await message.count(), 0);
  }
  await capture("peer");
  state.mode = "denied";
  await change("d", partition);
  await button(access).waitFor();
  assert.equal(await saved(), raw);
  assert.doesNotMatch(await message.innerText(), /15:00|Женя|Саша/);
  await personal("denied", "Проверьте вход");
  for (const mode of ["foreign", "offline", "other", "queue", "nominee", "revision", "extra"]) {
    state.mode = mode;
    await Promise.all([page.waitForResponse(r => r.url().endsWith("/" + section + "/data") && !!r.request().postDataJSON().lookup),
      enter(mode === "foreign" || mode === "offline" ? access : check)]);
    await button(mode === "foreign" ? access : check).waitFor();
    assert.equal(await saved(), raw);
  }
  await personal("failed", "Не удалось проверить");
  state.mode = "found";
  await enter(check);
  await personal("confirmed", success);
  assert.match(await message.innerText(), /Женя/);
  assert.doesNotMatch(await message.innerText(), /доставлено|ждём|забронирован|₽/i);
  assert.equal(await saved(), null);
  assert.equal(state.reads.length, 9);
  for (const read of state.reads) assert.deepEqual(read, {
    view: state.view, section, body: { actor: "admin", run: state.run, lookup: JSON.parse(raw).command } });
  assert.equal(state.writes.length, 1);
  state.answered = false;
  await enter("Обновить");
  const second = await submit(true);
  state.mode = "missing";
  await change("e", partition);
  await button(finish).waitFor();
  assert.equal(await saved(), second);
  await personal("missing", "В журнале клуба нет");
  state.mode = "found";
  await enter(finish);
  await personal("late", success);
  assert.match(await message.innerText(), /Саша/);
  assert.equal(await saved(), null);
  await submit();
  state.mode = "missing";
  state.run = guid(9);
  await change("f", partition);
  await enter(finish);
  await personal("closed", "Сверка завершена");
  assert.equal(await saved(), null);
  await submit();
  state.mode = "no-board";
  state.answered = true;
  await enter(check);
  await personal("stale-board", court ? "Список очередей не обновился" : "Список игр не обновился");
  assert.equal(await saved(), null);
  assert.equal(await page.locator(ready).count(), 0);
  state.mode = "found";
  await enter("Обновить список");
  await page.locator(ready + ":enabled").waitFor();
  assert.equal(await button("Пригласить · Женя").count(), 0);
  await personal("refreshed", "Список обновлён");
  assert.equal(state.reads.length, 14);
  assert.equal(state.writes.length, 4);
  assert.equal(new URL(page.url()).pathname, "/club/" + section);
}
