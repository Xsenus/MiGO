// An optional login changes in another tab without a BroadcastChannel notification.
import assert from "node:assert/strict";
import { paintedFocus } from "./stand/painted-focus.mjs";

export const requiredStates = ["refused", "private", "lost", "public", "mismatch", "recovered", "invited", "checked"];
const pages = new WeakMap();
const guid = n => "96000000-0000-4000-8000-" + String(n).padStart(12, "0");
const run = guid(1), id = guid(2), partition = guid(3), date = "2028-02-29";
const policy = { order: "fifo", minutes: 15, rejoin: true };
const until = date + "T13:30:00+07:00";

export async function prepare(page) {
  const state = { signed: false, calls: [], stored: [], offer: false, mismatch: false };
  pages.set(page, state);
  await page.route("**/club/staff/data", route => route.fulfill({ status: 403, json: { error: "denied" } }));
  await page.route(/\/club\/(?:(?:play|wait)\/data|gateway)$/, route => {
    const body = route.request().postDataJSON();
    const url = route.request().url();
    state.calls.push(body);
    if (state.offline) return route.fulfill({ status: 503, json: { error: "unavailable" } });
    if ((state.signed && body.requirePublic) || (!state.signed && body.requireClient))
      return route.fulfill({ status: 403, json: { error: "denied" } });
    if (body.command) {
      state.stored.push(body);
      if (state.lose) return route.fulfill({ status: 503, json: { error: "unavailable" } });
    }
    const clientPartition = state.mismatch ? guid(4) : state.signed ? partition : null;
    if (url.endsWith("/gateway")) return route.fulfill({ json: {
      run, key: body.lookup?.key, result: null, lookup: true, calendar: {
        clientPartition, days: [date], slots: [], bookings: [], zone: "Asia/Novosibirsk",
        coachName: "Александра Константинова-Разумовская" },
    } });
    const row = { id, revision: 1, date, start: "14:00", court: 2, coach: false, waitingCount: 0,
      waiting: false, canRejoin: true, reserved: state.offer, offer: state.offer ? { id: guid(5), until } : null };
    const board = url.endsWith("/wait/data") ? [{ ...row, policy, price: 120000, booked: false, free: state.offer }] :
      [{ ...row, terms: { minimum: 1, capacity: 1, fee: 0, seats: policy, cutoffMinutes: 60 },
        phase: "open", deadline: until, count: state.offer ? 0 : 1, registered: false, refunds: 0, refunded: 0 }];
    return route.fulfill({ json: { run, clientPartition, board, key: body.command?.key ?? null,
      changed: body.command ? id : null } });
  });
}

