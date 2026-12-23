// Run on a fresh isolated fixture. No external accounts, no real data.
const { chromium, webkit, expect } = require("@playwright/test");
const { AxeBuilder } = require("@axe-core/playwright");
const assert = require("node:assert/strict");
const path = require("node:path");
const port = process.env.CLUB_TEST_PORT || "3137";
assert.match(port, /^[1-9]\d{0,4}$/);
const base = "http://127.0.0.1:" + port + "/club";
const button = (page, name) => page.getByRole("button", { name, exact: true });
const role = p => p.locator("select[name=role]");
const message = p => p.locator('[tabindex="-1"][role="status"]');
const article = p => p.getByRole("article");
const ready = p => p.locator("[data-people-ready]").waitFor();
async function capture(page, label) {
  if (process.env.CLUB_SCREENSHOTS)
    await page.screenshot({path: path.join(process.env.CLUB_SCREENSHOTS, label + ".png"), fullPage: !label.includes("confirm")});
  assert.equal(await page.evaluate(() => document.documentElement.scrollWidth > innerWidth), false, label);
  const { violations } = await new AxeBuilder({ page }).analyze();
  assert.deepEqual(violations.map(v => [v.id, v.nodes.map(n => n.target)]), [], label);
}

async function scenario(engine, width) {
  const browser = await engine.launch(engine === chromium ? { channel: "chrome" } : {});
  try {
    const context = await browser.newContext({ viewport: {width, height: 900}, locale: "ru-RU",
      reducedMotion: width === 320 ? "reduce" : "no-preference" });
    context.setDefaultTimeout(6000);
    const page = await context.newPage(), rival = await context.newPage(), player = await context.newPage();
    const errors = [];
    for (const p of [page, rival, player]) p.on("pageerror", e => errors.push(e.message));
    await page.goto(base);
    await role(page).selectOption("admin");
    await page.getByRole("link", { name: "Люди клуба" }).click();
    await ready(page);
    await capture(page, "people-" + width);
    await rival.goto(base + "/people");
    await ready(rival);
    await player.goto(base + "/login");
    await button(player, "Получить код").click();
    await player.locator("[data-demo-code]").waitFor();

    const search = page.getByRole("searchbox");
    await search.fill("Ч".repeat(300));
    await expect(article(page)).toHaveCount(0);
    await capture(page, "people-empty-" + width);
    await button(page, "Сбросить фильтры").click();
    await expect(search).toBeFocused();
    await search.fill("ТРЕНЕР");
    const coach = page.getByRole("button", {name:/Алексей/});
    await coach.press("Enter");
    await expect(article(page)).toBeFocused();
    await expect(article(page)).toContainText("Управлять профилем может владелец");
    await expect(button(page, "В архив")).toHaveCount(0);
    if (width === 320) {
      await button(page, "← К списку").click();
      await expect(coach).toBeFocused();
    }
    await search.clear();
    await page.getByRole("button", {name:/Саша/}).press("Space");
    await button(page, "В архив").press("Enter");
    await expect(page.getByRole("dialog")).toBeVisible();
    // The confirmation text and button must be legible even during the first frame.
    const motion = await page.getByRole("dialog").evaluate(node => ({
      opacity: getComputedStyle(node).opacity,
      animations: node.getAnimations().map(a => a.effect.getKeyframes().map(f => f.opacity ?? "1")),
    }));
    assert.equal(motion.opacity, "1");
    assert(motion.animations.flat().every(alpha => Number(alpha) === 1));
    if (width === 320) assert.equal(motion.animations.length, 0);
    await capture(page, "people-confirm-" + width);
    await page.keyboard.press("Escape");
    await expect(button(page, "В архив")).toBeFocused();
    await page.keyboard.press("Escape");
    await page.keyboard.press("Enter");
    await page.locator("select[name=reason]").selectOption("inactive");
    await button(rival, "В архив").click();
    const writes = [];
    page.on("request", r => {
      if (r.url().endsWith("/people/data") && r.method() === "POST") writes.push(r.postDataJSON());
    });
    await page.route("**/people/data", async route => {
      const result = await route.fetch();
      assert.equal(result.status(), 200);
      await route.abort();
    }, {times: 1});
    await button(page, "Перенести в архив").click();
    await expect(message(page)).toContainText("Ответ потерян");
    await expect(message(page)).toBeFocused();
    await expect(button(page, "В архив")).toBeDisabled();
    await button(page, "Повторить запрос").click();
    await expect(message(page)).toContainText("Запрос уже обработан");
    assert.equal(writes.length, 2);
    assert.deepEqual(writes[1], writes[0]);
    await expect(article(page)).toContainText("Игрок больше не посещает клуб");
    await capture(page, "people-archive-" + width);
    await expect(player.locator("[data-demo-code]")).toHaveCount(0);
    await expect(player.getByLabel("Тестовый игрок")).toHaveValue("guest");
    await expect(player.getByLabel("Тестовый игрок").locator("option")).toHaveCount(1);

    await button(rival, "Перенести в архив").click();
    await expect(message(rival)).toContainText("Карточка уже изменилась");
    await button(rival, "Загрузить заново").click();
    await expect(article(rival)).toContainText("В архиве");
    await player.goto(base);
    await role(player).selectOption("admin");
    await expect(player.locator("select[name=customer]")).toHaveValue("guest");
    await button(page, "Архив").click();
    await button(page, "Восстановить профиль").click();
    await button(page, "Восстановить").click();
    await expect(message(page)).toContainText("Профиль активен");
    await expect(article(page)).toContainText("Доступ восстановлен");
    await expect(player.locator("[data-club-calendar]")).toHaveCount(0);

    await role(page).selectOption("owner");
    await ready(page);
    await page.getByRole("button", {name:/Марина/}).click();
    await expect(article(page)).toContainText("должен оставаться активным");
    await coach.click();
    await button(page, "В архив").click();
    await button(page, "Перенести в архив").click();
    await expect(message(page)).toContainText("Профиль в архиве");
    await player.reload();
    await player.locator("[data-club-calendar]").waitFor();
    await expect(player.locator('select[name=coach] option[value=coach]')).toHaveCount(0);
    await button(page, "Восстановить профиль").click();
    await button(page, "Восстановить").click();
    await expect(message(page)).toContainText("Профиль активен");
    await capture(page, "people-owner-" + width);
    assert.deepEqual(errors, []);
    console.log(engine.name(), width, "directory, keyboard, stale tabs, lost response, limits, restoration and axe OK");
  } finally { await browser.close(); }
}

(async () => {
  await scenario(chromium, 320);
  await scenario(webkit, 1440);
})().catch(error => { console.error(error); process.exitCode = 1; });
