// Trusted loopback fixture for the staff calendar. Issue no booking or payment commands.
import assert from "node:assert/strict";
import { paintedFocus } from "./stand/painted-focus.mjs";

export const requiredStates = ["retry", "split", "invalid", "free-coach", "solo", "missing", "repair"];
const sessions = new WeakMap();
const run = "43000000-0000-0000-0000-000000000001";
const id = "43000000-0000-0000-0000-000000000002";
const number = "MG-0042";
const original = { date: "2044-01-15", start: "09:00", court: 2 };
const price = { currency: "RUB", court: 187654, coach: 43210, total: 230864 };
const staff = "Александра Константинова-Разумовская";
const days = ["2044-01-15", "2044-01-16"];
const booking = { id, number, date: days[1], start: "15:00", court: 1, version: 3, game: false,
  price: 180000, coach: false, player: "Саша", payment: "unpaid", status: "confirmed",
  canAttend: false, canChange: true, fullRefund: true };

export async function prepare(page) {
  const state = { calls: [], commands: [], mode: "error", hold: null };
  sessions.set(page, state);
  await page.route("**/club/staff/data", route => route.fulfill({ json: {
    actor: "admin", name: staff, view: "a".repeat(32), calendarPartition: "43000000-0000-0000-0000-000000000003" } }));
  await page.route("**/club/gateway", route => {
    const data = route.request().postDataJSON();
    if (data.actor !== "admin" || data.command || data.lookup) {
      state.commands.push(data);
      return route.abort();
    }
    const slots = days.flatMap(date => ["09:00", "15:00"].flatMap(start => [1, 2, 3].map(court => {
      const available = date !== booking.date || start !== booking.start || court !== booking.court;
      return { date, start, court, available, withCoach: available, availableCoaches: available ? [5] : [],
        elapsed: false, price: 135000, coachedPrice: 190000 };
    })));
    return route.fulfill({ json: { run, result: null, key: null, lookup: false, calendar: {
      days, slots, providers: ["local"], zone: "Asia/Novosibirsk", coachName: staff, players: ["player"],
      bookings: [booking], coaches: [{ id: 5, name: staff, enabled: true, hours: Array(7).fill([9, 21]).flat() }] } } });
  });
  await page.route("**/club/staff/receipt", async route => {
    const request = route.request().postDataJSON();
    const mode = state.mode;
    state.calls.push(request);
    if (state.hold) await state.hold.promise;
    if (mode === "error") return route.fulfill({ status: 503, json: { error: "unavailable" } });
    const row = { ...original, number: request.number ?? number, id, kind: "book", currentVersion: 3, price };
    if (mode === "invalid") row.price = { ...price, total: 90000 };
    if (mode === "free") row.price = { ...price, coach: 0, total: price.court };
    if (mode === "solo") row.price = { ...price, coach: null, court: 99999999, total: 99999999 };
    if (mode === "repair") Object.assign(row, { kind: "repair", price: null });
    if (mode === "scale") {
      const coach = { "MG-0051": null, "MG-0052": 0, "MG-0053": 30000 }[request.number];
      row.id = "43000000-0000-0000-0000-00000000" + request.number.slice(3);
      row.price = { ...price, court: 120000, coach, total: 120000 + (coach ?? 0) };
    }
    return route.fulfill({ json: { run, receipt: mode === "missing" ? null : row } });
  });
}

