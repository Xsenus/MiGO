// Trusted calendar responses. Returning to a signed staff tab must never submit a draft.
import assert from "node:assert/strict";
import { paintedFocus } from "./stand/painted-focus.mjs";
import { returnToDesk, tabVisibility } from "./stand/tab-visibility.mjs";

export const requiredStates = ["draft", "reading", "kept", "dialog", "failed", "busy", "unknown", "changed"];
const sessions = new WeakMap();
const days = ["2028-02-29", "2028-03-01"];
const run = "65000000-0000-4000-8000-000000000001";
const occupied = { id: "65000000-0000-4000-8000-000000000002", number: "MG-0001", date: days[1],
  start: "14:00", court: 1, version: 1, status: "confirmed", player: "Саша", game: false, price: 120000,
  coach: false, payment: "unpaid", canChange: true, canAttend: false, fullRefund: true };
const booked = { ...occupied, id: "65000000-0000-4000-8000-000000000003", number: "MG-1234567890123456789",
  start: "15:00", court: 2, player: "Женя" };
const moved = { ...booked, version: 2, date: days[0], price: 160000, court: 1 };

export async function prepare(page) {
  const calls = [], gate = Promise.withResolvers(), recheck = Promise.withResolvers();
  sessions.set(page, { calls, gate, recheck });
  await page.route("**/club/staff/data", route => route.fulfill({ json: {
    actor: "admin", name: "Александра Константинова-Разумовская", view: "c".repeat(32),
    calendarPartition: "65000000-0000-4000-8000-000000000004" } }));
  await page.route("**/club/gateway", async route => {
    const body = route.request().postDataJSON();
    const phase = calls.length;
    calls.push(body);
    if (phase > 6 || body.actor !== "admin" || !!body.command !== (phase === 4) || !!body.lookup !== (phase === 5))
      return route.abort();
    if (phase === 1) await gate.promise;
    if (phase === 6) await recheck.promise;
    if (phase === 2 || phase === 4) return route.fulfill({ status: 503, json: {} });
    const bookings = phase < 3 ? [] : phase < 5 ? [occupied] : [occupied, phase === 5 ? booked : moved];
    const slots = days.flatMap(date => ["14:00", "15:00"].flatMap(start => [1, 2].map(court => ({
      date, start, court, available: !bookings.some(b => date === b.date && start === b.start && court === b.court),
      withCoach: false, availableCoaches: [], elapsed: false, price: date === days[1] ? 120000 : 160000,
      coachedPrice: 220000,
    }))));
    const data = { run, key: body.lookup?.key ?? null, lookup: !!body.lookup, result: null,
      calendar: { days, slots, bookings, zone: "Asia/Novosibirsk", players: ["player", "guest"],
        providers: ["local"], coachName: "Тренер", coaches: [] } };
    if (!body.lookup) return route.fulfill({ json: data });
    const { id, number, version } = booked;
    return route.fulfill({ json: { ...data, result: { id, number, version },
      receiptPrice: { currency: "RUB", court: 120000, coach: null, total: 120000 } } });
  });
}

