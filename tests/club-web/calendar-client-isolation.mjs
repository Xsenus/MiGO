// An older public booking and a signed one can both await recovery in the same tab.
import assert from "node:assert/strict";
import { paintedFocus } from "./stand/painted-focus.mjs";

export const requiredStates = ["personal", "public", "privateAgain"];
const pages = new WeakMap();
const guid = n => "68000000-0000-4000-8000-" + String(n).padStart(12, "0");
const partition = guid(1), run = guid(2), date = "2028-02-29", actor = "player";
const keys = ["migo.local-club.v1.player.pending", "migo.local-club.v2." + partition + ".player.pending"];
const orders = [1, 2].map(court => ({ run, command: { key: guid(court + 2), action: "book",
  date, start: "14:00", court, price: 120000, coach: false } }));
const rows = orders.map(({ command }, i) => ({ id: guid(5 + i), number: "MG-000" + (i + 1), version: 1,
  date, start: command.start, court: command.court, price: command.price, player: "Саша", coach: false, game: false,
  status: "confirmed", payment: "unpaid", canChange: true, canAttend: false, fullRefund: true }));
const ready = "main#club [data-view=player] [data-club-calendar]";

export async function prepare(page) {
  const state = { signed: true, calls: [] };
  pages.set(page, state);
  await page.addInitScript(({ keys, orders }) => {
    if (sessionStorage.getItem("test.initialized")) return;
    sessionStorage.setItem("test.initialized", "yes");
    keys.forEach((key, i) => sessionStorage.setItem(key, JSON.stringify(orders[i])));
  }, { keys, orders });
  await page.route("**/club/staff/data", route => route.fulfill({ status: 403, json: { error: "denied" } }));
  await page.route("**/club/gateway", route => {
    const body = route.request().postDataJSON();
    state.calls.push(body);
    const i = Number(state.signed);
    if (body.command || body.actor !== actor ||
        (body.lookup && (body.lookup.key !== orders[i].command.key || !!body.requireClient !== state.signed)))
      return route.fulfill({ status: 403, json: { error: "denied" } });
    const calendar = { clientPartition: state.signed ? partition : null, days: [date], bookings: [rows[i]],
      zone: "Asia/Novosibirsk", coachName: "Тренер", providers: ["local"],
      slots: rows.map(({ date, start, court, price }) => ({ date, start, court, price, coachedPrice: price + 70000,
        available: false, elapsed: false, withCoach: false })) };
    if (!body.lookup) return route.fulfill({ json: { run, key: null, result: null, lookup: false, calendar } });
    const { id, number, version } = rows[i];
    return route.fulfill({ json: { run, key: body.lookup.key, lookup: true, result: { id, number, version }, calendar,
      receiptPrice: { currency: "RUB", court: 120000, coach: null, total: 120000 } } });
  });
}

export async function inspectStates(page, capture) {
  const state = pages.get(page);
  const expected = [];
  const notice = page.locator("main#club > div[role=status]");
  async function check(id, signed, lookup) {
    state.signed = signed;
    const i = Number(signed);
    if (expected.length) await page.reload();
    await page.locator(ready).waitFor();
    assert.equal(page.url(), new URL("/club", page.url()).href);
    expected.push({ actor });
    if (lookup) {
      expected.push({ actor, run, lookup: orders[i].command, ...(signed ? { requireClient: true } : { requirePublic: true }) });
      await notice.filter({ hasText: "Бронь подтверждена" }).waitFor();
      await page.waitForFunction(n => document.activeElement === n, await notice.elementHandle());
      await paintedFocus(notice);
      assert.equal(await notice.getByRole("link").getAttribute("href"), "#booking-" + rows[i].id);
    } else assert.equal(await notice.count(), 0);
    assert.deepEqual(state.calls, expected);
    assert.equal(await page.getByRole("article").count(), 1);
    assert.ok((await page.getByRole("article").innerText()).includes(rows[i].number));
    assert.ok(!(await page.locator("main").innerText()).includes(rows[1 - i].number));
    assert.deepEqual(await page.evaluate(keys => keys.map(k => sessionStorage.getItem(k)), keys),
      [id === "personal" ? JSON.stringify(orders[0]) : null, null]);
    await capture(id);
  }

  await check("personal", true, true);
  await check("public", false, true);
  await check("privateAgain", true, false);
}
