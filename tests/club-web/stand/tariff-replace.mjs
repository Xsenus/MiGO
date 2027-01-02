// One rule from a previously published group, after the history and receipt checks.
import assert from "node:assert/strict";
import { button, exercise, focused, loseReply, press } from "./club.mjs";

await exercise(async ({ owner, day, origin, step, signIn }) => {
  const page = await signIn(owner, 390, "Тарифы кортов", "/club/tariffs", "main#rates [data-rates-ready]");
  const path = origin + "/club/tariffs/data";
  const main = page.locator("main#rates");
  const rule = main.locator("section ul li").filter({ hasText: "Корт 2 · 17:00–19:00" });
  const commands = [];
  page.on("request", r => {
    if (r.url() === path && r.method() === "POST") commands.push(r.postDataJSON());
  });
  const form = rule.getByRole("form", { name: "Изменить условия" });
  const field = name => form.locator("[name=" + name + "]");
  const status = text => main.getByRole("status").filter({ hasText: text });
  const save = "Подтвердить изменение";
  step("preview conflicting adjacent group member");
  await press(rule, "Изменить условия");
  assert.equal(await field("from").inputValue(), day);
  await field("start").selectOption("18");
  await field("end").selectOption("20");
  await field("amount").fill("1980,75");
  await field("coach").fill("510");
  await press(form, "Проверить условия");
  await focused(form.getByRole("alert").filter({ hasText: /19:00–20:00.*Корт 2/ }));
  assert.equal(await button(form, save).count(), 0);

  step("review old and new tariff terms without writing");
  await field("court").selectOption("3");
  await press(form, "Проверить условия");
  await focused(form.getByRole("heading", { name: "Проверьте изменения" }));
  assert.match(await form.innerText(), /Корт 2 · 17:00–19:00[\s\S]*Корт 3 · 18:00–20:00/);
  assert.deepEqual(commands.map(c => [c.action, c.revision, c.key]), [["preview", 23, undefined],
    ["preview", 23, undefined]]);

  step("lose tariff replacement receipt after one commit");
  const verify = await loseReply(page, path, "reprice", data =>
    data.revision === 24 && data.saved === 24 && data.history[0].previous.court === 2 &&
    data.history[0].band.court === 3);
  await press(form, save);
  await focused(status("Ответ не получен"));
  verify();
  await page.unroute(path);
  step("replay and compare both schedules in history");
  await press(main, "Повторить");
  await focused(status("Условия тарифа изменены · версия 24"));
  assert.equal(commands.length, 4);
  assert.deepEqual(commands[2], commands[3]);
  const { key, ...write } = commands[3];
  assert.ok(key);
  assert.deepEqual(write, { ...commands[1], action: "reprice" });
  await main.getByText("История изменений", { exact: true }).press("Enter");
  const latest = main.locator("details ol li").first();
  assert.match(await latest.innerText(), /Было[\s\S]*Корт 2 · 17:00–19:00[\s\S]*Стало[\s\S]*Корт 3 · 18:00–20:00/);
  console.log("D2 tariff replacement in Chrome: conflict, review, lost response, same receipt, one revision.");
});
