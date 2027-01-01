// Synthetic signed D2 player. Two trainers can teach the same hour, only one remains after a conflict.
import assert from "node:assert/strict";
import { paintedFocus } from "./stand/painted-focus.mjs";

export const requiredStates = ["empty", "compare", "review", "conflict", "alternatives", "confirmed", "move"];
const sessions = new WeakMap();
const days = ["2044-04-04", "2044-04-05"];
const guid = n => "74000000-0000-0000-0000-" + String(n).padStart(12, "0");
const run = guid(1);
const result = { id: guid(2), number: "MG-0721", version: 1 };
const coaches = ["Михаил Сергеевич", "Александра Константинова-Разумовская", "Отключённый тренер"]
  .map((name, i) => ({ id: i + 5, name, enabled: i < 2, hours: Array(7).fill([9, 21]).flat() }));
const receiptPrice = { currency: "RUB", court: 157550, coach: 62500, total: 220050 };

function calendar(state) {
  const slots = days.flatMap(date => ["09:00", "15:00"].flatMap(start => [1, 2, 3].map(court => {
    const lesson = date === days[1] && start === "15:00";
    const availableCoaches = !lesson || state.booked ? [] : state.conflict ? [6] : [5, 6];
    const available = !(lesson && (court === 3 || state.booked && court === 2));
    const price = court === 1 ? 170000 : receiptPrice.court;
    return { date, start, court, price, coachedPrice: price + receiptPrice.coach, available,
      withCoach: available && availableCoaches.length > 0, availableCoaches, elapsed: false };
  })));
  const booking = { ...result, date: days[1], start: "15:00", court: 2, status: "confirmed", game: false,
    price: receiptPrice.total, player: "Саша", payment: state.paid ? "paid" : "unpaid", coach: true,
    coachId: 6, canAttend: false, canChange: true, fullRefund: true };
  return { days, coaches, slots, coachAvailable: true, clientPartition: guid(3), providers: ["local"],
    bookings: state.booked ? [booking] : [], zone: "Asia/Novosibirsk", coachName: "Тренер" };
}

export async function prepare(page) {
  const state = { calls: [], conflict: false, booked: false, paid: false };
  sessions.set(page, state);
  await page.route("**/club/staff/data", route => route.fulfill({ status: 403, json: { error: "denied" } }));
  await page.route("**/club/gateway", route => {
    const body = route.request().postDataJSON();
    const data = { run, lookup: false, result: null, key: null };
    if (body.lookup || body.command) state.calls.push(body);
    if (!body.command) return route.fulfill({ json: { ...data, calendar: calendar(state) } });
    data.key = body.command.key;
    if (!state.conflict) {
      state.conflict = true;
      return route.fulfill({ status: 409, json: { ...data, error: "busy", calendar: calendar(state) } });
    }
    state.booked = true;
    return route.fulfill({ json: { ...data, result, receiptPrice, calendar: calendar(state) } });
  });
}

