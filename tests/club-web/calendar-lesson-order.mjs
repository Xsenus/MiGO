import assert from "node:assert/strict";
import { prepare as schedule } from "./calendar-lessons.mjs";
import { paintedFocus } from "./stand/painted-focus.mjs";

export const requiredStates = ["review", "storage", "conflict", "sending", "unknown", "different-rates",
  "reload", "mismatch", "incomplete", "other", "resumed", "recovered", "next", "booked"];
const sessions = new WeakMap();
const booking = "43000000-0000-0000-0000-000000000001";
const second = "43000000-0000-0000-0000-000000000002";
const partition = "b".repeat(32);
const original = "c".repeat(32);
const slot = "migo.d5.lesson." + partition;

export async function prepare(page) {
  const state = await schedule(page);
  state.mode = "ready";
  state.identity.lessonPartition = partition;
  state.identity.lessonRecovery = original;
  state.steps = [];
  sessions.set(page, state);
  await page.route("**/club/staff/lessons/booking", async route => {
    const req = route.request();
    const [action, ...claim] = req.postDataJSON();
    if (req.method() !== "POST" || req.headers()["x-club-view"] !== state.identity.view ||
        req.headers()["x-migo-recovery"] !== (action === "lookup" ? original : undefined) ||
        JSON.stringify(claim) !== JSON.stringify(state.calls.at(-1))) state.ok = false;
    state.steps.push(action);
    if (state.reply === "conflict") return route.fulfill({ status: 409, json: {} });
    if (state.reply === "lost") {
      await state.wait;
      return route.fulfill({ status: 503, json: {} });
    }
    if (state.reply === "delayed") await state.wait;
    const [quote, start, end, minutes, minorUnits] = claim;
    const choice = { quote, start, end, minutes, minorUnits };
    if (state.reply === "mismatch") choice.minorUnits = "1";
    const calculation = state.next
      ? { basePrice: "2250", discount: "0", parts: [{ durationTicks: "27000000000", hourlyRate: "3000" }] }
      : { basePrice: "2150", discount: "125", parts: [
          { durationTicks: "15000000000", hourlyRate: "3000" },
          { durationTicks: "12000000000", hourlyRate: "2700" }] };
    if (state.reply === "different-rates") calculation.parts.reverse();
    if (state.reply === "incomplete") calculation.parts.pop();
    return route.fulfill({ json: { booking: state.next ? second : booking, choice, calculation,
      venue: "Запад", zone: "UTC", court: 1, withCoach: true } });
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
    await root.getByRole("radio").nth(state.next ? 0 : 1).press("Space");
    assert.equal(await confirm.count(), 0);
    await button("Проверить выбор").press("Enter");
    await screen("Время и цена проверены");
    assert.equal(await confirm.count(), 1);
    assert.ok((await root.innerText()).includes(state.next ? "2 250 ед." : "2 025 ед."));
  }
  assert.equal(page.url(), new URL("/club/staff/lessons", page.url()).href);
  await review();
  await capture("review");
  // A prior unresolved selection appeared after the page opened.
  const prior = JSON.stringify(["3".repeat(32), state.calls.at(-1)]);
  const stored = () => page.evaluate(key => sessionStorage.getItem(key), slot);
  const putPrior = () => page.evaluate(([key, value]) => sessionStorage.setItem(key, value), [slot, prior]);
  const clearPrior = () => page.evaluate(key => sessionStorage.removeItem(key), slot);
  await putPrior();
  await confirm.press("Enter");
  await screen("Новая отправка приостановлена");
  assert.equal(await stored(), prior);
  assert.deepEqual(state.steps, []);
  await capture("storage");
  await clearPrior();
  await button("Обновить время").press("Enter");
  await review();
  // Simulate storage silently discarding the write, without affecting subsequent reads.
  await page.evaluate(key => {
    const save = Storage.prototype.setItem;
    Storage.prototype.setItem = function (name, value) {
      if (name !== key) return save.call(this, name, value);
      Storage.prototype.setItem = save;
    };
  }, slot);
  await confirm.press("Enter");
  await screen("Новая отправка приостановлена");
  assert.equal(await stored(), null);
  assert.deepEqual(state.steps, []);
  await button("Обновить время").press("Enter");
  await review();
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
  const pending = await stored();
  assert.deepEqual(JSON.parse(pending), [original, state.calls.at(-1)]);
  async function rejectedCalculation(mode) {
    state.reply = mode;
    await lookup.press("Enter");
    await screen("Результат пока неизвестен");
    assert.equal(await stored(), pending);
    assert.equal(await confirm.count(), 0);
    assert.equal(await root.locator("#price-detail").count(), 0);
    assert.ok(!(await root.innerText()).includes(booking));
    await capture(mode);
  }
  await rejectedCalculation("different-rates");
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
  await rejectedCalculation("incomplete");
  state.identity = { ...state.identity, view: "d".repeat(32), lessonPartition: "e".repeat(32),
    lessonRecovery: "f".repeat(32) };
  await page.reload();
  await root.getByRole("radio").first().waitFor();
  assert.equal(await lookup.count(), 0);
  assert.equal(await confirm.count(), 0);
  await capture("other");
  state.identity = { ...state.identity, view: "1".repeat(32), lessonPartition: partition,
    lessonRecovery: "2".repeat(32) };
  await page.reload();
  await screen("Результат пока неизвестен");
  assert.equal(await root.getByRole("radio").count(), 0);
  assert.equal(await confirm.count(), 0);
  assert.ok(!(await root.innerText()).includes(original));
  await capture("resumed");
  state.reply = "success";
  await lookup.press("Enter");
  await screen("Бронь подтверждена");
  assert.equal(await lookup.count(), 0);
  assert.equal(await confirm.count(), 0);
  assert.ok((await root.innerText()).includes(booking));
  assert.ok((await root.innerText()).includes("2 025 ед."));
  assert.ok((await root.innerText()).includes("Запад · Корт 1 · С тренером"));
  const breakdown = root.getByRole("region", { name: "Расчёт при бронировании" });
  const detail = async () => (await breakdown.innerText()).replace(/\s+/g, " ");
  assert.match(await detail(), /25 мин.*3 000 ед.\/ч.*20 мин.*2 700 ед.\/ч.*По тарифу.*2 150 ед.*Скидка.*−125 ед/);
  assert.equal(await stored(), null);
  await capture("recovered");
  state.next = true;
  await button("Следующее занятие").press("Enter");
  await root.getByRole("radio").first().waitFor();
  await page.waitForFunction(() => document.activeElement?.matches("main p[tabindex]"));
  await paintedFocus(root.locator("p").filter({ hasText: "Местное время клуба" }));
  assert.ok(!(await root.innerText()).includes(booking));
  assert.equal(await root.getByRole("radio", { checked: true }).count(), 0);
  assert.equal(await breakdown.count(), 0);
  await capture("next");
  await review();
  state.reply = "delayed";
  state.wait = new Promise(resolve => { state.release = resolve; });
  try {
    await confirm.press("Enter");
    await screen("Подтверждаем бронь");
    await putPrior();
  } finally { state.release(); }
  await screen("Бронь подтверждена");
  assert.ok((await root.innerText()).includes("Корт 1"));
  assert.ok((await root.innerText()).includes(second));
  assert.ok(!(await root.innerText()).includes(booking));
  assert.match(await detail(), /45 мин.*3 000 ед.\/ч/);
  assert.doesNotMatch(await detail(), /Скидка|125 ед|2 700 ед/);
  await capture("booked");
  assert.equal(await stored(), prior);
  await clearPrior();
  await page.reload();
  await root.getByRole("radio").first().waitFor();
  assert.equal(await lookup.count(), 0);
  assert.deepEqual(state.steps, ["confirm", "confirm", "lookup", "lookup", "lookup", "lookup", "confirm"]);
  assert.equal(state.ok, true);
}
