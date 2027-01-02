// Read-only staff calendar. Both kinds of repair and the game have a placeholder "unpaid".
import assert from "node:assert/strict";
import { paintedFocus } from "./stand/painted-focus.mjs";

export const requiredStates = ["unpaid", "combined", "requested", "unavailable", "empty", "refunded", "found", "reset"];
const sessions = new WeakMap();
const days = ["2028-02-28", "2028-02-29", "2028-03-01", "2028-03-02", "2028-03-03", "2028-03-04", "2028-03-05"];
const trainer = "Александра Константинова-Разумовская";
function booking(n, day, start, court, payment, status, extra = {}) {
  return { id: "52000000-0000-4000-8000-00000000000" + n, number: "MG-000" + n,
    date: days[day], start, court, payment, status, player: "Саша", version: 1, game: false,
    price: 180000, coach: true, coachId: 5, canChange: false, canAttend: false, fullRefund: true, ...extra };
}

export async function prepare(page) {
  const state = { reads: [], fail: false, refunded: false };
  sessions.set(page, state);
  await page.route("**/club/staff/data", route => route.fulfill({ json: {
    actor: "admin", name: "Ольга", view: "a".repeat(32), calendarPartition: "52000000-0000-4000-8000-000000000010" } }));
  await page.route("**/club/gateway", route => {
    const data = route.request().postDataJSON();
    state.reads.push(data);
    if (data.actor !== "admin" || data.command || data.lookup) return route.abort();
    if (state.fail) return route.fulfill({ status: 503, json: {} });
    const solo = { coach: false, coachId: null, price: 0 };
    const repair = { ...solo, player: "Ремонт", repair: true };
    const bookings = [
      booking(1, 0, "09:00", 1, "unpaid", "maintenance", repair),
      booking(2, 0, "10:00", 1, "unpaid", "cancelled", repair),
      booking(3, 0, "11:00", 1, "unpaid", "confirmed", { ...solo, game: true, player: "Open Play" }),
      booking(4, 0, "12:00", 1, "unpaid", "cancelled", solo),
      booking(5, 0, "13:00", 1, "paid", "confirmed"),
      booking(6, 0, "14:00", 2, "review", "cancelled"),
      booking(7, 1, "10:00", 1, state.refunded ? "refunded" : "requested", "cancelled"),
      booking(8, 1, "11:00", 1, "review", "cancelled"),
      booking(9, 2, "12:00", 2, "paid", "confirmed"),
    ];
    const slots = days.flatMap(date => [1, 2].map(court => ({ date, start: "15:00", court, available: true,
      price: 120000, coachedPrice: 180000, withCoach: true, availableCoaches: [5], elapsed: false })));
    return route.fulfill({ json: { run: "52000000-0000-4000-8000-000000000011", result: null, key: null, lookup: false,
      calendar: { days, slots, bookings, zone: "Asia/Novosibirsk", providers: ["local"], players: ["player"],
        coachName: trainer, coaches: [{ id: 5, enabled: true, name: trainer, hours: Array(7).fill([9, 21]).flat() }] } } });
  });
}

export async function inspectStates(page, capture) {
  const state = sessions.get(page);
  assert.equal(page.url(), new URL("/club", page.url()).href);
  const records = page.getByRole("region", { name: "Записи на день" });
  const field = name => records.locator("select[name=record-" + name + "]");
  const payment = records.getByRole("combobox", { name: "Оплата", exact: true });
  const week = records.locator("[data-record-week]");
  const toggle = week.locator("summary");
  const article = records.getByRole("article");
  const atBooking = n => ({ url: "/club#booking-52000000-0000-4000-8000-00000000000" + n,
    ready: "main#club #records select[name=record-payment]" });
  const chosen = page.locator('input[name=slot][value="15:00-2"]');
  const button = name => page.getByRole("button", { name, exact: true });
  async function check(value, total, ids) {
    assert.equal(await payment.inputValue(), value);
    assert.equal(await toggle.innerText(), "Записи за неделю · " + total);
    assert.deepEqual(await article.evaluateAll(nodes => nodes.map(n => n.id.slice(-1))), ids);
    assert.ok(await records.evaluate(n => n.scrollWidth <= n.clientWidth && document.documentElement.scrollWidth <= innerWidth));
  }
  async function focused(node) {
    await page.waitForFunction(n => document.activeElement === n, await node.elementHandle());
  }
  await check("", 9, ["1", "2", "3", "4", "5", "6"]);
  assert.equal(await article.nth(1).getByText("Без оплаты").count(), 0);
  await chosen.press("Space");
  await toggle.press("Enter");
  await field("coach").focus();
  await page.keyboard.press("Tab");
  await focused(payment);
  await paintedFocus(payment);
  await payment.selectOption("unpaid");
  await check("unpaid", 1, ["4"]);
  await capture("unpaid");
  await payment.selectOption("paid");
  await check("paid", 2, ["5"]);
  await payment.selectOption("review");
  await check("review", 2, ["6"]);
  await field("coach").selectOption("5");
  await field("court").selectOption("1");
  await field("status").selectOption("cancelled");
  await check("review", 1, []);
  assert.ok(await chosen.isChecked());
  await capture("combined");

  await payment.selectOption("requested");
  await week.getByRole("link").press("Enter");
  await focused(article);
  await check("requested", 1, ["7"]);
  assert.equal(await chosen.isChecked(), false);
  assert.ok((await article.innerText()).includes("Запрошен полный возврат"));
  assert.deepEqual(state.reads, [{ actor: "admin" }]);
  await capture("requested", atBooking(7));
  state.fail = true;
  await button("Обновить").press("Enter");
  await page.getByText(/Не удалось обновить расписание/).waitFor();
  await check("requested", 1, ["7"]);
  await capture("unavailable", atBooking(7));
  state.fail = false;
  state.refunded = true;
  await button("Обновить расписание").press("Enter");
  await week.getByText("За неделю нет записей по этим условиям.").waitFor();
  await check("requested", 0, []);
  await capture("empty", atBooking(7));
  await payment.selectOption("refunded");
  await check("refunded", 1, ["7"]);
  assert.ok((await article.innerText()).includes("Полный возврат подтверждён"));
  await capture("refunded", atBooking(7));

  await records.getByText("Найти по номеру", { exact: true }).press("Enter");
  const query = records.locator("#record-number");
  await query.fill("0008");
  await query.press("Enter");
  await records.getByRole("link", { name: /К записи/ }).press("Enter");
  await focused(article.filter({ hasText: "MG-0008" }));
  await check("", 2, ["7", "8"]);
  assert.deepEqual(await Promise.all(["court", "status", "coach"].map(key => field(key).inputValue())), ["1", "cancelled", "5"]);
  await capture("found", atBooking(8));
  await payment.selectOption("review");
  await button("Сбросить фильтры").press("Enter");
  await focused(field("court"));
  await check("", 9, ["7", "8"]);
  assert.deepEqual(state.reads, Array(3).fill({ actor: "admin" }));
  await capture("reset", atBooking(8));
}
