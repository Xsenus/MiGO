// Trusted loopback fixture for a signed player's original receipt. No commands.
import assert from "node:assert/strict";
import { paintedFocus } from "./stand/painted-focus.mjs";

export const requiredStates = ["retry", "found", "slot", "mismatch", "denied", "missing", "card", "public"];
const sessions = new WeakMap();
const run = "63000000-0000-0000-0000-000000000001";
const binding = "63000000-0000-0000-0000-000000000002";
const id = "63000000-0000-0000-0000-000000000003";
const number = "MG-0042";
const days = ["2044-01-15", "2044-01-16"];
const original = { date: days[0], start: "09:00", court: 2 };
const price = { currency: "RUB", court: 187654, coach: 43210, total: 230864 };
const booking = { id, number, date: days[1], start: "15:00", court: 1, version: 3, game: false,
  price: 180000, coach: false, player: "Саша", payment: "unpaid", status: "confirmed",
  canAttend: false, canChange: true, fullRefund: true };

export async function prepare(page) {
  const state = { binding, calls: [], commands: [], mode: "error" };
  sessions.set(page, state);
  await page.route("**/club/staff/data", route => route.fulfill({ status: 403, json: { error: "denied" } }));
  await page.route("**/club/gateway", route => {
    const body = route.request().postDataJSON();
    if (body.command || body.lookup) {
      state.commands.push(body);
      return route.abort();
    }
    const slots = days.flatMap(date => ["09:00", "15:00"].flatMap(start => [1, 2, 3].map(court => {
      const available = date !== booking.date || start !== booking.start || court !== booking.court;
      return { date, start, court, available, withCoach: available, elapsed: false, price: 135000, coachedPrice: 190000 };
    })));
    return route.fulfill({ json: { run, result: null, key: null, lookup: false, calendar: {
      clientPartition: state.binding, days, slots, providers: ["local"], zone: "Asia/Novosibirsk",
      coachName: "Александра Константинова-Разумовская", bookings: state.binding ? [booking] : [] } } });
  });
  await page.route("**/club/receipt", route => {
    state.calls.push(route.request().postDataJSON());
    const mode = state.mode;
    if (mode === "error") return route.fulfill({ status: 503, json: { error: "unavailable" } });
    if (mode === "denied") return route.fulfill({ status: 403, json: { error: "denied" } });
    const row = { ...original, number, id, kind: "book", currentVersion: 3, price };
    if (mode === "repair") Object.assign(row, { kind: "repair", price: null });
    return route.fulfill({ json: { run, clientPartition: mode === "mismatch" ? id : binding,
      receipt: mode === "missing" ? null : row } });
  });
}

export async function inspectStates(page, capture) {
  const state = sessions.get(page);
  assert.equal(page.url(), new URL("/club", page.url()).href);
  const panel = page.locator("main#club [data-receipt-finder]");
  const button = name => panel.getByRole("button", { name, exact: true });
  const result = panel.getByRole("status");
  const costs = result.locator('dl[aria-label="Стоимость занятия"]');
  const field = panel.locator("#receipt-ref");
  const submit = button("Найти квитанцию");
  const retry = button("Повторить поиск");
  async function checkSelection() {
    const selection = await page.getByRole("group", { name: "Выбор", exact: true }).boundingBox();
    const records = await page.locator("#records").boundingBox();
    assert.ok(selection.y + selection.height <= records.y + 1, "The selection covers the player's bookings");
  }
  async function check(text) {
    await result.filter({ hasText: text }).waitFor();
    await page.waitForFunction(node => document.activeElement === node, await result.elementHandle());
    assert.ok(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth));
    await checkSelection();
  }
  await panel.locator("summary").press("Enter");
  await field.fill("0042");
  await field.press("Enter");
  await check("Проверьте соединение");
  await paintedFocus(result);
  assert.equal(await field.inputValue(), "0042");
  await capture("retry");
  state.mode = "found";
  await page.keyboard.press("Shift+Tab");
  assert.ok(await retry.evaluate(node => document.activeElement === node));
  await page.keyboard.press("Enter");
  await check("Бронь № " + number);
  const parts = (await costs.locator("dt,dd").allInnerTexts()).map(s => s.replace(/\s+/g, " ").trim());
  assert.deepEqual(parts, ["Аренда корта", "1 876,54 ₽", "Тренер", "432,1 ₽", "Итого", "2 308,64 ₽"]);
  assert.match(await result.innerText(), /Стоимость в расписании · 1\s?800\s?₽/);
  assert.match(await result.innerText(), /Оплату проверяйте отдельно/);
  const byNumber = { actor: "player", query: { run, number } };
  assert.deepEqual(state.calls, [byNumber, byNumber]);
  await paintedFocus(result);
  await capture("found");
  await button("По времени").press("Space");
  await panel.locator("#receipt-date").fill(original.date);
  await panel.locator("[name=original-time]").selectOption(original.start);
  await panel.locator("[name=original-court]").selectOption("2");
  await submit.press("Enter");
  await check("Бронь № " + number);
  assert.deepEqual(state.calls.at(-1), { actor: "player", query: { run, ...original } });
  await capture("slot");

  for (const [mode, text] of [["mismatch", "Не удалось сверить"], ["repair", "Не удалось сверить"],
    ["denied", "Войдите в свой профиль"], ["missing", "Однозначного совпадения нет"]]) {
    state.mode = mode;
    await panel.locator('[type="submit"]').press("Enter");
    await check(text);
    assert.equal(await costs.count(), 0);
    assert.doesNotMatch(await result.innerText(), /MG-|₽/);
    if (mode !== "repair") await capture(mode);
  }
  state.mode = "found";
  await submit.press("Enter");
  await check("Бронь № " + number);
  await page.keyboard.press("Tab");
  const link = result.getByRole("link", { name: "Открыть текущую запись" });
  assert.ok(await link.evaluate(node => document.activeElement === node));
  await page.keyboard.press("Enter");
  const card = page.getByRole("article").filter({ hasText: number });
  await card.waitFor();
  await page.waitForFunction(node => document.activeElement === node, await card.elementHandle());
  assert.match(await card.innerText(), /15:00–16:00/);
  await checkSelection();
  await capture("card", { url: "/club#booking-" + id, ready: "article#booking-" + id });
  state.binding = null;
  await page.reload();
  await page.goto(new URL("/club", page.url()).href);
  await page.locator("main#club [data-club-calendar]").waitFor();
  assert.equal(await panel.count(), 0);
  assert.deepEqual(state.commands, []);
  await capture("public");
}
