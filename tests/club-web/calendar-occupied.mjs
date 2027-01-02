// Trusted staff calendar fixture. The second court becomes occupied during review.
import assert from "node:assert/strict";
import { paintedFocus } from "./stand/painted-focus.mjs";

export const requiredStates = ["busy", "record", "retry", "confirmed", "refreshed"];
const sessions = new WeakMap();
const run = "62000000-0000-4000-8000-000000000001";
const date = "2028-02-29", start = "14:00";
const occupied = { id: "62000000-0000-4000-8000-000000000002", number: "MG-0002", date, start, court: 2,
  version: 1, status: "confirmed", player: "Саша", game: false, price: 120000, coach: false, payment: "unpaid",
  canChange: true, canAttend: false, fullRefund: true };
const previous = { ...occupied, id: "62000000-0000-4000-8000-000000000003", number: "MG-0001",
  version: 2, status: "cancelled", canChange: false };
const replacement = { ...occupied, id: "62000000-0000-4000-8000-000000000004", number: "MG-0003",
  court: 1, player: "Женя" };

export async function prepare(page) {
  const calls = [];
  sessions.set(page, calls);
  await page.route("**/club/staff/data", route => route.fulfill({ json: {
    actor: "admin", name: "Александра Константинова-Разумовская", view: "a".repeat(32),
    calendarPartition: "62000000-0000-4000-8000-000000000005" } }));
  await page.route("**/club/gateway", route => {
    const body = route.request().postDataJSON();
    calls.push(body);
    if (body.lookup || body.actor !== "admin") return route.abort();
    const phase = calls.filter(r => r.command).length;
    const bookings = [previous, occupied, replacement].slice(0, phase + 1);
    const slots = [1, 2].map(court => {
      const available = !bookings.some(b => b.court === court && b.status !== "cancelled");
      return { date, start, court, available, withCoach: false, availableCoaches: [],
        elapsed: false, price: 120000, coachedPrice: 200000 };
    });
    const data = { run, key: body.command?.key ?? null, lookup: false, result: null,
      calendar: { days: [date], slots, bookings, zone: "Asia/Novosibirsk", players: ["player", "guest"],
        providers: ["local"], coachName: "Тренер", coaches: [] } };
    if (!body.command) return route.fulfill({ json: data });
    if (phase === 1) return route.fulfill({ status: 409, json: { ...data, error: "busy" } });
    if (phase !== 2) return route.abort();
    const { id, number, version } = replacement;
    return route.fulfill({ json: { ...data, result: { id, number, version },
      receiptPrice: { currency: "RUB", court: 120000, coach: null, total: 120000 } } });
  });
}

export async function inspectStates(page, capture) {
  const calls = sessions.get(page);
  assert.equal(page.url(), new URL("/club", page.url()).href);
  const records = page.getByRole("region", { name: "Записи на день" });
  const payment = records.locator("[name=record-payment]");
  const customer = page.locator("select[name=customer]");
  const next = page.getByRole("button", { name: "К проверке", exact: true });
  const notice = page.locator("main#club > div[role=status]");
  const dialog = page.getByRole("dialog");
  const save = dialog.getByRole("button", { name: "Забронировать корт" });
  const atRecord = { url: "/club#booking-" + occupied.id, ready: "#records [name=record-payment]" };
  async function checkNotice(text) {
    const feedback = notice.filter({ hasText: text });
    await feedback.waitFor();
    // The effect that moves focus runs after the reply has been rendered.
    await page.waitForFunction(n => document.activeElement === n, await feedback.elementHandle());
    await paintedFocus(feedback);
  }
  async function review(court) {
    await page.locator('input[name=slot][value="' + start + '-' + court + '"]').press("Space");
    await next.press("Enter");
    await save.waitFor();
    assert.match(await dialog.innerText(), /Женя/);
  }
  await payment.selectOption("paid");
  await customer.selectOption("guest");
  await review(2);
  await save.press("Enter");
  await checkNotice("заня");
  assert.ok(await next.isDisabled());
  assert.equal(await customer.inputValue(), "guest");
  assert.equal(await payment.inputValue(), "paid");
  assert.equal(await records.getByRole("article").count(), 0);
  await capture("busy");
  const link = notice.getByRole("link");
  assert.equal(await link.count(), 1);
  assert.equal(await link.getAttribute("href"), "#booking-" + occupied.id);
  assert.match(await notice.innerText(), /Бронь не создана/);
  assert.doesNotMatch(await notice.innerText(), /MG-0001/);
  await page.keyboard.press("Tab");
  await paintedFocus(link);
  await page.keyboard.press("Enter");
  const row = records.getByRole("article").filter({ hasText: occupied.number });
  await row.waitFor();
  await page.waitForFunction(n => document.activeElement === n, await row.elementHandle());
  assert.equal(await payment.inputValue(), "");
  assert.equal(calls.length, 2);
  await capture("record", atRecord);
  await review(1);
  assert.equal(await notice.count(), 0);
  await capture("retry", atRecord);
  await save.press("Enter");
  await checkNotice("Бронь подтверждена · № " + replacement.number);
  await capture("confirmed", atRecord);
  await page.getByRole("button", { name: "Обновить", exact: true }).press("Enter");
  await page.locator('fieldset[data-club-calendar][aria-busy=false]').waitFor();
  assert.equal(await records.getByRole("article").count(), 3);
  assert.match(await records.getByRole("article").filter({ hasText: replacement.number }).innerText(), /Корт 1 · Женя/);
  assert.match(await row.innerText(), /Корт 2 · Саша/);
  assert.equal(calls.length, 4);
  assert.deepEqual([calls[0], calls[3]], [{ actor: "admin" }, { actor: "admin" }]);
  for (const [i, court] of [[1, 2], [2, 1]]) {
    const key = calls[i].command.key;
    assert.ok(key);
    assert.deepEqual(calls[i], { actor: "admin", run, command: { key, action: "book", customer: "guest",
      date, start, court, coach: false, price: 120000 } });
  }
  assert.notEqual(calls[1].command.key, calls[2].command.key);
  await capture("refreshed", atRecord);
}