export async function inspectStates(page, capture) {
  const state = sessions.get(page);
  const main = page.locator("main#club");
  const section = main.locator("[data-coach-options]");
  const summary = section.locator("summary");
  const hour = section.locator("select[name=lesson-time]");
  const coach = main.locator("select[name=coach]");
  const radio = main.locator('input[name=slot][value="15:00-2"]');
  const next = main.getByRole("button", { name: "К проверке", exact: true });
  const dialog = page.getByRole("dialog");
  const choose = id => section.getByRole("group", { name: coaches[id - 5].name, exact: true })
    .getByRole("button", { name: /^Корт 2 .*15:00/ });
  async function review(id) {
    await choose(id).press("Enter");
    await page.waitForFunction(el => document.activeElement === el, await radio.elementHandle());
    assert.ok(await radio.isChecked());
    assert.equal(await coach.inputValue(), String(id));
    assert.ok(!(await section.evaluate(el => el.open)));
    assert.equal(await radio.evaluate(el => {
      const row = el.closest("label");
      const { x, y, width, height } = row.getBoundingClientRect();
      return parseFloat(getComputedStyle(row).outlineWidth) >= 3 &&
        row.contains(document.elementFromPoint(x + width / 2, y + height / 2));
    }), true);
    await next.press("Enter");
    await dialog.waitFor();
    assert.ok((await dialog.innerText()).includes(coaches[id - 5].name));
    const costs = await dialog.locator('dl[aria-label="Стоимость занятия"] dd').allInnerTexts();
    assert.deepEqual(costs.map(part => part.replace(/[\s₽]/g, "")), ["1575,5", "625", "2200,5"]);
  }
  async function feedback(text) {
    const status = page.locator("main#club > div[role=status]").filter({ hasText: text });
    await status.waitFor();
    await page.waitForFunction(el => document.activeElement === el, await status.elementHandle());
    await paintedFocus(status);
  }

  assert.equal(page.url(), new URL("/club", page.url()).href);
  await summary.press("Enter");
  await section.getByText(/Нет подходящих занятий/).waitFor();
  await capture("empty");
  await main.locator('input[name=date][value="' + days[1] + '"]').press("Space");
  assert.equal(await hour.inputValue(), "15:00");
  assert.match(await hour.locator('option[value="15:00"]').innerText(), /2 тренера/);
  assert.match(await hour.locator('option[value="09:00"]').innerText(), /нет вариантов/);
  await hour.selectOption("09:00");
  assert.equal(await section.getByRole("button").count(), 0);
  await hour.selectOption("15:00");
  assert.equal(await section.getByRole("button").count(), 4);
  assert.equal(await main.locator("#times").innerText(), "Корты без тренера");
  assert.ok(!(await section.innerText()).includes(coaches[2].name));
  assert.equal(await section.getByRole("button", { name: /Корт 3/ }).count(), 0);
  assert.match(await choose(5).innerText(), /2\s?200,5\s?₽/);
  await capture("compare");
  await review(5);
  assert.equal(state.calls.length, 0);
  await capture("review");
  await dialog.getByRole("button", { name: "Забронировать корт" }).press("Enter");
  await feedback("В этот час тренер недоступен");
  assert.ok(await next.isDisabled());
  assert.equal(await main.locator("input[name=slot]:checked").count(), 0);
  await capture("conflict");
  await summary.press("Enter");
  assert.equal(await hour.inputValue(), "15:00");
  assert.match(await hour.locator('option[value="15:00"]').innerText(), /1 тренер/);
  assert.equal(await choose(5).count(), 0);
  assert.equal(await section.getByRole("button").count(), 2);
  const gridStatus = await main.getByText(/На этот день нет свободных часов/).innerText();
  assert.ok(gridStatus.includes(coaches[0].name) && gridStatus.includes("Свободные тренеры"));
  await capture("alternatives");
  await review(6);
  assert.equal(state.calls.length, 1);
  await dialog.getByRole("button", { name: "Забронировать корт" }).press("Enter");
  await feedback("Бронь подтверждена");
  const card = main.getByRole("article").filter({ hasText: result.number });
  await card.waitFor();
  assert.ok((await card.innerText()).includes(coaches[1].name));
  await capture("confirmed");
  state.paid = true;
  await page.reload();
  await card.getByRole("button", { name: "Перенести" }).press("Enter");
  await summary.press("Enter");
  await hour.selectOption("15:00");
  await section.getByText(/Для переноса подходят только варианты/).waitFor();
  assert.equal(await section.getByRole("button").count(), 0);
  await capture("move");
  assert.equal(state.calls.length, 2);
  for (const [i, body] of state.calls.entries()) {
    const key = body.command.key;
    assert.ok(key);
    assert.deepEqual(body, { actor: "player", requireClient: true, run, command: { key, action: "book",
      date: days[1], start: "15:00", court: 2, coach: true, coachId: 5 + i,
      expectedCourtPrice: receiptPrice.court, price: receiptPrice.total } });
  }
  assert.notEqual(state.calls[0].command.key, state.calls[1].command.key);
}
