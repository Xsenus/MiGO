// Same user role and target in two synthetic clubs. Only the original partition may read the log.
import assert from "node:assert/strict";
import { paintedFocus } from "./stand/painted-focus.mjs";

export const requiredStates = ["lost", "other", "empty", "wrong", "blocked", "confirmed", "closed"];
const pages = new WeakMap();
const guid = n => "51000000-0000-4000-8000-" + String(n).padStart(12, "0");
const initial = guid(1), id = guid(2), club = guid(3), other = guid(4);
const date = "2028-02-29", policy = { order: "fifo", rejoin: true, minutes: 15 };

export async function prepare(page) {
  const state = { run: initial, binding: club, writes: [], reads: [], found: false };
  pages.set(page, state);
  const deny = route => route.fulfill({ status: 403, json: { error: "denied" } });
  await page.route("**/club/staff/data", deny);
  await page.route(/\/club\/(play|wait)\/data$/, route => {
    const body = route.request().postDataJSON();
    if (body.command) {
      state.writes.push(body);
      return route.fulfill({ status: 503, json: { error: "unavailable" } });
    }
    const clientPartition = state.binding, run = state.run;
    if (body.lookup) {
      state.reads.push(body);
      if (state.offline) return route.fulfill({ status: 503, json: { error: "unavailable" } });
      return route.fulfill({ json: { clientPartition, run, key: body.lookup.key, lookup: true,
        confirmed: state.wrong ? guid(10) : state.found ? id : null, seatCharge: state.charge } });
    }
    if (body.requireClient && !clientPartition) return deny(route);
    const row = { id, revision: 2, date, start: "14:00", court: 2, coach: false, waitingCount: 0,
      waiting: false, canRejoin: true, reserved: false };
    const board = route.request().url().endsWith("/wait/data")
      ? [{ ...row, policy, booked: false, price: 120000, free: false, waiting: state.found, waitingCount: Number(state.found) }]
      : [{ ...row, terms: { minimum: 1, capacity: 1, seats: policy, fee: 100050, cutoffMinutes: 60 },
        phase: "open", deadline: date + "T13:00:00+07:00", count: state.found ? 1 : 0,
        registered: state.found, refunds: 0, refunded: 0, reserved: !state.found,
        offer: state.found ? null : { id: guid(9), until: date + "T13:30:00+07:00" } }];
    const providers = state.found ? ["tbank"] : ["local"];
    return route.fulfill({ json: { run, clientPartition, key: null, changed: null, board, providers } });
  });
}

export async function inspectStates(page, capture) {
  const state = pages.get(page);
  const court = page.url().endsWith("/wait"), section = court ? "wait" : "play";
  const url = "/club/" + section;
  const root = "main[data-club-" + section + "]";
  const ready = root + " [data-" + section + "-ready]";
  const status = root + " > div[role=status]";
  const message = page.locator(status);
  const button = name => page.getByRole("button", { name, exact: true });
  const enter = name => button(name).press("Enter");
  const check = "Проверить заявку", finish = "Завершить сверку", retry = "Повторить запрос";
  const saved = () => page.evaluate(k => sessionStorage.getItem(k), "migo." + section + ".pending.player." + club);
  const send = async () => {
    await enter(court ? "Встать в очередь" : "Принять приглашение");
    await button(retry).waitFor();
    const raw = await saved();
    const { run, command } = JSON.parse(raw);
    assert.deepEqual(state.writes.at(-1), { actor: "player", requireClient: true, run, command });
    assert.equal(command.action, court ? "wait" : "accept");
    if (!court) assert.deepEqual([command.offer, command.fee, command.provider], [guid(9), 100050, "local"]);
    return raw;
  };
  const raw = await send();
  await capture("lost", { url, ready: status });
  state.run = guid(5);
  state.binding = other;
  await page.reload();
  await page.locator(ready).waitFor();
  assert.equal(await saved(), raw);
  assert.equal(state.reads.length, 0);
  assert.equal(await button(retry).count(), 0);
  await capture("other", { url, ready });

  state.binding = club;
  await page.reload();
  await message.waitFor();
  assert.equal(state.reads.length, 1, "After a restart the tab must check the existing command");
  await button(finish).waitFor();
  assert.equal(await button(retry).count(), 0);
  await paintedFocus(message);
  await capture("empty", { url, ready: status });
  state.wrong = true;
  await enter(finish);
  await button(finish).waitFor({ state: "detached" });
  await button(check).waitFor();
  assert.equal(await saved(), raw);
  await capture("wrong", { url, ready: status });
  state.wrong = false;
  state.offline = true;
  await enter(check);
  await message.getByText(/Не удалось проверить/).waitFor();
  assert.equal(await saved(), raw);
  state.offline = false;
  state.binding = other;
  await enter(check);
  await button("Проверить вход").waitFor();
  assert.doesNotMatch(await message.innerText(), /14:00|₽/);
  assert.equal(await saved(), raw);
  await capture("blocked", { url, ready: status });
  state.binding = club;
  await enter("Проверить вход");
  await button(finish).waitFor();
  state.found = true;
  const charge = { currency: "RUB", amount: 100050, provider: "local" };
  const invalid = court ? [charge] : [undefined, { ...charge, amount: 100000 },
    { ...charge, provider: "tbank" }, { ...charge, currency: "USD" }, { ...charge, internal: true }];
  for (const [index, bad] of invalid.entries()) {
    state.charge = bad;
    await Promise.all([page.waitForResponse(r => r.url().endsWith(url + "/data")), enter(index ? check : finish)]);
    await message.getByText(/Не удалось проверить|Клуб выполнил заявку/).waitFor();
    assert.equal(await saved(), raw, "An inconsistent seat charge must keep the original request");
    await button(check).waitFor();
    assert.equal(await button(retry).count(), 0);
    assert.doesNotMatch(await message.innerText(), /Т-Банк|USD|internal/);
  }
  state.charge = court ? undefined : charge;
  await enter(check);
  await message.getByText(/Клуб выполнил заявку/).waitFor();
  await button(court ? "Выйти из очереди" : "Выйти из игры").waitFor();
  const card = (await page.getByRole("article").innerText()).replace(/\s+/g, " ");
  assert.ok(card.includes(court ? "В очереди 1" : "Записались 1 из 1"));
  const notice = (await message.innerText()).replace(/\s/g, "");
  if (court) assert.doesNotMatch(notice, /₽|Симулятор/);
  else assert.match(notice, /1000,5₽.*Симуляторклуба/);
  assert.equal(await saved(), null);
  assert.equal(state.writes.length, 1);
  assert.equal(state.reads.length, 6 + invalid.length);
  for (const body of state.reads) assert.deepEqual(body,
    { actor: "player", run: state.run, lookup: JSON.parse(raw).command, requireClient: true });
  await paintedFocus(message);
  await capture("confirmed", { url, ready });

  state.found = false;
  state.charge = undefined;
  await page.reload();
  const next = await send();
  state.run = guid(6);
  await page.reload();
  await button(finish).waitFor();
  assert.equal(await saved(), next);
  await enter(finish);
  await message.getByText(/Сверка завершена/).waitFor();
  assert.equal(await saved(), null);
  assert.equal(state.writes.length, 2);
  assert.equal(state.reads.length, 8 + invalid.length);
  assert.deepEqual(state.reads.at(-2), state.reads.at(-1));
  assert.deepEqual(state.reads.at(-1).lookup, JSON.parse(next).command);
  await paintedFocus(message);
  await capture("closed", { url, ready });
}