export async function inspectStates(page, capture) {
  const state = pages.get(page);
  const section = page.url().endsWith("/wait") ? "wait" : "play";
  const url = "/club/" + section;
  assert.equal(page.url(), new URL(url, page.url()).href);
  const main = "main[data-club-" + section + "]";
  const ready = main + " [data-" + section + "-ready]";
  const status = main + " > div[role=status]";
  const message = page.locator(status);
  const button = name => page.getByRole("button", { name, exact: true });
  const submit = async name => {
    const [response] = await Promise.all([
      page.waitForResponse(r => r.url().endsWith("/data") || r.url().endsWith("/gateway")),
      button(name).press("Enter"),
    ]);
    return response.status();
  };
  const stopped = async label => {
    await button("Проверить вход").waitFor();
    assert.doesNotMatch(await message.innerText(), /14:00|Корт 2/);
    assert.equal(await page.getByRole("article").count(), 0);
    await paintedFocus(message);
    await capture(label, { url, ready: status });
  };
  const retry = "Повторить запрос";
  const join = "Встать в очередь";
  const check = "Проверить вход";
  await button(join).waitFor();
  state.signed = true;
  assert.equal(await submit(join), 403, "A public queue request crossed into a signed profile");
  const original = state.calls.at(-1);
  assert.deepEqual(original, { actor: "player", command: original.command, run, requirePublic: true });
  await stopped("refused");
  assert.match(await message.innerText(), /без входа по коду/);
  assert.equal(await submit(check), 403);
  await button(check).waitFor();
  assert.deepEqual(state.calls.at(-1), { actor: "player", requirePublic: true });
  assert.equal(state.stored.length, 0);

  await page.reload();
  await button(join).waitFor();
  assert.equal(await button(retry).count(), 0);
  await capture("private", { url, ready });
  state.lose = true;
  assert.equal(await submit(join), 503);
  await button(retry).waitFor();
  const personal = state.calls.at(-1);
  assert.deepEqual(personal, { actor: "player", command: personal.command, run, requireClient: true });
  assert.notEqual(personal.command.key, original.command.key);
  await capture("lost", { url, ready: status });

  state.signed = state.lose = false;
  await page.reload();
  await button(retry).waitFor();
  assert.match(await message.innerText(), /14:00/);
  assert.equal(state.stored.length, 1);
  await capture("public", { url, ready: status });
  state.mismatch = true;
  assert.equal(await submit(retry), 200);
  assert.deepEqual(state.stored.at(-1), original);
  await stopped("mismatch");
  state.mismatch = false;
  assert.equal(await submit(check), 200);
  await button(retry).waitFor();
  assert.equal(state.stored.length, 2);
  assert.equal(await submit(retry), 200);
  await message.getByText(/Изменения сохранены/).waitFor();
  assert.deepEqual(state.stored.at(-1), original);

  state.signed = true;
  await page.reload();
  await button(retry).waitFor();
  state.signed = false;
  assert.equal(await submit(retry), 403);
  await button(check).waitFor();
  state.signed = state.offer = true;
  assert.equal(await submit(check), 200);
  await button(retry).waitFor();
  assert.equal(await submit(retry), 200);
  await button("Принять приглашение").waitFor();
  assert.deepEqual(state.stored, [personal, original, original, personal]);
  await capture("recovered", { url, ready });

  const court = section === "wait";
  // The pending invitation must also survive entirely in memory if this tab cannot save it.
  const volatile = await page.evaluate(() => {
    if (!matchMedia("(prefers-reduced-motion: reduce)").matches) return false;
    Storage.prototype.setItem = () => { throw new DOMException("Test quota", "QuotaExceededError"); };
    return true;
  });
  if (court) await button("Принять приглашение").press("Enter");
  state.signed = false;
  assert.equal(await submit(court ? "Подтвердить бронь" : "Отказаться"), 403);
  const invite = state.calls.at(-1);
  assert.deepEqual(invite, { actor: "player", command: invite.command, run, requireClient: true });
  await stopped("invited");
  assert.match(await message.innerText(), /после входа по коду/);
  assert.equal(await page.getByRole("link", { name: "Вход в новой вкладке" }).count(), Number(volatile));
  state.signed = true;
  state.offline = true;
  assert.equal(await submit(check), 503);
  await button(check).waitFor();
  assert.doesNotMatch(await message.innerText(), /14:00|Корт 2/);
  assert.equal(await button(retry).count(), 0);
  state.offline = false;
  assert.equal(await submit(check), 200);
  await button(retry).waitFor();
  if (court) assert.deepEqual(state.calls.at(-1), { actor: "player", run, lookup: invite.command, requireClient: true });
  assert.equal(state.stored.length, 4);
  await page.evaluate(() => window.dispatchEvent(new PageTransitionEvent("pageshow", { persisted: true })));
  await button(check).waitFor();
  assert.equal(await button(retry).count(), 0);
  assert.equal(await submit(check), 200);
  await button(retry).waitFor();
  assert.equal(state.stored.length, 4);
  assert.match(await message.innerText(), /14:00/);
  await paintedFocus(message);
  await capture("checked", { url, ready: status });
}