export async function inspectStates(page, capture) {
  const state = sessions.get(page);
  assert.equal(page.url(), new URL("/club", page.url()).href);
  const panel = page.locator("main#club [data-receipt-finder]");
  const toggle = panel.locator("summary");
  const button = name => panel.getByRole("button", { name, exact: true });
  const result = panel.getByRole("status");
  const costs = result.locator('dl[aria-label="Стоимость занятия"]');
  const field = panel.locator("#receipt-ref");
  const submit = button("Найти квитанцию");
  const retry = button("Повторить поиск");
  async function check(text) {
    await result.filter({ hasText: text }).waitFor();
    await page.waitForFunction(node => document.activeElement === node, await result.elementHandle());
    assert.ok(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth), "horizontal overflow");
  }
  async function amounts(expected) {
    const parts = (await costs.locator("dt,dd").allInnerTexts()).map(s => s.replace(/\s+/g, " ").trim());
    assert.deepEqual(parts, expected);
  }
  await toggle.press("Enter");
  await field.fill("0042");
  await field.press("Enter");
  await check("Проверьте соединение");
  await paintedFocus(result);
  assert.equal(await field.inputValue(), "0042");
  await capture("retry");
  state.mode = "split";
  await page.keyboard.press("Shift+Tab");
  assert.ok(await retry.evaluate(node => document.activeElement === node));
  await page.keyboard.press("Enter");
  await check("Бронь № " + number);
  const split = ["Аренда корта", "1 876,54 ₽", "Тренер", "432,1 ₽", "Итого", "2 308,64 ₽"];
  await amounts(split);
  assert.match(await result.innerText(), /Стоимость в расписании · 1\s?800\s?₽/);
  assert.deepEqual(state.calls, [{ run, number }, { run, number }]);
  await paintedFocus(result);
  await capture("split");
  await button("По времени").press("Space");
  await panel.locator("#receipt-date").fill(original.date);
  await panel.locator("[name=original-time]").selectOption(original.start);
  await panel.locator("[name=original-court]").selectOption("2");
  await submit.press("Enter");
  await check("Бронь № " + number);
  await amounts(split);
  assert.deepEqual(state.calls.at(-1), { run, ...original });

  state.mode = "invalid";
  await submit.press("Enter");
  await check("Не удалось сверить квитанцию");
  assert.equal(await costs.count(), 0);
  await capture("invalid");
  state.mode = "free";
  await retry.press("Enter");
  await check("Без доплаты");
  await amounts(["Аренда корта", "1 876,54 ₽", "Тренер", "Без доплаты", "Итого", "1 876,54 ₽"]);
  await capture("free-coach");

  // A cancelled read must not replace the results of a newer search.
  const gate = state.hold = Promise.withResolvers();
  const arrived = page.waitForRequest("**/club/staff/receipt");
  await submit.press("Enter");
  await arrived;
  try {
    await button("Отменить поиск").press("Enter");
    await button("По номеру").press("Enter");
    assert.equal(await field.inputValue(), "0042");
    state.hold = null;
    state.mode = "solo";
    await field.fill("9223372036854775807");
    await field.press("Enter");
    await check("Корт без тренера");
  } finally { gate.resolve(); state.hold = null; }
  await amounts(["Корт без тренера", "999 999,99 ₽"]);
  assert.equal(await result.getByRole("link").count(), 0);
  await capture("solo");
  state.mode = "missing";
  await field.press("Enter");
  await check("Однозначного совпадения нет");
  assert.equal(await costs.count(), 0);
  await capture("missing");
  state.mode = "repair";
  await field.press("Enter");
  await check("Ремонт №");
  assert.doesNotMatch(await result.innerText(), /₽|Стоимость/);
  await capture("repair");

  await toggle.press("Enter");
  await toggle.press("Enter");
  await field.waitFor();
  assert.equal(await field.inputValue(), "");
  assert.equal(await result.count(), 0);
  state.mode = "split";
  await field.fill(number);
  await field.press("Enter");
  await check("Запись перенесли");
  await page.keyboard.press("Tab");
  const link = result.getByRole("link", { name: "Открыть текущую запись" });
  assert.ok(await link.evaluate(node => document.activeElement === node), "Tab should reach the current booking link");
  await page.keyboard.press("Enter");
  const card = page.getByRole("article").filter({ hasText: number });
  await card.waitFor();
  await page.waitForFunction(node => document.activeElement === node, await card.elementHandle());
  assert.match(await card.innerText(), /15:00–16:00/);
  if (page.viewportSize()?.width === 320) {
    await page.evaluate(() => { document.documentElement.style.fontSize = "150%"; });
    state.mode = "scale";
    for (const [digits, parts] of [
      ["0051", ["Корт без тренера", "1 200 ₽"]],
      ["0052", ["Аренда корта", "1 200 ₽", "Тренер", "Без доплаты", "Итого", "1 200 ₽"]],
      ["0053", ["Аренда корта", "1 200 ₽", "Тренер", "300 ₽", "Итого", "1 500 ₽"]],
    ]) {
      await toggle.press("Enter");
      await toggle.press("Enter");
      await field.waitFor();
      assert.equal(await field.inputValue(), "");
      assert.equal(await result.count(), 0);
      await page.keyboard.press("Tab");
      await page.keyboard.press("Tab");
      await page.keyboard.press("Tab");
      assert.ok(await field.evaluate(node => document.activeElement === node), "Expected focus on the reference field");
      await page.keyboard.type(digits);
      await page.keyboard.press("Enter");
      await check("Бронь № MG-" + digits);
      await amounts(parts);
      assert.match(await result.innerText(), /Оплату проверяйте отдельно/);
      assert.match(await result.innerText(), /09:00–10:00 · Корт 2/);
      assert.ok(await result.evaluate(node => {
        const box = node.getBoundingClientRect();
        return box.top < innerHeight && box.bottom > 0 && node.scrollWidth <= node.clientWidth;
      }));
    }
  }
  assert.deepEqual(state.commands, []);
}
