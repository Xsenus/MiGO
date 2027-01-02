// After revision 24 changed both the court and the hours of one grouped interval.
import assert from "node:assert/strict";
import { button, exercise, focused, press } from "./club.mjs";

await exercise(async ({ owner, admin, day, origin, step, signIn }) => {
  const page = await signIn(owner, 390, "Тарифы кортов", "/club/tariffs", "main#rates [data-rates-ready]");
  const readonly = await signIn(admin, 320, "Тарифы кортов", "/club/tariffs", "main#rates [data-rates-ready]");
  const requests = [];
  page.on("request", r => {
    if (r.url() === origin + "/club/tariffs/data" && r.method() === "POST") requests.push(r.postDataJSON());
  });
  const main = page.locator("main#rates");
  const amount = main.locator("form [name=amount]");
  await amount.fill("1567,89");
  step("only an editor can reuse a price from a closed history page");
  for (const profile of [readonly, page]) {
    const history = profile.locator("main#rates details").filter({ hasText: "История изменений" });
    await history.locator("summary").first().press("Enter");
    await button(history, "Ранее").first().press("Enter");
    await focused(history.getByRole("status").filter({ hasText: "Записи 13–23 из 23" }));
    const group = history.locator("ol > li").filter({ hasText: "Версия 11 · 2 интервала" });
    await group.locator("summary").press("Enter");
    assert.equal(await group.getByRole("button").count(), profile === page ? 1 : 0);
  }
  const reuse = "Взять цены из записи № 11, интервал 1";
  const form = main.getByRole("form", { name: "Цены из истории" });
  const date = form.locator("[name=from]");
  await press(main, reuse);
  await focused(date);
  assert.equal(await date.inputValue(), day);
  await page.keyboard.press("Escape");
  await focused(button(main, reuse));
  assert.deepEqual(requests.map(r => [r.action, r.historyThrough]), [["history", 12]]);

  step("keep the moved interval and apply only the amounts from its own original group member");
  await press(main, reuse);
  await focused(date);
  await press(form, "Проверить условия");
  await focused(form.getByRole("heading", { name: "Проверьте изменения" }));
  assert.deepEqual(requests.map(r => r.action), ["history", "preview"]);
  const preview = requests[1];
  assert.ok(!("key" in preview) && preview.revision === 24 && preview.original.court === 3);
  assert.deepEqual(preview.band, { ...preview.original, price: 175025, coach: 0 });
  assert.match((await form.innerText()).replace(/\s+/g, " "),
    /Сейчас.*Корт 3 · 18:00–20:00.*записи № 11.*Корт 3 · 18:00–20:00.*1 750,25 ₽.*тренер \+0 ₽/);
  await press(form, "Подтвердить изменение");
  await focused(main.getByRole("status").filter({ hasText: "Условия тарифа изменены · версия 25" }));
  assert.equal(requests.length, 3);
  const { key, ...write } = requests[2];
  assert.ok(key);
  assert.deepEqual(write, { ...preview, action: "reprice" });
  assert.equal(await amount.inputValue(), "1567,89");
  assert.ok(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth));
  console.log("D2 tariff prices in Chrome: read-only admin, original group, cancel, current hours, one confirmed change.");
});
