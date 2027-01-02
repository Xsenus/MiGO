// Local synthetic staff account. Intercept every read before navigation.
import assert from "node:assert/strict";
import { paintedFocus } from "./stand/painted-focus.mjs";

export const requiredStates = ["selected", "retry", "success", "expired", "empty", "large", "large-checked", "closed"];
const sessions = new WeakMap();
const identity = { signedIn: true, actor: "admin", name: "Александра Серова", view: "a".repeat(32) };
const site = { venue: "Запад", court: 1, withCoach: true, zone: "UTC", currency: "XXX" };
const rows = ["08:05", "08:35", "09:05"].flatMap((hour, i) => [30, 45, 60, 90].map(minutes => {
  const start = "2044-01-15T" + hour + ":00.000000+00:00";
  const end = new Date(Date.parse(start) + minutes * 60000).toISOString().replace("Z", "000+00:00");
  return { quote: "63000000-0000-0000-0000-000000000" + i + minutes,
    start, end, minutes, minorUnits: String(minutes * (40 + 5 * i)) };
}));
const long = { ...rows[3], minorUnits: "9223372036854775807",
  start: "2044-01-15T23:45:00.000000+00:00", end: "2044-01-16T01:15:00.000000+00:00" };
const longName = "Северный" + "спорткомплекс".repeat(5);
const part = (durationTicks, hourlyRate) => ({ durationTicks, hourlyRate });

export async function prepare(page) {
  const state = { mode: "retry", ok: true, calls: [], identity: { ...identity } };
  sessions.set(page, state);
  await page.route("**/club/staff/data", route => {
    if (route.request().postDataJSON().action !== "current") state.ok = false;
    return route.fulfill({ json: state.identity });
  });
  await page.route("**/club/gateway", route => { state.ok = false; return route.abort(); });
  await page.route("**/club/staff/lessons/read", route => {
    const req = route.request();
    const claim = req.postDataJSON();
    if (req.method() !== "POST" || req.headers()["x-club-view"] !== state.identity.view ||
        !Array.isArray(claim) || new URL(req.url()).search) state.ok = false;
    const failure = status => route.fulfill({ status, json: {} });
    if (state.mode === "closed") return failure(404);
    if (!claim.length) {
      const large = state.mode === "large";
      return route.fulfill({ json: { ...site, venue: large ? longName : site.venue,
        options: state.mode === "empty" ? [] : large ? [long] : state.next ? rows.slice(8) : rows } });
    }
    const row = state.mode === "large" ? long : state.next ? rows[9] : rows[5];
    if (JSON.stringify(claim) !== JSON.stringify([row.quote, row.start, row.end, row.minutes, row.minorUnits]))
      state.ok = false;
    state.calls.push(claim);
    if (state.mode === "expired") return failure(409);
    if (state.mode === "retry") return failure(503);
    const calculation = row === long ? { basePrice: row.minorUnits, discount: "0",
      parts: [part("36000000000", row.minorUnits), part("17999999999", "0"), part("1", "0")] }
      : state.next ? { basePrice: "2250", discount: "0", parts: [part("27000000000", "3000")] }
      : { basePrice: "2150", discount: state.mode === "invalid" ? "124" : "125",
        parts: [part("15000000000", "3000"), part("12000000000", "2700")] };
    return route.fulfill({ json: { ...site, venue: row === long ? longName : site.venue, options: [row], calculation } });
  });
  return state;
}

