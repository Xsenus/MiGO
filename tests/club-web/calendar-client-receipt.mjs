// Signed second profile. One accepted booking loses its response. Only the player can request lookup.
import assert from "node:assert/strict";
import { returnToDesk } from "./stand/tab-visibility.mjs";
import { paintedFocus } from "./stand/painted-focus.mjs";

export const requiredStates = ["lost", "found", "moved", "older", "cancelled", "hidden"];
const pages = new WeakMap();
const guid = n => "67000000-0000-4000-8000-" + String(n).padStart(12, "0");
const partition = guid(1), run = guid(2), date = "2028-02-29", number = "MG-1234567890123456789";
const original = { id: guid(3), number, date, start: "14:00", court: 1, version: 1, status: "confirmed",
  player: "Женя", game: false, price: 120000, coach: false, payment: "unpaid",
  canChange: true, canAttend: false, fullRefund: true };
const moved = { ...original, court: 2, start: "15:00", price: 160000, version: 2 };
const cancelled = { ...moved, version: 3, status: "cancelled", canChange: false };
const replies = [null, "lost", original, moved, original, cancelled, "public"];
const pending = "migo.local-club.v2." + partition + ".guest.pending";

export async function prepare(page) {
  const calls = [];
  pages.set(page, calls);
  await page.addInitScript(() => sessionStorage.setItem("migo.local-club.v1.role", JSON.stringify("guest")));
  await page.route("**/club/staff/data", route => route.fulfill({ status: 403, json: { error: "denied" } }));
  await page.route("**/club/gateway", route => {
    const body = route.request().postDataJSON();
    const row = replies[calls.length];
    calls.push(body);
    if (row === undefined || body.actor !== "guest" || !!body.command !== (calls.length === 2) ||
        !!body.lookup !== (calls.length === 3)) return route.abort();
    if (row === "lost") return route.fulfill({ status: 503, json: {} });
    const booking = row === "public" ? null : row;
    const slots = [original, moved].map(({ start, court, price }) => ({
      date, start, court, price, coachedPrice: price + 70000, elapsed: false, withCoach: false,
      available: booking?.court !== court || booking?.status === "cancelled",
    }));
    const data = { run, key: null, lookup: false, result: null, calendar: {
      clientPartition: row === "public" ? null : partition, days: [date], slots, bookings: booking ? [booking] : [],
      providers: ["local"], zone: "Asia/Novosibirsk", coachName: "Александра Константинова-Разумовская" } };
    return route.fulfill({ json: body.lookup ? { ...data, key: body.lookup.key, lookup: true,
      result: { id: original.id, number, version: 1 },
      receiptPrice: { currency: "RUB", court: 120000, coach: null, total: 120000 } } : data });
  });
}

export async function inspectStates(page, capture) {
  assert.equal(page.url(), new URL("/club", page.url()).href);
  assert.equal(await page.locator("select[name=role]").inputValue(), "guest");
  const calls = pages.get(page);
  const notice = page.locator("main#club > div[role=status]");
  const button = name => page.getByRole("button", { name, exact: true });
  const row = page.locator("#booking-" + original.id);
  const stored = () => page.evaluate(key => sessionStorage.getItem(key), pending);
  const personal = { actor: "guest", requireClient: true };
  async function focused(text) {
    await notice.filter({ hasText: text }).waitFor({ timeout: 3500 });
    await page.waitForFunction(n => document.activeElement === n, await notice.elementHandle());
    await paintedFocus(notice);
  }

  await page.locator('input[name=slot][value="14:00-1"]').press("Space");
  await button("К проверке").press("Enter");
  await page.getByRole("dialog").getByRole("button", { name: "Забронировать корт" }).press("Enter");
  await focused("Ответ не получен");
  const raw = await stored();
  const { command } = JSON.parse(raw);
  assert.ok(command.key);
  assert.deepEqual(command, { action: "book", key: command.key, date, start: "14:00", court: 1, coach: false, price: 120000 });
  const [access] = await Promise.all([
    page.waitForResponse(r => r.url().endsWith("/club/staff/data")), returnToDesk(page),
  ]);
  await access.finished();
  assert.equal(await stored(), raw);
  assert.equal(calls.length, 2);
  await capture("lost");
  await button("Проверить результат").press("Enter");
  await focused("Бронь подтверждена");
  assert.equal(await stored(), null);
  await capture("found");
  await returnToDesk(page);
  await focused("После этого запись изменили.");
  assert.equal(await notice.getByRole("link").getAttribute("href"), "#booking-" + original.id);
  assert.ok(await notice.getByText("29 февраля · 15:00–16:00 · Корт 2", { exact: true }).isVisible());
  assert.match((await notice.innerText()).replace(/\s/g, ""), /1200₽/);
  assert.match((await row.innerText()).replace(/\s/g, ""), /1600₽/);
  await capture("moved");

  await button("Сверить запись").press("Enter");
  await focused("Не удалось сверить запись");
  assert.equal(await notice.getByRole("link").count(), 0);
  assert.ok(await row.getByRole("button", { name: "Перенести" }).isDisabled());
  assert.match(await row.innerText(), /15:00–16:00/);
  await capture("older");
  await button("Повторить сверку").press("Enter");
  await focused("Сейчас · Отменена");
  assert.equal(await row.getByRole("button").count(), 0);
  await capture("cancelled");
  await returnToDesk(page);
  await focused("Профиль изменился");
  assert.equal(await row.count() + await notice.getByRole("link").count(), 0);
  assert.ok(!(await page.locator("main").innerText()).includes(number));
  assert.deepEqual(calls, [{ actor: "guest" }, { ...personal, run, command }, { ...personal, run, lookup: command },
    personal, personal, personal, personal]);
  await capture("hidden", { url: "/club", ready: "main#club > div[role=status]" });
}
