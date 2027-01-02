// Same role and local court IDs in two independent synthetic D2 client partitions.
import assert from "node:assert/strict";
import { paintedFocus } from "./stand/painted-focus.mjs";
import { returnToDesk } from "./stand/tab-visibility.mjs";

export const requiredStates = ["draft", "price", "review", "failed", "busy", "changed", "other", "restored", "expired", "public"];
const pages = new WeakMap();
const guid = n => "66000000-0000-4000-8000-" + String(n).padStart(12, "0");
const first = guid(1), other = guid(2), run = guid(3);
const date = "2028-02-29";

export async function prepare(page) {
  const state = { binding: first, price: 120000, calls: [] };
  pages.set(page, state);
  await page.route("**/club/staff/data", route => route.fulfill({ status: 403, json: { error: "denied" } }));
  await page.route("**/club/gateway", route => {
    const body = route.request().postDataJSON();
    state.calls.push(body);
    if (body.command || body.lookup || body.actor !== "player") return route.abort();
    if (state.error) return route.fulfill({ status: state.error,
      json: state.error === 403 ? { error: "denied" } : state.error === 400 ? { error: "invalid" } : {} });
    const slots = [1, 2].map(court => ({ date, start: "14:00", court, price: state.price,
      coachedPrice: state.price + 80000, available: !(state.taken && court === 1), withCoach: false, elapsed: false }));
    const bookings = state.binding === other ? [{ id: guid(4), number: "MG-0722", version: 1, date, start: "14:00",
      court: 1, price: 120000, coach: false, game: false, player: "Игрок другого клуба", status: "confirmed",
      payment: "unpaid", canChange: true, canAttend: false, fullRefund: true }] : [];
    return route.fulfill({ json: { run, key: null, lookup: false, result: null,
      calendar: { clientPartition: state.binding, days: [date], slots, bookings,
        zone: "Asia/Novosibirsk", coachName: "Александра Константинова-Разумовская", providers: ["local"] } } });
  });
}

export async function inspectStates(page, capture) {
  const state = pages.get(page);
  assert.equal(page.url(), new URL("/club", page.url()).href);
  const calendar = page.locator("main#club [data-view=player] [data-club-calendar]");
  const notice = page.locator("main#club > div[role=status]");
  const button = name => page.getByRole("button", { name, exact: true });
  const hour = n => calendar.locator('input[name=slot][value="14:00-' + n + '"]');
  const confirm = button("К проверке");
  const refresh = button("Обновить расписание");
  const dialog = page.getByRole("dialog");
  const hidden = { url: "/club", ready: "main#club > div[role=status]" };
  const expected = [{ actor: "player" }];
  const personal = { actor: "player", requireClient: true };
  async function message(text) {
    await notice.filter({ hasText: text }).waitFor({ timeout: 3500 });
    await page.waitForFunction(el => el === document.activeElement, await notice.elementHandle());
    await paintedFocus(notice);
  }
  async function protectedReturn() {
    const [access] = await Promise.all([
      page.waitForResponse(r => r.url().endsWith("/club/staff/data")), returnToDesk(page),
    ]);
    await access.finished();
    assert.deepEqual(state.calls, expected);
  }
  async function resume(text) {
    expected.push(personal);
    await returnToDesk(page);
    await message(text);
    assert.deepEqual(state.calls, expected);
  }

  await hour(1).press("Space");
  await capture("draft");
  state.price = 160000;
  await resume("Цена изменилась");
  assert.match((await notice.innerText()).replace(/\s/g, ""), /1200₽.*1600₽/);
  assert.ok(await hour(1).isChecked());
  await protectedReturn();
  await capture("price");
  await button("Проверить новую цену").press("Enter");
  await dialog.waitFor();
  await protectedReturn();
  assert.match((await dialog.innerText()).replace(/\s/g, ""), /1600₽/);
  await capture("review");
  await page.keyboard.press("Escape");
  await hour(2).press("Space");
  await hour(1).press("Space");
  state.error = 503;
  await resume("Не удалось обновить расписание");
  assert.ok(await hour(1).isChecked() && await confirm.isDisabled());
  await protectedReturn();
  await capture("failed");
  state.error = 400;
  expected.push(personal);
  const [refusal] = await Promise.all([
    page.waitForResponse(r => r.url().endsWith("/club/gateway")), refresh.press("Enter"),
  ]);
  assert.equal(refusal.status(), 400);
  await message("Не удалось обновить расписание");
  assert.ok(await hour(1).isChecked() && await confirm.isDisabled());
  state.error = null;
  state.taken = true;
  expected.push(personal);
  await refresh.press("Enter");
  await message("Это время уже заняли");
  assert.ok(await confirm.isDisabled());
  assert.equal(await calendar.locator("input[name=slot]:checked").count(), 0);
  await capture("busy");

  await hour(2).press("Space");
  state.binding = other;
  await resume("Профиль изменился");
  assert.equal(await calendar.count(), 0);
  assert.doesNotMatch(await page.locator("main").innerText(), /MG-0722|Игрок другого клуба/);
  await protectedReturn();
  await capture("changed", hidden);
  expected.push({ actor: "player" });
  await refresh.press("Enter");
  await page.getByRole("article").filter({ hasText: "MG-0722" }).waitFor();
  assert.ok(!await hour(2).isChecked() && await confirm.isDisabled());
  await capture("other");

  state.binding = first;
  expected.push({ actor: "player" });
  await page.reload();
  await calendar.waitFor();
  assert.ok(await hour(2).isChecked() && await confirm.isEnabled());
  assert.equal(await page.getByRole("article").count(), 0);
  await capture("restored");
  state.error = 403;
  await resume("Профиль изменился");
  assert.equal(await calendar.count(), 0);
  await capture("expired", hidden);
  state.error = null;
  state.binding = null;
  expected.push({ actor: "player" });
  await refresh.press("Enter");
  await calendar.waitFor();
  assert.ok(!await hour(2).isChecked() && await confirm.isDisabled());
  await protectedReturn();
  await capture("public");
  assert.deepEqual(state.calls, expected);
}
