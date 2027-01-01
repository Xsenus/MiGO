// Loopback fixture. The profile picker must never open the slot of a signed D2 client.
import assert from "node:assert/strict";
import { paintedFocus } from "./stand/painted-focus.mjs";

export const requiredStates = ["review", "lost", "login", "public", "other", "mismatch", "recovered"];
const pages = new WeakMap();
const guid = n => "62000000-0000-0000-0000-" + String(n).padStart(12, "0");
const owner = guid(1), other = guid(2), original = guid(3), current = guid(4);
const savedSlot = "migo.local-club.v2." + owner + ".player.pending";
const day = "2044-04-04";
const receipt = { id: guid(5), number: "MG-7856", version: 2 };

function calendar(clientPartition, provider) {
  const personal = clientPartition === owner;
  const slots = [1, 2, 3].map(court => {
    const available = court !== 2;
    return { date: day, start: "14:00", court, price: 164083, coachedPrice: 214083,
      available, elapsed: false, withCoach: available };
  });
  const row = { ...receipt, version: provider ? 2 : 1, date: day, start: "14:00", court: 2, coach: false, game: false,
    price: 164083, player: "Саша", payment: provider ? "paid" : "unpaid", provider, status: "confirmed",
    canAttend: false, canChange: true, fullRefund: true };
  return { clientPartition, days: [day], slots, bookings: personal ? [row] : [], zone: "Asia/Novosibirsk",
    coachName: "Александра Константинова-Разумовская", providers: ["local", "yookassa", "tbank"] };
}

export async function prepare(page) {
  const state = { run: original, binding: owner, mode: "lost", calls: [] };
  pages.set(page, state);
  await page.route("**/club/staff/data", route => route.fulfill({ status: 403, json: { error: "denied" } }));
  await page.route("**/club/gateway", route => {
    const body = route.request().postDataJSON();
    const cmd = body.command ?? body.lookup;
    if (cmd) state.calls.push(body);
    const reply = { run: state.run, key: cmd?.key ?? null, lookup: !!body.lookup, result: null,
      calendar: calendar(state.binding) };
    if (!cmd) return route.fulfill({ json: reply });
    if (body.command) return route.fulfill({ status: 503, json: {} });
    if (state.run !== body.run) return route.fulfill({ status: 409, json: { ...reply, error: "reset" } });
    if (state.mode === "denied") return route.fulfill({ status: 403, json: { error: "denied" } });
    const provider = state.mode === "mismatch" ? "yookassa" : "tbank";
    const binding = state.mode === "changed" ? other : state.binding;
    return route.fulfill({ json: { ...reply, result: receipt, calendar: calendar(binding, provider) } });
  });
}

export async function inspectStates(page, capture) {
  const state = pages.get(page);
  assert.equal(page.url(), new URL("/club", page.url()).href);
  const calendar = page.locator("main#club [data-club-calendar]");
  assert.equal(await calendar.count(), 1);
  const button = name => page.getByRole("button", { name, exact: true });
  const card = page.getByRole("article").filter({ hasText: receipt.number });
  const check = button("Проверить результат");
  const raw = () => page.evaluate(slot => sessionStorage.getItem(slot), savedSlot);
  async function feedback(text, id, hidden = false) {
    const node = page.locator("main#club > div[role=status]").filter({ hasText: text });
    await node.waitFor();
    await page.waitForFunction(el => document.activeElement === el, await node.elementHandle());
    assert.equal(await calendar.count(), hidden ? 0 : 1);
    assert.equal(await button("Повторить запрос").count(), 0);
    if (id) {
      await paintedFocus(node);
      await capture(id, hidden ? { url: "/club", ready: "main#club > div[role=status]" } : undefined);
    }
  }

  await card.getByRole("button", { name: "Оплатить" }).press("Enter");
  const dialog = page.getByRole("dialog");
  await dialog.locator("select").selectOption("tbank");
  await capture("review");
  await button("Подтвердить тестовую оплату").press("Enter");
  await feedback("Ответ не получен", "lost");
  const rawRequest = await raw();
  const { command, run } = JSON.parse(rawRequest);
  assert.equal(run, original);
  assert.ok(command.key);
  assert.deepEqual(command, { key: command.key, action: "pay", id: receipt.id, version: 1, provider: "tbank" });
  const write = { actor: "player", requireClient: true, command, run };
  const lookup = run => ({ actor: "player", requireClient: true, lookup: command, run });
  assert.deepEqual(state.calls, [write]);
  for (const mode of ["changed", "denied"]) {
    state.mode = mode;
    await check.press("Enter");
    await feedback("подтвердите тот же профиль", mode === "denied" ? "login" : null, true);
    assert.equal(await raw(), rawRequest);
    assert.equal(await card.count(), 0);
  }
  assert.deepEqual(state.calls, [write, lookup(original), lookup(original)]);

  state.run = current;
  for (const [binding, id] of [[null, "public"], [other, "other"]]) {
    state.binding = binding;
    await page.reload();
    await calendar.waitFor();
    assert.equal(await check.count() + await card.count(), 0);
    assert.equal(await raw(), rawRequest);
    assert.equal(state.calls.length, 3);
    await capture(id);
  }

  state.binding = owner;
  state.mode = "mismatch";
  await page.reload();
  await feedback("Не удалось сверить", "mismatch", true);
  assert.equal(await raw(), rawRequest);
  assert.deepEqual(state.calls.slice(3), [lookup(current)]);
  state.mode = "found";
  await page.keyboard.press("Tab");
  assert.ok(await check.evaluate(el => document.activeElement === el));
  await page.keyboard.press("Enter");
  await feedback("Тестовая оплата прошла · № " + receipt.number, "recovered");
  assert.match((await card.innerText()).replace(/\s+/g, " "), /Оплачено · Т-Банк/);
  assert.deepEqual(state.calls.slice(4), [lookup(original), lookup(current)]);
  assert.equal(await raw(), null);
  assert.equal(await button("Оплатить").count(), 0);
}
