// An administrator reviews one version while a colleague moves the same booking.
import assert from "node:assert/strict";
import { paintedFocus } from "./stand/painted-focus.mjs";

export const requiredStates = ["stale", "record", "cancel", "review", "confirmed", "refreshed"];
const sessions = new WeakMap();
const run = "63000000-0000-4000-8000-000000000001";
const days = ["2028-02-29", "2028-03-01"];
const id = "63000000-0000-4000-8000-000000000002", number = "MG-1234567890123456789";
const original = { id, number, date: days[0], start: "14:00", court: 3, version: 1, status: "confirmed",
  player: "Саша", game: false, price: 120000, coach: false, payment: "unpaid",
  canChange: true, canAttend: false, fullRefund: true };
const versions = [original, { ...original, version: 2, date: days[1], start: "15:00", court: 1 },
  { ...original, version: 3, date: days[1], start: "15:00", court: 2 },
  { ...original, version: 4, date: days[1], start: "14:00", court: 1 }];

export async function prepare(page) {
  const calls = [];
  sessions.set(page, calls);
  await page.route("**/club/staff/data", route => route.fulfill({ json: {
    actor: "admin", name: "Александра Константинова-Разумовская", view: "a".repeat(32),
    calendarPartition: "63000000-0000-4000-8000-000000000003" } }));
  await page.route("**/club/gateway", route => {
    const body = route.request().postDataJSON();
    calls.push(body);
    const booking = versions[calls.filter(r => r.command).length];
    if (!booking || body.lookup || body.actor !== "admin") return route.abort();
    const slots = days.flatMap(date => ["14:00", "15:00"].flatMap(start => [1, 2, 3].map(court => ({
      date, start, court, available: date !== booking.date || start !== booking.start || court !== booking.court,
      withCoach: false, availableCoaches: [], elapsed: false, price: 120000, coachedPrice: 200000,
    }))));
    const data = { run, key: body.command?.key ?? null, lookup: false, result: null,
      calendar: { days, slots, bookings: [booking], zone: "Asia/Novosibirsk", players: ["player", "guest"],
        providers: ["local"], coachName: "Тренер", coaches: [] } };
    if (!body.command) return route.fulfill({ json: data });
    if (booking.version < 4) return route.fulfill({ status: 409, json: { ...data, error: "stale" } });
    return route.fulfill({ json: { ...data, result: { id, number, version: booking.version },
      receiptPrice: { currency: "RUB", court: 120000, coach: null, total: 120000 } } });
  });
}

export async function inspectStates(page, capture) {
  const calls = sessions.get(page);
  assert.equal(page.url(), new URL("/club", page.url()).href);
  const records = page.getByRole("region", { name: "Записи на день" });
  const row = records.getByRole("article").filter({ hasText: number });
  const court = records.locator("[name=record-court]");
  const payment = records.locator("[name=record-payment]");
  const dialog = page.getByRole("dialog");
  const notice = page.locator("main#club > div[role=status]");
  const comparison = notice.locator('dl[aria-label="Сравнение времени записи"]');
  const atRecord = { url: "/club#booking-" + id, ready: "#records [name=record-payment]" };
  const press = (parent, name) => parent.getByRole("button", { name, exact: true }).press("Enter");
  async function feedback(text) {
    const target = notice.filter({ hasText: text });
    await target.waitFor();
    await page.waitForFunction(n => document.activeElement === n, await target.elementHandle());
    await paintedFocus(target);
    assert.ok((await target.innerText()).includes(number));
  }
  async function review(slot) {
    await press(row, "Перенести");
    await page.locator('input[name=slot][value="' + slot + '"]').press("Space");
    await press(page, "К проверке");
    await dialog.waitFor();
    assert.ok((await dialog.innerText()).includes(number));
  }
  async function compare(labels, times) {
    assert.equal(await comparison.count(), 1);
    assert.deepEqual(await comparison.locator("dt").allInnerTexts(), labels);
    // WebKit can drop whitespace at the soft wrap before the time range.
    const values = comparison.locator("dd");
    assert.deepEqual(await values.allTextContents(), times);
    for (const value of await values.all()) assert.ok(await value.locator("span").isVisible());
  }
  await court.selectOption("3");
  await payment.selectOption("unpaid");
  await review("15:00-2");
  await press(dialog, "Подтвердить перенос");
  await feedback("Перенос не выполнен.");
  assert.equal(await court.inputValue(), "3");
  assert.equal(await row.count(), 0);
  await capture("stale");
  await compare(["Было", "Вы выбрали", "Сейчас"], [
    "29 февраля · 14:00–15:00 · Корт 3", "29 февраля · 15:00–16:00 · Корт 2", "1 марта · 15:00–16:00 · Корт 1"]);
  const link = notice.getByRole("link");
  assert.equal(await link.getAttribute("href"), "#booking-" + id);
  await page.keyboard.press("Tab");
  await paintedFocus(link);
  await page.keyboard.press("Enter");
  await row.waitFor();
  await page.waitForFunction(n => document.activeElement === n, await row.elementHandle());
  assert.equal(await page.locator("input[name=date]:checked").inputValue(), days[1]);
  assert.equal(await court.inputValue(), "");
  assert.equal(await payment.inputValue(), "unpaid");
  assert.equal(calls.length, 2);
  assert.ok(await comparison.isVisible());
  await capture("record", atRecord);

  await press(row, "Отменить");
  await press(dialog, "Отменить бронь");
  await feedback("Отмена не выполнена.");
  await compare(["Было", "Сейчас"], ["1 марта · 15:00–16:00 · Корт 1", "1 марта · 15:00–16:00 · Корт 2"]);
  await capture("cancel", atRecord);
  await review("14:00-1");
  assert.equal(await comparison.count(), 0);
  assert.match(await dialog.innerText(), /15:00–16:00, корт 2/);
  await capture("review", atRecord);
  await press(dialog, "Подтвердить перенос");
  await feedback("Бронь перенесена");
  await capture("confirmed", atRecord);
  await press(page, "Обновить");
  await page.locator('fieldset[data-club-calendar][aria-busy=false]').waitFor();
  assert.match(await row.innerText(), /14:00–15:00/);
  assert.match(await row.innerText(), /Корт 1 · Саша/);
  assert.equal(calls.length, 5);
  assert.deepEqual([calls[0], calls[4]], [{ actor: "admin" }, { actor: "admin" }]);
  const keys = new Set();
  for (const [version, action, changes] of [
    [1, "move", { date: days[0], start: "15:00", court: 2, coach: false, price: 120000 }],
    [2, "cancel", {}],
    [3, "move", { date: days[1], start: "14:00", court: 1, coach: false, price: 120000 }],
  ]) {
    const key = calls[version].command.key;
    assert.ok(key && !keys.has(key));
    keys.add(key);
    assert.deepEqual(calls[version], { actor: "admin", run, command: { key, action, id, version, ...changes } });
  }
  await capture("refreshed", atRecord);
}
