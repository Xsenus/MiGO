// Public draft, missed sign-in notification in another tab, then an explicit recovery.
// The fixture accepts unguarded commands under the current login, as the legacy endpoint does.
import assert from "node:assert/strict";
import { paintedFocus } from "./stand/painted-focus.mjs";

export const requiredStates = ["review", "refused", "private", "mismatch", "unavailable", "missing", "again", "recovered"];
const pages = new WeakMap();
const actor = "player", date = "2028-02-29", start = "14:00", court = 1, price = 120000;
const guid = n => "69000000-0000-4000-8000-" + String(n).padStart(12, "0");
const run = guid(1), partition = guid(2), id = guid(3), number = "MG-1234567890123456789";
const pending = "migo.local-club.v1.player.pending";
const ready = "main#club [data-view=player] [data-club-calendar]";
const status = "main#club > div[role=status]";

export async function prepare(page) {
  const state = { signed: false, calls: [], stored: null, offline: false, mismatch: false, failed: [] };
  pages.set(page, state);
  page.on("requestfailed", request => state.failed.push(new URL(request.url()).pathname));
  await page.route("**/club/staff/data", route => route.fulfill({ status: 403, json: { error: "denied" } }));
  await page.route("**/club/gateway", route => {
    const body = route.request().postDataJSON();
    state.calls.push(body);
    if (state.offline) return route.fulfill({ status: 503, json: { error: "unavailable" } });
    if (state.signed && body.requirePublic && !state.mismatch)
      return route.fulfill({ status: 403, json: { error: "denied" } });
    if (body.command) state.stored = { ...body.command, signed: state.signed };
    const cmd = body.command ?? body.lookup;
    const show = state.stored && state.stored.signed === state.signed;
    const result = show && cmd?.key === state.stored.key ? { id, number, version: 1 } : null;
    const calendar = {
      clientPartition: state.signed ? partition : null, days: [date], providers: ["local"],
      zone: "Asia/Novosibirsk", coachName: "Александра Константинова-Разумовская",
      slots: [{ date, start, court, price, coachedPrice: 190000, available: !state.stored, elapsed: false, withCoach: true }],
      bookings: show || state.mismatch ? [{ id, number, date, start, court, price, version: 1, status: "confirmed",
        coach: false, payment: "unpaid", player: "Саша", game: false, canChange: true, canAttend: false, fullRefund: true }] : [],
    };
    return route.fulfill({ json: { run, key: cmd?.key ?? null, lookup: !!body.lookup, result, calendar,
      ...(result && { receiptPrice: { currency: "RUB", court: price, coach: null, total: price } }) } });
  });
}

export async function inspectStates(page, capture) {
  const state = pages.get(page);
  assert.equal(page.url(), new URL("/club", page.url()).href);
  // Also exercise a page where only the in-memory copy survives the attempted write.
  const volatile = await page.evaluate(() => {
    if (!matchMedia("(prefers-reduced-motion: reduce)").matches) return false;
    Storage.prototype.setItem = () => { throw new DOMException("Test quota", "QuotaExceededError"); };
    return true;
  });
  const notice = page.locator(status);
  const button = name => page.getByRole("button", { name, exact: true });
  const check = button("Проверить результат"), retry = button("Повторить запрос");
  const saved = () => page.evaluate(k => sessionStorage.getItem(k), pending);
  const focus = async text => {
    await notice.filter({ hasText: text }).waitFor({ timeout: 3500 });
    await page.waitForFunction(n => document.activeElement === n, await notice.elementHandle());
    await paintedFocus(notice);
  };
  const submit = async control => {
    const [response] = await Promise.all([
      page.waitForResponse(r => r.url().endsWith("/club/gateway")), control.press("Enter"),
    ]);
    return response.status();
  };
  await page.locator('input[name=slot][value="14:00-1"]').press("Space");
  await button("К проверке").press("Enter");
  const dialog = page.getByRole("dialog");
  await dialog.waitFor();
  await capture("review");
  state.signed = true;
  const code = await submit(dialog.getByRole("button", { name: "Забронировать корт" }));
  assert.equal(state.stored, null, "A public command was accepted under a personal login");
  assert.equal(code, 403);
  const raw = await saved();
  const { command } = state.calls[1];
  assert.ok(command.key);
  if (volatile) assert.equal(raw, null);
  else assert.deepEqual(JSON.parse(raw), { command, run });
  assert.deepEqual(command, { key: command.key, action: "book", date, start, court, price, coach: false });
  const write = { actor, run, command, requirePublic: true };
  const lookup = { actor, run, lookup: command, requirePublic: true };
  async function blocked(label, text) {
    await focus(text);
    assert.ok(await check.isEnabled());
    assert.equal(await page.getByRole("link", { name: "Вход в новой вкладке" }).count(), Number(volatile));
    assert.ok(!(await page.locator("main").innerText()).includes(number));
    assert.equal(await page.locator(ready).count() + await retry.count() + await page.getByRole("article").count(), 0);
    assert.equal(await saved(), raw);
    assert.equal(state.stored, null);
    await capture(label, { url: "/club", ready: status });
  }
  await blocked("refused", "Заявка создана без входа");
  assert.equal(await submit(check), 403);
  await blocked("private", "Заявка создана без входа");
  state.mismatch = true;
  assert.equal(await submit(check), 200);
  await blocked("mismatch", "Заявка создана без входа");
  state.mismatch = false;
  state.signed = false;
  state.offline = true;
  assert.equal(await submit(check), 503);
  await blocked("unavailable", "Ответ не получен");
  state.offline = false;
  assert.equal(await submit(check), 200);
  await focus("Подтверждения пока нет");
  assert.equal(await saved(), raw);
  await capture("missing");
  state.signed = true;
  assert.equal(await submit(retry), 403);
  await blocked("again", "Заявка создана без входа");
  state.signed = false;
  assert.equal(await submit(check), 200);
  await focus("Подтверждения пока нет");
  assert.equal(await submit(retry), 200);
  await focus("Бронь подтверждена");
  assert.equal(await saved(), null);
  assert.deepEqual(state.stored, { ...command, signed: false });
  assert.deepEqual(state.calls, [{ actor }, write, lookup, lookup, lookup, lookup, write, lookup, write]);
  assert.deepEqual(state.failed.filter(path => path !== "/club/staff/data"), []);
  assert.ok((await page.locator("#booking-" + id).innerText()).includes(number));
  await capture("recovered");
}
