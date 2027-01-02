// An invitation command belongs to its original run. Only signed receipt reads can cross a restart.
import assert from "node:assert/strict";
import { paintedFocus } from "./stand/painted-focus.mjs";

export const requiredStates = ["lost", "unsigned", "absent", "offline", "denied", "recovered", "late", "closed"];
const pages = new WeakMap();
const guid = n => "87000000-0000-4000-8000-" + String(n).padStart(12, "0");
const initial = guid(1), id = guid(2), invitation = guid(3), partition = guid(4);
const date = "2028-02-29", start = "14:00", court = 2, price = 200000;
const result = { id: guid(5), number: "MG-1234567890123456789", version: 1 };

export async function prepare(page) {
  const state = { run: initial, signed: true, calls: [], stored: false, writes: 0 };
  pages.set(page, state);
  const deny = route => route.fulfill({ status: 403, json: { error: "denied" } });
  await page.route("**/club/staff/data", deny);
  await page.route("**/club/wait/data", route => {
    const body = route.request().postDataJSON();
    if (body.requireClient && !state.signed) return deny(route);
    const row = { id, revision: 1, date, start, court, coach: true, waitingCount: 0,
      waiting: false, canRejoin: true, policy: { order: "fifo", rejoin: true, minutes: 15 },
      free: !state.stored, booked: state.stored, reserved: !state.stored, price,
      courtPrice: state.run === initial ? 120000 : price,
      offer: state.stored ? null : { id: invitation, until: date + "T13:30:00+07:00" } };
    return route.fulfill({ json: { run: state.run, clientPartition: state.signed ? partition : null,
      board: [row], key: null, changed: null } });
  });
  await page.route("**/club/gateway", route => {
    const body = route.request().postDataJSON();
    state.calls.push(body);
    if (!state.signed) return deny(route);
    if (body.command) state.writes++;
    const calendar = { clientPartition: partition, days: [date], slots: [], zone: "Asia/Novosibirsk",
      coachName: "Александра Константинова-Разумовская", bookings: state.stored ? [
        { ...result, date, start, court, coach: true, price, player: "Саша", game: false, status: "confirmed",
          payment: "unpaid", canChange: true, canAttend: false, fullRefund: true }] : [] };
    const reply = { run: state.run, key: (body.command ?? body.lookup).key, calendar, lookup: !!body.lookup, result: null };
    if (body.run !== state.run) return route.fulfill({ status: 409, json: { ...reply, error: "reset" } });
    if (body.command || state.offline) return route.fulfill({ status: 503, json: { error: "unavailable" } });
    if (!state.stored) return route.fulfill({ json: reply });
    return route.fulfill({ json: { ...reply, result,
      receiptPrice: { currency: "RUB", total: price, court: 120000, coach: 80000 } } });
  });
}

export async function inspectStates(page, capture) {
  const state = pages.get(page);
  const url = "/club/wait";
  assert.equal(page.url(), new URL(url, page.url()).href);
  const ready = "main[data-club-wait] [data-wait-ready]";
  const status = "main[data-club-wait] > div[role=status]";
  const message = page.locator(status);
  const button = name => page.getByRole("button", { name, exact: true });
  const press = name => button(name).press("Enter");
  const check = "Проверить бронь", finish = "Завершить сверку";
  const saved = () => page.evaluate(p => sessionStorage.getItem("migo.wait.pending.player." + p), partition);
  const lookup = (run, command) => ({ actor: "player", requireClient: true, run, lookup: command });
  const submit = async () => {
    await press("Принять приглашение");
    await press("Подтвердить бронь");
    await button(check).waitFor();
    assert.equal(await button("Повторить запрос").count(), 0);
    const raw = await saved();
    assert.ok(raw);
    return raw;
  };
  const raw = await submit();
  const { command } = JSON.parse(raw);
  assert.deepEqual(state.calls, [{ actor: "player", requireClient: true, run: initial, command }]);
  await capture("lost", { url, ready: status });
  state.run = guid(6);
  state.signed = false;
  await page.reload();
  await page.locator(ready).waitFor();
  assert.equal(await saved(), raw);
  assert.equal(state.calls.length, 1);
  await capture("unsigned", { url, ready });

  state.signed = true;
  await page.reload();
  await message.waitFor();
  assert.equal(await saved(), raw, "The original request must survive an empty lookup after restart");
  assert.deepEqual(state.calls[1], lookup(state.run, command), "Signed recovery must read in the newly observed run");
  await button(finish).waitFor();
  assert.equal(await button("Повторить запрос").count(), 0);
  assert.equal(await saved(), raw);
  await paintedFocus(message);
  await capture("absent", { url, ready: status });
  state.offline = true;
  await press(finish);
  await message.getByText(/Ответ не получен/).waitFor();
  assert.equal(await saved(), raw);
  await capture("offline", { url, ready: status });
  state.offline = false;
  state.signed = false;
  await press(check);
  await button("Проверить вход").waitFor();
  assert.doesNotMatch(await message.innerText(), /14:00|₽|MG-/);
  assert.equal(await saved(), raw);
  await capture("denied", { url, ready: status });

  state.stored = state.signed = true;
  await press("Проверить вход");
  await message.getByText(/После перезапуска найдена квитанция/).waitFor();
  assert.ok((await message.innerText()).includes(result.number));
  assert.equal((await message.locator("dl").innerText()).replace(/\s/g, ""),
    "Арендакорта1200₽Тренер800₽Итого2000₽");
  assert.equal(await saved(), null);
  assert.equal(state.writes, 1);
  assert.deepEqual(state.calls.at(-1), lookup(state.run, command));
  await paintedFocus(message);
  await capture("recovered", { url, ready });

  // No response and no stored booking. A second restart must invalidate the first decision to close.
  state.stored = false;
  await page.reload();
  await page.locator(ready).waitFor();
  const second = await submit();
  const next = JSON.parse(second).command;
  state.run = guid(7);
  await press(check);
  await button(finish).waitFor();
  assert.equal(await saved(), second);
  assert.deepEqual(state.calls.slice(-2), [lookup(guid(6), next), lookup(guid(7), next)]);
  state.run = guid(8);
  await press(finish);
  await button(check).waitFor();
  assert.equal(await saved(), second);
  assert.equal(await button("Повторить запрос").count(), 0);
  await capture("late", { url, ready: status });
  await press(check);
  await button(finish).waitFor();
  await press(finish);
  await message.getByText(/Сверка завершена/).waitFor();
  assert.deepEqual(state.calls.at(-1), lookup(state.run, next));
  assert.equal(await saved(), null);
  assert.equal(state.writes, 2);
  assert.ok(state.calls.every(c => c.requireClient === true && !c.clientPartition));
  await paintedFocus(message);
  await capture("closed", { url, ready });
}
