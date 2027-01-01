// scripts/check_notice_web.py keeps this browser alive across two disposable stand processes.
// Marker files carry no request, login or session data.
import assert from "node:assert/strict";
import { existsSync, writeFileSync } from "node:fs";
import { join } from "node:path";
import { setTimeout as pause } from "node:timers/promises";
import { button, exercise, focused, press } from "./club.mjs";

await exercise(async ({ origin, openPage, closePage, markers, step, guestNumber, day, start, court, price,
  courtPrice, coachId, coachName, guestPrice }) => {
  const tabs = [];
  const target = "main#club [data-club-calendar]";
  const gateway = origin + "/club/gateway";
  const status = (page, hasText) => page.locator("main#club > div[role=status]").filter({ hasText });
  const amounts = async area => (await area.locator('dl[aria-label="Стоимость занятия"] dd').allInnerTexts())
    .map(value => value.replace(/[\s₽]/g, ""));
  const money = units => new Intl.NumberFormat("ru-RU", { maximumFractionDigits: 2 }).format(units / 100).replace(/\s/g, "");
  const lesson = [courtPrice, price - courtPrice, price].map(money);

  async function signIn(page, actor) {
    step(actor + " test login");
    await page.goto(origin + "/club/login");
    await page.getByLabel("Тестовый игрок").selectOption(actor);
    await press(page, "Получить код");
    step(actor + " test confirmation");
    const code = await page.locator("[data-demo-code]").innerText();
    await page.locator("input[name=code]").fill(code);
    await press(page, "Войти");
    step(actor + " return to the calendar");
    await page.getByRole("link", { name: "К расписанию", exact: true }).press("Enter");
    await page.waitForURL(origin + "/club");
  }

  for (const actor of ["player", "guest"]) {
    const page = await openPage(actor === "guest" ? 1440 : 390);
    const calls = [];
    let accepted;
    await page.route(gateway, async route => {
      const body = route.request().postDataJSON();
      if (body.lookup || body.command) calls.push(body);
      if (!body.command) return route.continue();
      // Only a first, signed request can reach the real writer. Lose the reply after commit.
      if (calls.length === 1 && body.requireClient === true && body.actor === actor) {
        const response = await route.fetch({ maxRedirects: 0, maxRetries: 0 });
        if (response.status() === 200) accepted = await response.json();
        await response.dispose();
      }
      return route.abort();
    });
    await signIn(page, actor);
    step(actor + " signed command and lost reply");
    await page.locator(target).waitFor();
    if (actor === "player") {
      await page.locator('input[name=date][value="' + day + '"]').press("Space");
      const chooser = page.locator("[data-coach-options]");
      await chooser.locator("summary").press("Enter");
      await chooser.locator("select[name=lesson-time]").selectOption(start);
      const trainer = chooser.getByRole("group", { name: coachName, exact: true });
      await trainer.getByRole("button", { name: new RegExp("^Корт " + court + " ") }).press("Enter");
      const choice = page.locator('input[name=slot][value="' + start + '-' + court + '"]');
      await focused(choice);
      assert.ok(await choice.isChecked());
      assert.equal(await page.locator("select[name=coach]").inputValue(), String(coachId));
      await press(page, "К проверке");
      const review = page.getByRole("dialog");
      await review.waitFor();
      assert.ok((await review.innerText()).includes(coachName));
      assert.deepEqual(await amounts(review), lesson);
      assert.equal(calls.length, 0);
      await press(page, "Забронировать корт");
    } else {
      await press(page.getByRole("article").filter({ hasText: guestNumber }), "Оплатить");
      await press(page, "Подтвердить тестовую оплату");
    }
    step(actor + " pending request in the original tab");
    await focused(status(page, "Ответ не получен"));
    const { command, run } = calls[0];
    assert.equal(calls.length, 1);
    assert.ok(accepted?.result && accepted.run === run && accepted.key === command.key);
    if (actor === "player") {
      assert.deepEqual(command, { key: command.key, action: "book", date: day, start, court, price,
        coach: true, coachId, expectedCourtPrice: courtPrice });
      assert.deepEqual(accepted.receiptPrice, { currency: "RUB", court: courtPrice, coach: price - courtPrice, total: price });
    } else {
      assert.equal(command.action, "pay");
      assert.equal(command.provider, "local");
      assert.equal(accepted.result.number, guestNumber);
    }
    const partition = accepted.calendar.clientPartition;
    assert.ok(partition);
    const key = "migo.local-club.v2." + partition + "." + actor + ".pending";
    const saved = () => page.evaluate(k => sessionStorage.getItem(k), key);
    assert.deepEqual(JSON.parse(await saved()), { command, run });
    const number = accepted.result.number;
    const booking = accepted.calendar.bookings.find(row => row.number === number);
    const slot = { date: booking.date, start: booking.start, court: booking.court };
    tabs.push({ page, actor, saved, calls, command, run, partition, number, slot });
  }
  assert.notEqual(tabs[0].partition, tabs[1].partition);
  assert.notEqual(tabs[0].number, tabs[1].number);
  step("wait for restarted club");
  writeFileSync(join(markers, "submitted"), "", { flag: "wx" });
  const deadline = Date.now() + 90000;
  while (!existsSync(join(markers, "ready"))) {
    if (existsSync(join(markers, "stop")) || Date.now() > deadline) throw new Error("Restart not available");
    await pause(100);
  }

  for (const { page, actor, saved, calls, command, run, number } of tabs) {
    step(actor + " public calendar after restart");
    await page.reload();
    await page.locator(target).waitFor();
    assert.equal(await button(page, "Проверить результат").count(), 0);
    assert.equal(calls.length, 1);
    assert.deepEqual(JSON.parse(await saved()), { command, run });
    await signIn(page, actor);
    step(actor + " original receipt in same tab");
    const restored = status(page, "После перезапуска найдена квитанция");
    await focused(restored);
    assert.ok((await restored.innerText()).includes("№ " + number));
    assert.equal(calls.length, 2);
    assert.ok(calls[1].run && calls[1].run !== run);
    assert.deepEqual(calls[1], { actor, run: calls[1].run, lookup: command, requireClient: true });
    assert.equal(await saved(), null);
    step(actor + " check the current card");
    const card = page.getByRole("article").filter({ hasText: number });
    await card.waitFor();
    if (actor === "player") {
      assert.match(await restored.innerText(), /Бронь подтверждена/);
      assert.deepEqual(await amounts(restored), lesson);
      assert.ok((await card.innerText()).includes(coachName));
    } else {
      assert.match(await restored.innerText(), /Тестовая оплата прошла/);
      assert.match((await card.innerText()).replace(/\s+/g, " "), /Оплачено · Симулятор клуба/);
      assert.equal(await button(card, "Оплатить").count(), 0);
    }
  }
  assert.ok(tabs.every(tab => tab.calls.length === 2));
  console.log("D2 client tabs: committed book and simulated payment, both replies lost, public profiles skipped, one signed lookup each, no repeats.");
  step("close original client tabs");
  for (const { page } of tabs) await closePage(page);
  for (const { actor, number, slot, calls } of tabs) {
    step(actor + " new browser context");
    const page = await openPage(actor === "guest" ? 390 : 1440);
    const searches = [], unexpected = [];
    await page.route(gateway, route => {
      const body = route.request().postDataJSON();
      if (!body.command && !body.lookup) return route.continue();
      unexpected.push(body);
      return route.abort();
    });
    page.on("request", request => {
      if (request.url() === origin + "/club/receipt") searches.push(request.postDataJSON());
    });
    await page.goto(origin + "/club");
    await page.locator(target).waitFor();
    const panel = page.locator("main#club [data-receipt-finder]");
    assert.equal(await panel.count(), 0);
    assert.ok(await page.evaluate(() => !Object.keys(sessionStorage).some(k => k.endsWith(".pending"))));
    await signIn(page, actor);
    step(actor + " search for a different customer's number");
    await panel.locator("summary").press("Enter");
    const field = panel.locator("#receipt-ref");
    const status = panel.getByRole("status");
    const other = tabs.find(tab => tab.actor !== actor).number;
    await field.fill(other);
    await field.press("Enter");
    await focused(status.filter({ hasText: "Однозначного совпадения нет" }));
    assert.doesNotMatch(await status.innerText(), /MG-|₽/);
    step(actor + " original receipt by number");
    await field.fill(number);
    await field.press("Enter");
    const found = status.filter({ hasText: "Бронь № " + number });
    await focused(found);
    const original = await amounts(found);
    assert.deepEqual(original, actor === "player" ? lesson : [money(guestPrice)]);
    step(actor + " original receipt by local slot");
    await press(panel, "По времени");
    await panel.locator("#receipt-date").fill(slot.date);
    await panel.locator("[name=original-time]").selectOption(slot.start);
    await panel.locator("[name=original-court]").selectOption(String(slot.court));
    await press(panel, "Найти квитанцию");
    await focused(found);
    assert.deepEqual(await amounts(found), original);
    const run = calls[1].run;
    assert.deepEqual(searches, [{ actor, query: { run, number: other } },
      { actor, query: { run, number } }, { actor, query: { run, ...slot } }]);
    step(actor + " open the current booking");
    await found.getByRole("link", { name: "Открыть текущую запись" }).press("Enter");
    await focused(page.getByRole("article").filter({ hasText: number }));
    assert.deepEqual(unexpected, []);
  }
  console.log("D2 fresh clients: both tabs closed, signed in again, other profile hidden, own number and slot agree, no commands.");
  console.log("D2 signed lesson: named trainer, court and total agreed at review and commit. Price split survived restart, number and time lookups.");
});
