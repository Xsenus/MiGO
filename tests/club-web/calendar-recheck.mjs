// An accepted booking arrives late. Every following request must be a plain calendar read.
import assert from "node:assert/strict";
import { paintedFocus } from "./stand/painted-focus.mjs";

export const requiredStates = ["waiting", "receipt", "unavailable", "same", "moved", "older", "cancelled", "missing"];
const sessions = new WeakMap();
const run = "64000000-0000-4000-8000-000000000001";
const days = ["2028-02-29", "2028-03-01"];
const id = "64000000-0000-4000-8000-000000000002", number = "MG-1234567890123456789";
const original = { id, number, date: days[0], start: "14:00", court: 1, version: 1, status: "confirmed",
  player: "Саша", game: false, price: 120000, coach: false, payment: "unpaid",
  canChange: true, canAttend: false, fullRefund: true };
const moved = { ...original, version: 2, date: days[1], start: "15:00", court: 2, price: 160000 };
const cancelled = { ...moved, version: 3, status: "cancelled", canChange: false };
const replies = [null, original, "offline", original, moved, original, cancelled, null];

export async function prepare(page) {
  const calls = [], gate = Promise.withResolvers();
  sessions.set(page, { calls, gate });
  await page.route("**/club/staff/data", route => route.fulfill({ json: {
    actor: "admin", name: "Александра Константинова-Разумовская", view: "b".repeat(32),
    calendarPartition: "64000000-0000-4000-8000-000000000003" } }));
  await page.route("**/club/gateway", async route => {
    const body = route.request().postDataJSON();
    const booking = replies[calls.length];
    calls.push(body);
    if (booking === undefined || body.lookup || body.actor !== "admin" || !!body.command !== (calls.length === 2))
      return route.abort();
    if (booking === "offline") return route.fulfill({ status: 503, json: {} });
    const slots = days.flatMap(date => ["14:00", "15:00"].flatMap(start => [1, 2].map(court => ({
      date, start, court, available: !booking || booking.status === "cancelled" ||
        date !== booking.date || start !== booking.start || court !== booking.court,
      withCoach: false, availableCoaches: [], elapsed: false, price: date === days[0] ? 120000 : 160000,
      coachedPrice: 220000,
    }))));
    const data = { run, key: body.command?.key ?? null, lookup: false, result: null,
      calendar: { days, slots, bookings: booking ? [booking] : [], zone: "Asia/Novosibirsk", players: ["player", "guest"],
        providers: ["local"], coachName: "Тренер", coaches: [] } };
    if (!body.command) return route.fulfill({ json: data });
    await gate.promise;
    return route.fulfill({ json: { ...data, result: { id, number, version: 1 },
      receiptPrice: { currency: "RUB", court: 120000, coach: null, total: 120000 } } });
  });
}

export async function inspectStates(page, capture) {
  const { calls, gate } = sessions.get(page);
  assert.equal(page.url(), new URL("/club", page.url()).href);
  const notice = page.locator("main#club > div[role=status]");
  const button = name => notice.getByRole("button", { name, exact: true });
  const link = notice.getByRole("link");
  const court = page.locator("#records [name=record-court]");
  const payment = page.locator("#records [name=record-payment]");
  const atRecord = { url: "/club#booking-" + id, ready: "#records [name=record-payment]" };
  const row = page.locator("#booking-" + id);
  async function feedback(text) {
    const target = notice.filter({ hasText: text });
    await target.waitFor();
    await page.waitForFunction(n => document.activeElement === n, await target.elementHandle());
    await paintedFocus(target);
  }
  async function read(expected, retry = false) {
    const count = calls.length;
    await button(retry ? "Повторить сверку" : "Сверить запись").press("Enter");
    await feedback(expected);
    assert.equal(calls.length, count + 1);
    assert.deepEqual(calls[count], { actor: "admin" });
  }
  await court.selectOption("1");
  await payment.selectOption("unpaid");
  await page.locator('input[name=slot][value="14:00-1"]').press("Space");
  await page.getByRole("button", { name: "К проверке", exact: true }).press("Enter");
  try {
    await page.getByRole("dialog").getByRole("button", { name: "Забронировать корт" }).press("Enter");
    await page.locator('fieldset[data-club-calendar][aria-busy=true]').waitFor();
    await capture("waiting");
  } finally { gate.resolve(); }
  await feedback("Бронь подтверждена");
  await capture("receipt");
  assert.equal(await button("Сверить запись").count(), 1);
  assert.ok((await notice.innerText()).includes(number));
  await read("Не удалось сверить запись.");
  assert.equal(await link.count(), 0);
  assert.doesNotMatch(await notice.innerText(), /подтверждена|14:00|₽/);
  await capture("unavailable");
  await read("Запись не изменилась.", true);
  // The hour and court can wrap together. Match the complete visible line in its own element.
  assert.ok(await notice.getByText("29 февраля · 14:00–15:00 · Корт 1", { exact: true }).isVisible());
  await capture("same");
  await read("После этого запись изменили.");
  const text = (await notice.innerText()).replace(/\s+/g, " ");
  assert.match(text, /Стоимость по исходной квитанции.*1 200 ₽/);
  assert.ok(await notice.getByText("1 марта · 15:00–16:00 · Корт 2", { exact: true }).isVisible());
  assert.doesNotMatch(text, /14:00|1 600 ₽/);
  assert.equal(await row.count(), 0);
  assert.equal(await link.getAttribute("href"), "#booking-" + id);
  await capture("moved");
  await page.keyboard.press("Tab");
  await paintedFocus(link);
  await page.keyboard.press("Enter");
  await row.waitFor();
  await page.waitForFunction(n => document.activeElement === n, await row.elementHandle());
  assert.equal(await court.inputValue(), "");
  assert.equal(await payment.inputValue(), "unpaid");
  assert.equal(await page.locator("input[name=date]:checked").inputValue(), days[1]);
  assert.match(await row.innerText(), /1\s?600\s?₽/);
  assert.equal(calls.length, 5);
  await read("Не удалось сверить запись.");
  assert.equal(await link.count(), 0);
  assert.equal(await page.locator("input[name=date]:checked").inputValue(), days[1]);
  assert.match(await row.innerText(), /15:00–16:00/);
  await capture("older", atRecord);
  await read("Сейчас · Отменена", true);
  assert.match(await row.innerText(), /Отменена/);
  assert.equal(await row.getByRole("button", { name: "Перенести" }).count(), 0);
  await capture("cancelled", atRecord);
  await read("Запись недоступна в текущем расписании.");
  assert.equal(await row.count() + await link.count(), 0);
  assert.doesNotMatch(await notice.innerText(), /MG-|Корт|₽|Сейчас/);
  assert.equal(await button("Сверить запись").count(), 0);
  assert.equal(calls.length, replies.length);
  assert.equal(calls.filter(r => r.command).length, 1);
  assert.ok(calls[1].command.key);
  assert.deepEqual(calls[1], { actor: "admin", run, command: { key: calls[1].command.key, action: "book",
    customer: "player", date: days[0], start: "14:00", court: 1, coach: false, price: 120000 } });
  await capture("missing", atRecord);
}