export async function inspectStates(page, capture) {
  const { calls, gate, recheck } = sessions.get(page);
  assert.equal(page.url(), new URL("/club", page.url()).href);
  const calendar = page.locator("main#club [data-club-calendar]");
  const payment = page.locator("main#club #records [name=record-payment]");
  const customer = calendar.locator("[name=customer]");
  const first = calendar.locator('input[name=slot][value="14:00-1"]');
  const second = calendar.locator('input[name=slot][value="15:00-2"]');
  const check = page.getByRole("button", { name: "К проверке", exact: true });
  const dialog = page.getByRole("dialog");
  const notice = page.locator("main#club > div[role=status]");
  async function focused(node) {
    await node.waitFor();
    await page.waitForFunction(n => document.activeElement === n, await node.elementHandle());
  }
  async function protectedReturn() {
    // The existing staff shell checks its session. The calendar must stay idle.
    const count = calls.length;
    const [access] = await Promise.all([
      page.waitForResponse(r => r.url().endsWith("/club/staff/data")), returnToDesk(page),
    ]);
    await access.finished();
    assert.equal(calls.length, count);
  }
  await calendar.locator('input[name=date][value="' + days[1] + '"]').press("Space");
  await payment.selectOption("unpaid");
  await customer.selectOption("guest");
  await first.press("Space");
  await capture("draft");
  await tabVisibility(page, false);
  await tabVisibility(page, true);
  assert.equal(calls.length, 1);
  try {
    await tabVisibility(page, false);
    await page.locator('main#club [data-club-calendar][aria-busy=true]').waitFor({ timeout: 2500 });
    await protectedReturn();
    await tabVisibility(page, false);
    await capture("reading");
    assert.equal(calls.length, 2);
  } finally { gate.resolve(); }
  await page.locator('[data-club-calendar][aria-busy=false]').waitFor();
  await focused(first);
  assert.ok(await first.isChecked());
  assert.equal(await payment.inputValue(), "unpaid");
  assert.equal(await customer.inputValue(), "guest");
  assert.equal(await calendar.locator("input[name=date]:checked").inputValue(), days[1]);
  await capture("kept");
  await check.press("Enter");
  await dialog.waitFor();
  await protectedReturn();
  assert.ok(await dialog.isVisible());
  assert.match(await dialog.innerText(), /Женя/);
  await capture("dialog");
  await page.keyboard.press("Escape");
  await focused(check);

  await returnToDesk(page);
  await focused(notice.filter({ hasText: "Не удалось обновить расписание" }));
  await paintedFocus(notice);
  assert.ok(await first.isChecked());
  await protectedReturn();
  await capture("failed");
  await notice.getByRole("button", { name: "Обновить расписание" }).press("Enter");
  await focused(notice.filter({ hasText: "Это время уже заняли" }));
  assert.equal(await calendar.locator("input[name=slot]:checked").count(), 0);
  assert.ok(await check.isDisabled());
  assert.equal(await customer.inputValue(), "guest");
  assert.equal(await payment.inputValue(), "unpaid");
  await capture("busy");

  await second.press("Space");
  await check.press("Enter");
  await dialog.getByRole("button", { name: "Забронировать корт" }).press("Enter");
  await focused(notice.filter({ hasText: "Ответ не получен" }));
  await protectedReturn();
  assert.equal(calls.length, 5);
  await capture("unknown");
  await notice.getByRole("button", { name: "Проверить результат" }).press("Enter");
  await focused(notice.filter({ hasText: booked.number }));
  try {
    await returnToDesk(page);
    await page.locator('main#club [data-club-calendar][aria-busy=true]').waitFor();
    await payment.focus();
    await focused(payment);
  } finally { recheck.resolve(); }
  await notice.filter({ hasText: "После этого запись изменили." }).waitFor();
  await focused(payment);
  await paintedFocus(payment);
  assert.equal(await payment.inputValue(), "unpaid");
  const current = notice.getByText("29 февраля · 15:00–16:00 · Корт 1", { exact: true });
  assert.ok(await current.isVisible());
  const time = current.locator("span");
  assert.equal(await time.innerText(), "15:00–16:00 · Корт 1");
  assert.ok(await time.evaluate(n => n.clientHeight < 1.5 * parseFloat(getComputedStyle(n).lineHeight)));
  assert.equal(await notice.getByRole("link").getAttribute("href"), "#booking-" + booked.id);
  assert.equal(calls.length, 7);
  for (const index of [0, 1, 2, 3, 6]) assert.deepEqual(calls[index], { actor: "admin" });
  const key = calls[4].command.key;
  assert.ok(key);
  assert.deepEqual(calls[4], { actor: "admin", run, command: { key, action: "book", customer: "guest",
    date: days[1], start: "15:00", court: 2, coach: false, price: 120000 } });
  assert.deepEqual(calls[5], { actor: "admin", run, lookup: calls[4].command });
  await capture("changed");
}
