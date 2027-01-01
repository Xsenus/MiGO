import assert from "node:assert/strict";
import { prepare as schedule } from "./calendar-lessons.mjs";
import { paintedFocus } from "./stand/painted-focus.mjs";

export const requiredStates = ["review", "conflict", "sending", "unknown", "reload", "mismatch", "recovered", "booked"];
const sessions = new WeakMap();
const booking = "43000000-0000-0000-0000-000000000001";

export async function prepare(page) {
  const state = await schedule(page);
  state.mode = "ready";
  state.steps = [];
  sessions.set(page, state);
  await page.route("**/club/staff/lessons/booking", async route => {
    const req = route.request();
    const [action, ...claim] = req.postDataJSON();
    if (req.method() !== "POST" || req.headers()["x-club-view"] !== "a".repeat(32) ||
        JSON.stringify(claim) !== JSON.stringify(state.calls.at(-1))) state.ok = false;
    state.steps.push(action);
    if (state.reply === "conflict") return route.fulfill({ status: 409, json: {} });
    if (state.reply === "lost") {
      await state.wait;
      return route.fulfill({ status: 503, json: {} });
    }
    const [quote, start, end, minutes, minorUnits] = claim;
    const choice = { quote, start, end, minutes, minorUnits };
    if (state.reply === "mismatch") choice.minorUnits = "1";
    return route.fulfill({ json: { booking, choice, venue: "Запад", zone: "UTC", court: 1, withCoach: true } });
  });
}

export async function inspectStates(page, capture) {
  const state = sessions.get(page);
  const root = page.locator("main[data-lesson-desk]");
  const button = name => root.getByRole("button", { name, exact: true });
  const confirm = button("Подтвердить бронь");
  const lookup = button("Проверить бронь");
  const status = root.getByRole("status");
  const screen = async text => {
    await status.filter({ hasText: text }).waitFor();
    await page.waitForFunction(() => document.activeElement?.matches("main p[tabindex]"));
    await paintedFocus(status);
  };
  async function review() {
    await button("45 мин").press("Enter");
    await root.getByRole("radio").nth(1).press("Space");
    assert.equal(await confirm.count(), 0);
    await button("Проверить выбор").press("Enter");
    await screen("Время и цена проверены");
    assert.equal(await confirm.count(), 1);
    assert.ok((await root.innerText()).includes("2 025 ед."));
  }
  assert.equal(page.url(), new URL("/club/staff/lessons", page.url()).href);
  await review();
  await capture("review");
  state.reply = "conflict";
  await confirm.press("Enter");
  await screen("изменились");
  assert.equal(await confirm.count(), 0);
  await capture("conflict");
  await button("Обновить время").press("Enter");
  await review();
  state.reply = "lost";
  state.wait = new Promise(resolve => { state.release = resolve; });
  try {
    await confirm.evaluate(node => { node.click(); node.click(); });
    await screen("Подтверждаем бронь");
    assert.equal(await root.getByRole("button").count(), 0);
    await capture("sending");
  } finally { state.release(); }
  await screen("Результат пока неизвестен");
  assert.equal(await lookup.count(), 1);
  assert.equal(await confirm.count(), 0);
  await capture("unknown");
  assert.deepEqual(state.steps, ["confirm", "confirm"]);
  await page.reload();
  await screen("Результат пока неизвестен");
  assert.equal(await confirm.count(), 0);
  assert.equal(await root.getByRole("radio").count(), 0);
  await capture("reload");
  state.reply = "mismatch";
  await lookup.press("Enter");
  await screen("Результат пока неизвестен");
  assert.ok(!(await root.innerText()).includes(booking));
  await capture("mismatch");
  state.reply = "success";
  await lookup.press("Enter");
  await screen("Бронь подтверждена");
  assert.equal(await lookup.count(), 0);
  assert.equal(await confirm.count(), 0);
  assert.ok((await root.innerText()).includes(booking));
  assert.ok((await root.innerText()).includes("2 025 ед."));
  assert.ok((await root.innerText()).includes("Запад · Корт 1 · С тренером"));
  await capture("recovered");
  await page.reload();
  await review();
  await confirm.press("Enter");
  await screen("Бронь подтверждена");
  assert.ok((await root.innerText()).includes("Корт 1"));
  assert.ok((await root.innerText()).includes(booking));
  await capture("booked");
  assert.deepEqual(state.steps, ["confirm", "confirm", "lookup", "lookup", "confirm"]);
  assert.equal(state.ok, true);
}
