// Use a fresh interactive fixture. Playwright and axe live in a separate QA installation.
const { chromium, webkit, expect } = require("@playwright/test");
const { AxeBuilder } = require("@axe-core/playwright");
const assert = require("node:assert/strict");
const path = require("node:path");

const port = process.env.CLUB_TEST_PORT || "3137";
assert.match(port, /^[1-9]\d{0,4}$/);
const url = "http://127.0.0.1:" + port + "/club";
const ready = page => page.locator("[data-club-calendar]").waitFor();
const button = (page, name) => page.getByRole("button", { name, exact: true });
const role = async (page, value) => {
  await page.locator("select[name=role]").selectOption(value);
  await ready(page);
  await expect(page.locator("select[name=role]")).toHaveValue(value);
};
const date = (page, index) => page.locator("input[name=date]").nth(index).check();
const choose = (page, value) => page.locator('input[name=slot][value="' + value + '"]').check();
const capture = async (page, name) => {
  if (process.env.CLUB_SCREENSHOTS) await page.screenshot({
    path: path.join(process.env.CLUB_SCREENSHOTS, name + ".png"),
  });
  assert.equal(await page.evaluate(() => document.documentElement.scrollWidth > innerWidth), false, name);
  const { violations } = await new AxeBuilder({ page }).analyze();
  assert.deepEqual(violations.map(v => [v.id, v.nodes.map(n => n.target)]), [], name);
};

async function scenario(engine, width, index) {
  const name = engine.name();
  const browser = await engine.launch(engine === chromium ? { channel: "chrome" } : {});
  try {
    const viewport = { width, height: 900 };
    const context = await browser.newContext({ viewport, locale: "ru-RU", reducedMotion: "reduce" });
    context.setDefaultTimeout(5000);
    const player = await context.newPage();
    const rival = await context.newPage();
    const errors = [];
    for (const page of [player, rival]) {
      page.on("pageerror", error => errors.push(error.message));
      await page.goto(url);
      await ready(page);
    }
    await role(rival, "guest");
    for (const page of [player, rival]) {
      await date(page, index);
      await page.locator("select[name=coach]").selectOption("coach");
      await choose(page, "11:00-1");
    }
    await player.reload();
    await ready(player);
    await expect(player.locator('input[name=slot]:checked')).toHaveValue("11:00-1");
    await button(player, "К проверке").focus();
    await player.keyboard.press("Enter");
    await capture(player, name + "-dialog");
    await player.keyboard.press("Escape");
    await expect(player.getByRole("dialog")).toHaveCount(0);
    await expect(button(player, "К проверке")).toBeFocused();
    await button(player, "К проверке").click();
    // Drop a real success response after the API has committed. Reload then repeat the exact command.
    await player.route("**/club/gateway", async route => {
      const result = await route.fetch();
      assert.equal(result.status(), 200);
      await route.abort("failed");
    }, { times: 1 });
    await button(player, "Забронировать корт").click();
    await button(player, "Повторить запрос").waitFor();
    await player.reload();
    await ready(player);
    await button(player, "Повторить запрос").click();
    await player.getByText(/Бронь подтверждена/).waitFor();
    await expect(player.locator("article").filter({ hasText: "Подтверждена" })).toHaveCount(1);
    const ref = (await player.locator("article").filter({ hasText: "Подтверждена" }).textContent()).match(/MG-\d+/)[0];

    await button(rival, "К проверке").click();
    await button(rival, "Забронировать корт").click();
    await rival.getByText(/Это время уже заняли/).waitFor();
    await expect(rival.locator("article").filter({ hasText: ref })).toHaveCount(0);
    await expect(rival.getByRole("status").filter({hasText:"уже заняли"})).toBeFocused();
    await capture(rival, name + "-conflict");
    await button(rival, "Обновить расписание").click();
    await ready(rival);
    await role(rival, "admin");
    await date(rival, index);
    const staffRow = rival.locator("article").filter({ hasText: ref });
    await expect(staffRow).toContainText("Саша");
    await capture(rival, name + "-admin");
    await button(staffRow, "Перенести").click();
    await choose(rival, "11:00-2");
    await button(rival, "К проверке").click();
    await button(rival, "Подтвердить перенос").click();
    await expect(staffRow).toContainText("Корт 2");
    await role(rival, "coach");
    await date(rival, index);
    await expect(staffRow).toContainText("Корт 2");
    await expect(staffRow.getByRole("button")).toHaveCount(0);

    await button(player, "Обновить").click();
    const row = player.locator("article").filter({ hasText: ref });
    await expect(row).toContainText("Корт 2");
    await player.getByRole("link", { name: "Мои брони" }).click();
    await expect(button(row, "Оплатить")).toBeInViewport();
    await button(row, "Оплатить").click();
    await button(player, "Подтвердить тестовую оплату").click();
    await expect(row).toContainText("Оплачено");
    await button(row, "Отменить").click();
    await button(player, "Отменить бронь").click();
    await expect(row).toContainText("Полный возврат");
    await capture(player, name + "-refund");
    await context.setOffline(true);
    await expect(player.getByText(/Нет сети/)).toBeVisible();
    await context.setOffline(false);
    await button(player, "Обновить").click();
    await expect(player.locator('input[name=slot][value="11:00-2"]')).toHaveCount(1);
    await player.getByRole("link", { name: "Отчёты" }).click();
    const owner = player.locator("[data-club-report=owner]");
    await expect(owner.locator("tbody tr")).toHaveCount(21);
    await expect(owner).not.toContainText(ref);
    await player.locator("select[name=date]").selectOption({ index: index + 1 });
    await expect(owner.locator("tbody tr")).toHaveCount(3);
    await capture(player, name + "-owner");
    const accounting = player.locator("[data-club-report=finance]");
    await player.locator("select[name=role]").selectOption("finance");
    await expect(accounting).toContainText(ref);
    await expect(accounting).toContainText("Возвращено");
    await expect(accounting).toContainText("Совпадает");
    await capture(player, name + "-finance");
    const downloaded = player.waitForEvent("download");
    await button(player, "Скачать CSV").click();
    const csv = await downloaded;
    const text = require("node:fs").readFileSync(await csv.path(), "utf8");
    assert(text.includes(ref) && text.includes("Возвращено") && !text.includes("Саша"));
    await player.route("**/reports/data", route => route.abort("failed"), { times: 1 });
    await button(player, "Обновить").click();
    await expect(button(player, "Скачать CSV")).toBeDisabled();
    await expect(accounting).toHaveCount(0);
    await button(player, "Повторить").click();
    await expect(accounting).toContainText(ref);
    await player.locator("select[name=role]").selectOption("owner");
    await expect(owner).toBeVisible();
    await expect(accounting).toHaveCount(0);
    assert.deepEqual(errors, []);
    console.log(name, width, "booking, retry, conflict, move, coach, payment, refund, reports, CSV and axe OK");
  } finally {
    await browser.close();
  }
}

(async () => {
  await scenario(chromium, 1440, 3);
  await scenario(webkit, 390, 4);
})().catch(error => { console.error(error); process.exitCode = 1; });
