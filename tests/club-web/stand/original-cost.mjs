// Run through scripts/check_notice_web.py on its disposable D2 club after restart.
import assert from "node:assert/strict";
import { exercise, focused, press } from "./club.mjs";

await exercise(async ({ origin, admin, signIn, day, number, step, current, pending, partition }) => {
  const page = await signIn(admin, 320, "Расписание", "/club", "main#club [data-receipt-finder]");
  const panel = page.locator("[data-receipt-finder]");
  const summary = panel.locator("summary");
  const field = panel.locator("#receipt-ref");
  const result = panel.getByRole("status").filter({ hasText: "Бронь № " + number });
  const calls = [];
  page.on("request", r => {
    if (r.url() === origin + "/club/staff/receipt" || r.url() === origin + "/club/gateway")
      calls.push(r.postDataJSON());
  });
  const normalize = s => s.replace(/\s+/g, " ").trim();
  async function check() {
    await focused(result);
    const text = normalize(await result.innerText());
    assert.match(text, /14:00–15:00 · Корт 1/);
    assert.match(text, /Запись перенесли.*16:00–17:00 · Корт 3/);
    assert.match(text, /Стоимость в расписании · 2 100 ₽/);
    assert.deepEqual((await result.locator("dt,dd").allInnerTexts()).map(normalize),
      ["Аренда корта", "1 876,54 ₽", "Тренер", "432,1 ₽", "Итого", "2 308,64 ₽"]);
    assert.ok(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth));
  }

  step("recover a moved lesson by number after a new staff login");
  await summary.press("Enter");
  await field.fill(number);
  await field.press("Enter");
  await check();
  await summary.press("Enter");
  await summary.press("Enter");
  await field.waitFor();
  assert.equal(await field.inputValue(), "");
  assert.equal(await panel.getByRole("status").count(), 0);

  step("same original price by initial court time after a peer move");
  await press(panel, "По времени");
  await panel.locator("#receipt-date").fill(day);
  await panel.locator("[name=original-time]").selectOption("14:00");
  await panel.locator("[name=original-court]").selectOption("1");
  await press(panel, "Найти квитанцию");
  await check();
  const run = calls[0].run;
  assert.ok(run);
  assert.deepEqual(calls, [{ run, number }, { run, date: day, start: "14:00", court: 1 }]);
  step("open an unpaid booking from the receipt while filtering for paid bookings");
  const payment = page.getByRole("combobox", { name: "Оплата", exact: true });
  await payment.selectOption("paid");
  await result.getByRole("link", { name: "Открыть текущую запись" }).press("Enter");
  const card = page.getByRole("article").filter({ hasText: number });
  await focused(card);
  assert.equal(await payment.inputValue(), "");
  assert.match(normalize(await card.innerText()), /16:00–17:00.*2 100 ₽/);
  await payment.selectOption("paid");
  await card.waitFor({ state: "detached" });
  await payment.selectOption("unpaid");
  await card.waitFor();
  assert.match(normalize(await card.innerText()), /Без оплаты/);
  assert.equal(calls.length, 2);
  console.log("D2 payment filter: moved booking revealed, hidden and restored without network calls.");
  console.log("D2 original cost browser: number and time agree, moved card opened, two reads and no commands.");

  step("restore the original tab request after the process restart");
  // Only the tab is reconstructed. The request, partition and both run IDs come from the real D2 API.
  const slot = "migo.local-club.v2." + partition + ".admin.pending";
  await page.evaluate(([key, data]) => sessionStorage.setItem(key, JSON.stringify(data)), [slot, pending]);
  await page.reload();
  const status = page.locator("main#club > div[role=status]").filter({ hasText: "После перезапуска найдена квитанция" });
  await focused(status);
  const summaryText = normalize(await status.innerText());
  assert.ok(summaryText.includes("Запрос уже обработан · № " + number));
  assert.match(summaryText, /Стоимость по исходной квитанции.*1 876,54 ₽.*432,1 ₽.*2 308,64 ₽/);
  assert.match(summaryText, /После этого запись изменили.*16:00–17:00 · Корт 3/);
  assert.equal(await page.evaluate(key => sessionStorage.getItem(key), slot), null);
  assert.notEqual(current, pending.run);
  assert.deepEqual(calls.slice(2), [pending.run, current].map(run => ({ actor: "admin", run, lookup: pending.command })));
  await status.getByRole("link", { name: /К записи/ }).press("Enter");
  await focused(card);
  assert.equal(await payment.inputValue(), "");
  assert.match(normalize(await card.innerText()), /16:00–17:00.*2 100 ₽/);
  assert.equal(calls.length, 4);
  console.log("D2 calendar restart: restored tab, original receipt and current card, two exact lookups, no writes.");
});
