// Fresh temporary LocalClub. The owner changes a future tariff in another tab.
// Each viewport uses a different date. Both conflicts come from the real API.
const assert = require("node:assert/strict");
const path = require("node:path");
const { chromium, webkit, expect } = require("@playwright/test");
const { AxeBuilder } = require("@axe-core/playwright");

const port = process.env.CLUB_TEST_PORT;
assert.match(port, /^[1-9]\d{0,4}$/);
if (process.env.CLUB_TEST_CHROMIUM) assert(path.isAbsolute(process.env.CLUB_TEST_CHROMIUM));
const base = "http://127.0.0.1:" + port + "/club";
const button = (page, name) => page.getByRole("button", { name, exact: true });
const executablePath = process.env.CLUB_TEST_CHROMIUM;

async function scenario(engine, width, day) {
  const browser = await engine.launch(engine === webkit ? {} : executablePath ? { executablePath } : { channel: "chrome" });
  try {
    const context = await browser.newContext({
      locale: "ru-RU", viewport: { width, height: 900 }, reducedMotion: width === 320 ? "reduce" : "no-preference",
    });
    context.setDefaultTimeout(7000);
    const player = await context.newPage(), owner = await context.newPage();
    const errors = [], writes = [];
    for (const page of [player, owner]) page.on("pageerror", e => errors.push(e.message));
    player.on("request", request => {
      if (request.url() !== base + "/gateway" || request.method() !== "POST") return;
      const { command } = request.postDataJSON();
      if (command) writes.push(command);
    });
    const notice = player.getByRole("status").filter({ hasText: "Цена изменилась" });
    const review = button(player, "Проверить новую цену");
    const dialog = player.getByRole("dialog");
    const summary = player.getByRole("group", { name: "Выбор", exact: true });
    const status = owner.getByRole("status");
    const check = () => button(player, "К проверке").press("Enter");
    const choose = time => player.locator('input[name="slot"][value="' + time + '-2"]').check();
    async function capture(label) {
      if (process.env.CLUB_SCREENSHOTS) await player.screenshot({
        path: path.join(process.env.CLUB_SCREENSHOTS, "calendar-price-" + width + "-" + label + ".png"),
      });
      assert(await player.evaluate(() => document.documentElement.scrollWidth <= innerWidth), label);
      const { violations } = await new AxeBuilder({ page: player }).analyze();
      assert.deepEqual(violations.map(v => [v.id, v.nodes.map(n => n.target)]), [], label);
    }
    async function reprice(amount, coach) {
      await button(owner, "Изменить цену").click();
      const form = owner.getByRole("form", { name: "Изменить цену" });
      await form.locator("[name=amount]").fill(amount);
      await form.locator("[name=coach]").fill(coach);
      await button(form, "Сохранить цену").click();
      await expect(status).toContainText("Цена изменена");
      await expect(form).toHaveCount(0);
    }
    async function conflict(label) {
      const response = player.waitForResponse(base + "/gateway");
      await button(dialog, label).press("Enter");
      const reply = await response;
      assert.equal(reply.status(), 409);
      assert.equal((await reply.json()).error, "stale");
      await expect(notice).toBeFocused();
    }

    await player.goto(base);
    if (day === 2) await player.locator("select[name=role]").selectOption("guest");
    const date = player.locator("input[name=date]").nth(day);
    await date.check();
    const iso = await date.inputValue();
    const dateLabel = new Intl.DateTimeFormat("ru-RU", { day: "numeric", month: "long", timeZone: "UTC" })
      .format(new Date(iso));
    const coach = player.locator("select[name=coach]");
    await coach.selectOption("coach");
    await choose("12:00");
    await check();
    await expect(dialog).toContainText(/2\s?000\s?₽/);
    await owner.goto(base + "/tariffs");
    await owner.locator("[data-rates-ready]").waitFor();
    await owner.locator("[name=court]").selectOption("2");
    await owner.locator("[name=from]").fill(iso);
    await expect(owner.locator("[name=through]")).toHaveValue(iso);
    await owner.locator("[name=amount]").fill("1575,50");
    await owner.locator("[name=coach]").fill("625");
    await button(owner, "Добавить тариф").click();
    await expect(status).toContainText("Тариф добавлен");

    await conflict("Забронировать корт");
    await expect(notice).toContainText("Бронь не создана");
    await expect(notice).toContainText(dateLabel + " · 12:00–13:00 · Корт 2 · Алексей");
    await expect(notice).toContainText(/Корт · было 1\s?200\s?₽, теперь 1\s?575,5\s?₽/);
    await expect(notice).toContainText(/Тренер · было 800\s?₽, теперь 625\s?₽/);
    await expect(notice).toContainText(/Итого · было 2\s?000\s?₽, теперь 2\s?200,5\s?₽/);
    await expect(summary).toContainText(/2\s?200,5\s?₽/);
    await expect(date).toBeChecked();
    await expect(coach).toHaveValue("coach");
    await expect(player.locator("input[name=slot]:checked")).toHaveValue("12:00-2");
    await capture("conflict");
    await player.keyboard.press("Tab");
    await expect(review).toBeFocused();
    await player.keyboard.press("Enter");
    await expect(dialog).toContainText(/2\s?200,5\s?₽/);
    await player.keyboard.press("Escape");
    await expect(review).toBeFocused();
    assert.equal(writes.length, 1);

    // A refresh must also detect a new court/coach split when the total stays the same.
    await reprice("1600,50", "600");
    const refreshed = player.waitForResponse(base + "/gateway");
    await button(player, "Обновить расписание").click();
    assert.equal((await refreshed).status(), 200);
    await expect(player.locator("[data-club-calendar]")).toHaveAttribute("aria-busy", "false");
    await expect(notice).toHaveCount(0);
    const changed = player.getByRole("status").filter({ hasText: "Изменились цена корта и доплата за тренера." });
    await expect(changed).toBeFocused();
    await expect(button(changed, "Проверить новые условия")).toBeEnabled();
    await expect(changed).toContainText(/Корт · было 1\s?575,5\s?₽, теперь 1\s?600,5\s?₽/);
    await expect(changed).toContainText(/Тренер · было 625\s?₽, теперь 600\s?₽/);
    await expect(changed).toContainText(/Итого без изменений · 2\s?200,5\s?₽/);
    await reprice("1400,99", "0");
    await button(player, "Обновить").click();
    await expect(notice).toBeFocused();
    await expect(notice).toContainText(/Тренер · было 600\s?₽, теперь без доплаты/);
    await expect(notice).toContainText(/Итого · было 2\s?200,5\s?₽, теперь 1\s?400,99\s?₽/);
    await expect(notice).not.toContainText("Бронь не создана");
    await review.press("Enter");
    await expect(dialog).toContainText(/1\s?400,99\s?₽/);
    await expect(dialog).toContainText("Без доплаты");
    assert.equal(writes.length, 1);
    await button(dialog, "Забронировать корт").click();
    await expect(player.getByRole("status").filter({ hasText: "Бронь подтверждена" })).toBeFocused();
    assert.equal(writes.length, 2);
    const [first, second] = writes;
    assert.notEqual(first.key, second.key);
    assert.equal(first.price, 200000);
    assert.equal(first.expectedCourtPrice, 120000);
    assert.deepEqual(second, { ...first, price: 140099, expectedCourtPrice: 140099, key: second.key });
    await expect(player.getByRole("status").filter({ hasText: "Бронь подтверждена" })).toContainText("Без доплаты");
    const record = player.getByRole("article").filter({ hasText: dateLabel + " · 12:00–13:00" });
    await expect(record).toContainText(/1\s?400,99\s?₽/);

    // A paid move cannot be approved at a different total.
    await button(record, "Оплатить").click();
    await button(dialog, "Подтвердить тестовую оплату").click();
    await expect(record).toContainText("Оплачено");
    await button(record, "Перенести").click();
    const transfer = player.getByRole("group", { name: /^Перенос № / });
    await expect(transfer).toContainText("Тренер в брони · Алексей");
    await choose("13:00");
    await check();
    await reprice("1500", "0");
    await conflict("Подтвердить перенос");
    await expect(notice).toContainText("Перенос не выполнен");
    await expect(notice).toContainText("Текущая бронь · " + dateLabel + " · 12:00–13:00 · Корт 2");
    await expect(notice).toContainText("Новое время · " + dateLabel + " · 13:00–14:00 · Корт 2");
    await expect(notice).toContainText("Сумма должна совпадать с оплатой");
    await expect(notice).toContainText(/Корт · было 1\s?400,99\s?₽, теперь 1\s?500\s?₽/);
    await expect(notice).toContainText("Тренер · по-прежнему без доплаты");
    await expect(notice).toContainText(/Для переноса выберите время за 1\s?400,99\s?₽/);
    await expect(review).toHaveCount(0);
    await expect(button(player, "К проверке")).toBeDisabled();
    await expect(transfer).toContainText(dateLabel + " · 12:00–13:00 · Корт 2");
    await expect(transfer).toContainText("Тренер в брони · Алексей");
    await capture("paid-move");
    await button(player, "Оставить как есть").press("Enter");
    await expect(transfer).toHaveCount(0);
    await expect(date).toBeFocused();
    await expect(notice).toHaveCount(0);
    await expect(record).toContainText(/1\s?400,99\s?₽/);
    assert.deepEqual(writes.map(w => w.action), ["book", "book", "pay", "move"]);
    await button(owner, "Завершить").click();
    await button(owner, "Подтвердить завершение").click();
    await expect(status).toContainText("Тариф завершён");
    assert.deepEqual(errors, []);
    console.log(engine.name(), browser.version(), width, "price conflict, refresh, paid move, keyboard and axe OK");
  } finally { await browser.close(); }
}

(async () => {
  await scenario(chromium, 320, 1);
  await scenario(chromium, 1440, 2);
  await scenario(executablePath ? chromium : webkit, 768, 3);
})().catch(error => { console.error(error); process.exitCode = 1; });
