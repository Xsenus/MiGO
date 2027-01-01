// End the other court's multi-day rate after completing the original price checks.
import assert from "node:assert/strict";
import { button, exercise, focused, loseReply, press } from "./club.mjs";

await exercise(async ({ owner, day, until, origin, step, signIn }) => {
  const page = await signIn(owner, 320, "Тарифы кортов", "/club/tariffs", "main#rates [data-rates-ready]");
  const path = origin + "/club/tariffs/data";
  const main = page.locator("main#rates");
  const rule = main.locator("section ul > li").filter({ hasText: "Корт 3 · 09:00–17:00" });
  const commands = [];
  page.on("request", r => {
    if (r.url() === path && r.method() === "POST") commands.push(r.postDataJSON());
  });
  const confirm = "Подтвердить завершение";
  const form = rule.getByRole("form", { name: "Завершение тарифа" });
  const date = form.locator("[name=stopFrom]");
  const status = text => main.getByRole("status").filter({ hasText: text });
  step("choose the last day of the special third court rate");
  await press(rule, "Завершить");
  await press(rule, "Выбрать дату и проверить цены");
  await focused(date);
  assert.equal(await date.getAttribute("max"), day);
  await date.fill(day);
  assert.equal(await button(rule, confirm).count(), 0);

  step("compare the two base amounts without a write");
  const [response] = await Promise.all([
    page.waitForResponse(r => r.url() === path), press(form, "Проверить цены"),
  ]);
  assert.equal(response.status(), 200);
  const review = await response.json();
  await focused(form.getByRole("heading", { name: "Возврат к базовым ценам" }));
  assert.equal(commands.length, 1);
  assert.equal(commands[0].action, "preview");
  assert.ok(!("key" in commands[0]) && !("saved" in review));
  assert.equal(review.revision, 25);
  assert.equal(review.effective, day);
  assert.deepEqual(review.retained, { ...commands[0].original, through: until });
  assert.deepEqual(review.prices, [{ row: 1, start: 9, end: 17,
    current: { court: 160000, coach: 50000, total: 210000 },
    proposed: { court: 120000, coach: 80000, total: 200000 } }]);
  step("drop the scheduled stop reply after commit and repeat with the original key");
  const verify = await loseReply(page, path, "stop", data =>
    data.revision === 26 && data.saved === 26 && data.history[0].retainedThrough === until);
  await press(form, confirm);
  await focused(status("Ответ не получен"));
  verify();
  await page.unroute(path);
  await press(main, "Повторить");
  await focused(status("Завершение тарифа сохранено · версия 26"));
  assert.equal(commands.length, 3);
  assert.deepEqual(commands[1], commands[2]);
  const { key, ...write } = commands[2];
  assert.ok(key);
  assert.deepEqual(write, { ...commands[0], action: "stop" });
  await main.getByText("История изменений", { exact: true }).press("Enter");
  const entry = main.locator("details ol li").first();
  assert.match(await entry.innerText(), /Срок тарифа сокращён[\s\S]*Прежние условия[\s\S]*Корт 3/);
  console.log("D2 scheduled stop in Chrome: date, verified preview, lost reply, same request, one audit revision.");
});
