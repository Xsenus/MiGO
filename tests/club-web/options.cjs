// Run on a fresh isolated fixture. Uses two tabs to race configuration and simulate lost replies.
const { chromium, webkit, expect } = require("@playwright/test");
const { AxeBuilder } = require("@axe-core/playwright");
const assert = require("node:assert/strict");
const path = require("node:path");
const port = process.env.CLUB_TEST_PORT || "3137";
assert.match(port, /^[1-9]\d{0,4}$/);
const base = "http://127.0.0.1:" + port + "/club";
const button = (page, name) => page.getByRole("button", { name, exact: true });
const select = (page, name) => page.getByRole("checkbox", { name, exact: true });
const capture = async (page, name) => {
  if (process.env.CLUB_SCREENSHOTS) await page.screenshot({
    path: path.join(process.env.CLUB_SCREENSHOTS, name + ".png"), fullPage: !name.startsWith("provider-"),
  });
  assert.equal(await page.evaluate(() => document.documentElement.scrollWidth > innerWidth), false, name);
  const { violations } = await new AxeBuilder({ page }).analyze();
  assert.deepEqual(violations.map(v => [v.id, v.nodes.map(n => n.target)]), [], name);
};

async function scenario(engine, width, index) {
  const browser = await engine.launch(engine === chromium ? { channel: "chrome" } : {});
  try {
    const context = await browser.newContext({ viewport: {width, height: 900}, reducedMotion: "reduce",
      locale: "ru-RU" });
    context.setDefaultTimeout(6000);
    const settings = await context.newPage(), player = await context.newPage();
    const errors = [];
    for (const p of [settings, player]) {
      p.on("pageerror", e => errors.push(e.message));
      await p.goto(base + "/settings");
      await p.locator("[data-options-ready]").waitFor();
    }
    const save = button(settings, "Сохранить настройки");
    const sms = select(settings, "SMS");
    await select(settings, "Электронная почта").uncheck();
    await sms.uncheck();
    await expect(save).toBeDisabled();
    await expect(settings.locator("form").getByRole("alert")).toBeVisible();
    await sms.focus();
    await settings.keyboard.press("Space");
    await select(settings, "Требовать код при входе").check();
    await select(settings, "Симулятор клуба").uncheck();
    await select(settings, "ЮKassa").check();
    await select(settings, "Т-Банк").check();
    await capture(settings, "settings-" + width);
    await settings.route("**/club/settings/data", async route => {
      const received = await route.fetch();
      assert.equal(received.status(), 200);
      await route.abort();
    }, { times: 1 });
    await save.click();
    await expect(settings.getByRole("status")).toContainText("Стенд не ответил");
    await save.click();
    await expect(settings.getByRole("status")).toContainText("Настройки сохранены");
    await expect(settings.getByRole("status")).toBeFocused();
    await select(player, "Т-Банк").check();
    await button(player, "Сохранить настройки").click();
    await expect(player.getByRole("status")).toContainText("Настройки уже изменились");
    await button(player, "Загрузить текущую версию").click();
    await expect(select(player, "SMS")).toBeChecked();
    await player.goto(base);
    await expect(player.getByText(/Доступ ограничен/)).toBeVisible();
    await expect(player.locator("[data-club-calendar]")).toHaveCount(0);
    await player.getByRole("link", { name: "Вход", exact: true }).click();
    await expect(player.getByRole("radio", { name: "SMS" })).toBeChecked();
    await expect(player.getByRole("radio")).toHaveCount(1);
    await player.getByLabel("Тестовый игрок").selectOption("guest");
    await capture(player, "login-" + width);
    await button(player, "Получить код").click();
    const input = player.getByLabel("Код из шести цифр");
    await expect(input).toBeFocused();
    await button(player, "Отмена").click();
    await expect(player.getByRole("status")).toContainText("Вход отменён");
    await button(player, "Получить код").click();
    await expect(input).toBeFocused();
    const demo = await player.locator("[data-demo-code]").innerText();
    await input.fill(demo === "123456" ? "999999" : "123456");
    await input.press("Enter");
    await expect(player.getByRole("status")).toContainText("Код не подошёл");
    await expect(player.getByRole("status")).toBeFocused();
    assert.deepEqual((await new AxeBuilder({page: player}).analyze()).violations.map(v => v.id), []);
    await input.fill(demo);
    await input.press("Enter");
    await expect(player.getByText("Женя · вы вошли")).toBeVisible();
    const cookie = (await context.cookies()).find(c => c.name === "migo-club-" + port);
    assert.ok(cookie?.httpOnly && cookie.sameSite === "Strict" && cookie.path === "/club");
    await player.getByRole("link", {name: "К расписанию", exact: true}).click();
    await player.locator("[data-club-calendar]").waitFor();
    await expect(player.locator("select[name=role]")).toHaveValue("guest");
    await player.locator('input[name=date]').nth(index).check();
    await player.locator('input[name=slot][value="17:00-2"]').check();
    await button(player, "К проверке").click();
    await button(player, "Забронировать корт").click();
    await button(player, "Оплатить").first().click();
    const payment = player.getByRole("dialog").getByRole("combobox");
    await payment.selectOption("tbank");
    await capture(player, "provider-" + width);
    await select(settings, "Т-Банк").uncheck();
    await save.click();
    await expect(settings.getByRole("status")).toContainText("Настройки сохранены");
    await button(player, "Подтвердить тестовую оплату").click();
    await expect(player.getByText(/Данные изменились/)).toBeVisible();
    await button(player, "Оплатить").first().click();
    await expect(player.getByRole("dialog")).toContainText("ЮKassa");
    await button(player, "Подтвердить тестовую оплату").click();
    await expect(player.getByText("Оплачено · ЮKassa").first()).toBeVisible();
    const second = await context.newPage();
    await second.goto(base);
    await second.locator("select[name=role]").selectOption("guest");
    await second.locator("[data-club-calendar]").waitFor();
    await player.goto(base + "/reports");
    await player.locator("select[name=role]").selectOption("finance");
    await expect(player.getByText("· ЮKassa").first()).toBeVisible();
    await capture(player, "provider-report-" + width);
    await player.goto(base + "/login");
    await expect(button(player, "Выйти")).toBeEnabled();
    const outgoing = [];
    player.on("request", r => {
      if (r.url().endsWith("/club/settings/data") && r.method() === "POST") outgoing.push(r.postDataJSON().action);
    });
    await button(player, "Выйти").click();
    await expect(player.getByRole("status")).toContainText("Сеанс завершён");
    await expect(second.getByText(/Условия входа изменились/)).toBeVisible();
    await expect(second.locator("[data-club-calendar]")).toHaveCount(0);
    await expect(player.getByRole("status")).toContainText("Сеанс завершён");
    expect(outgoing).toEqual(["logout"]);
    await player.goto(base);
    await expect(player.getByText(/Доступ ограничен/)).toBeVisible();
    await select(settings, "Электронная почта").check();
    await select(settings, "Требовать код при входе").uncheck();
    await select(settings, "Симулятор клуба").check();
    await select(settings, "ЮKassa").uncheck();
    await save.click();
    await expect(settings.getByRole("status")).toContainText("Настройки сохранены");
    assert.deepEqual(errors, []);
    console.log(engine.name(), width, "options, retry, code, cookies, provider conflict, logout and axe OK");
  } finally { await browser.close(); }
}

(async () => {
  await scenario(chromium, 320, 4);
  await scenario(webkit, 1440, 5);
})().catch(error => { console.error(error); process.exitCode = 1; });