export async function inspectStates(page, capture) {
  const state = sessions.get(page);
  const root = page.locator("main[data-lesson-desk]");
  const button = name => root.getByRole("button", { name, exact: true });
  const status = root.getByRole("status");
  const check = button("Проверить выбор");
  const reload = button("Обновить время");
  const radio = root.getByRole("radio");
  const detail = root.getByRole("region", { name: "Расчёт цены" });
  const focus = async target => {
    await target.waitFor();
    await page.waitForFunction(() => document.activeElement?.matches("main p[tabindex]"));
    await paintedFocus(target);
  };
  assert.equal(page.url(), new URL("/club/staff/lessons", page.url()).href);
  await radio.first().waitFor();
  assert.equal(await radio.count(), 3);
  assert.ok(await check.isDisabled());
  await radio.first().press("Space");
  assert.ok(await check.isEnabled());
  await button("45 мин").press("Space");
  await root.locator("button[aria-pressed=true]").filter({ hasText: "45 мин" }).waitFor();
  assert.ok(await check.isDisabled());
  assert.equal(await root.getByRole("radio", { checked: true }).count(), 0);
  assert.equal(await button("45 мин").evaluate(node => getComputedStyle(node).transitionDuration), "0s");
  await radio.first().press("Space");
  await radio.first().press("ArrowDown");
  assert.ok(await radio.nth(1).isChecked());
  assert.equal(await radio.nth(1).evaluate(node => getComputedStyle(node.closest("label")).outlineWidth), "3px");
  await capture("selected");
  await check.press("Enter");
  await status.filter({ hasText: "Не удалось проверить" }).waitFor();
  await focus(status);
  await capture("retry");
  state.mode = "invalid";
  await button("Повторить проверку").press("Enter");
  await status.filter({ hasText: "Не удалось проверить" }).waitFor();
  await focus(status);
  assert.equal(await detail.count(), 0);
  state.mode = "ready";
  await button("Повторить проверку").press("Enter");
  await status.filter({ hasText: "Время и цена проверены" }).waitFor();
  await focus(status);
  assert.deepEqual(await detail.locator("dt,dd").allTextContents(),
    ["25 мин", "3 000 ед./ч", "20 мин", "2 700 ед./ч", "По тарифу", "2 150 ед.", "Скидка", "−125 ед."]);
  assert.equal(await root.getByRole("region", { name: "Ваш выбор" }).locator("strong").innerText(), "2 025 ед.");
  await capture("success");
  await radio.first().press("Space");
  assert.equal(await detail.count(), 0);
  await radio.nth(1).press("Space");
  assert.equal(await detail.count(), 0);
  state.mode = "expired";
  await check.press("Enter");
  await status.filter({ hasText: "изменились" }).waitFor();
  await focus(status);
  assert.equal(await radio.count(), 0);
  await capture("expired");
  state.mode = "empty";
  await reload.press("Enter");
  const empty = root.locator("p").filter({ hasText: "Нет свободного времени" });
  await focus(empty);
  await capture("empty");
  state.mode = "large";
  await reload.press("Enter");
  await radio.first().press("Space");
  await root.getByRole("region", { name: "Ваш выбор" }).getByText(/16 января/).first().waitFor();
  await capture("large");
  await check.press("Enter");
  await status.filter({ hasText: "Время и цена проверены" }).waitFor();
  await focus(status);
  assert.deepEqual(await detail.locator("dt,dd").allTextContents(), ["60 мин", "9 223 372 036 854 775 807 ед./ч",
    "29 мин 59,9999999 с", "0 ед./ч", "0,0000001 с", "0 ед./ч"]);
  await capture("large-checked");
  state.mode = "closed";
  await reload.press("Enter");
  await status.filter({ hasText: "Доступ закрыт" }).waitFor();
  await focus(status);
  const message = await status.boundingBox();
  const back = await button("В кабинет").boundingBox();
  assert.ok(back.y >= message.y + message.height + 12);
  assert.equal(await radio.count(), 0);
  assert.equal(await detail.count(), 0);
  assert.ok(!(await root.innerText()).includes("Северный"));
  await capture("closed");
  assert.equal(page.url(), new URL("/club/staff/lessons", page.url()).href);
  assert.equal(state.ok, true);
  assert.equal(state.calls.length, 5);
  assert.deepEqual(state.calls[0], state.calls[1]);
  assert.deepEqual(state.calls[1], state.calls[2]);
}
