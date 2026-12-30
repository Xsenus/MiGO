// Run only on a fresh disposable LocalClub. One future day per browser/role.
// The API writes real synthetic receipts. Only the first successful HTTP reply is altered.
const { expect } = require("@playwright/test");
const { AxeBuilder } = require("@axe-core/playwright");
const { launch } = require("./calendar-browser.cjs");
const assert = require("node:assert/strict");
const path = require("node:path");

const port = process.env.CLUB_TEST_PORT;
assert.match(port, /^[1-9]\d{0,4}$/);
const base = "http://127.0.0.1:" + port + "/club";
const button = (p, name) => p.getByRole("button", { name, exact: true });
const cost = p => p.locator('dl[aria-label="Стоимость занятия"]');

async function scenario(engine, width, index, admin) {
  const browser = await launch(engine);
  try {
    const context = await browser.newContext({
      locale: "ru-RU", viewport: { width, height: 900 }, reducedMotion: width === 320 ? "reduce" : "no-preference",
    });
    context.setDefaultTimeout(7500);
    const p = await context.newPage(), owner = await context.newPage();
    const errors = [], writes = [], reads = [];
    let stored;
    for (const page of [p, owner]) page.on("pageerror", e => errors.push(e.message));
    await p.route(base + "/gateway", async route => {
      const body = route.request().postDataJSON();
      if (body.lookup) reads.push(body.lookup);
      if (body.command) writes.push(body.command);
      if (body.command?.action === "book" && writes.length === 2) {
        const response = await route.fetch();
        assert.equal(response.status(), 200);
        const accepted = await response.json();
        stored = accepted.result;
        assert.deepEqual(accepted.receiptPrice, { currency: "RUB", court: 140000, coach: 60000, total: 200000 });
        // The total and appointment are unchanged, but these were NOT the accepted components.
        return route.fulfill({ response, json: { ...accepted,
          receiptPrice: { ...accepted.receiptPrice, court: 120000, coach: 80000 } } });
      }
      if (!body.command && !body.lookup && index === 3) {
        const response = await route.fetch();
        const json = await response.json();
        json.calendar.coachName = "Константин Александрович Александровский-Константинопольский";
        return route.fulfill({ response, json });
      }
      await route.continue();
    });

    async function capture(label, area) {
      await expect(area).toBeVisible();
      await expect(p).toHaveURL(base);
      assert(await area.evaluate(el => el.scrollWidth <= el.clientWidth && document.documentElement.scrollWidth <= innerWidth),
        label + " overflow");
      if (process.env.CLUB_SCREENSHOTS) await p.screenshot({
        path: path.join(process.env.CLUB_SCREENSHOTS, "receipt-" + width + "-" + label + ".png"),
      });
      const { violations } = await new AxeBuilder({ page: p }).analyze();
      assert.deepEqual(violations.map(v => [v.id, v.nodes.map(n => n.target)]), [], label);
    }

    await p.goto(base);
    if (admin) {
      await p.locator("select[name=role]").selectOption("admin");
      await p.locator("select[name=customer]").selectOption("guest");
    }
    await expect(p.locator("[data-club-calendar]")).toHaveCount(1);
    const date = p.locator("input[name=date]").nth(index);
    await date.check();
    const iso = await date.inputValue();
    await p.locator("select[name=coach]").selectOption("coach");
    const slot = p.locator('input[name=slot][value="12:00-2"]');
    await slot.press("Space");
    const dialog = p.getByRole("dialog");
    await button(p, "К проверке").press("Enter");
    await expect(cost(dialog)).toContainText(/Аренда корта\s*1\s?200\s?₽/);
    await expect(cost(dialog)).toContainText(/Тренер\s*800\s?₽/);
    await expect(cost(dialog)).toContainText(/Итого\s*2\s?000\s?₽/);
    if (index === 3) await expect(dialog).toContainText("Константинопольский");
    if (width === 320) await expect(dialog).toHaveCSS("animation-name", "none");
    await capture("before-submit", dialog);

    await owner.goto(base + "/tariffs");
    await owner.locator("[data-rates-ready]").waitFor();
    await owner.locator("[name=court]").selectOption("2");
    await owner.locator("[name=from]").fill(iso);
    await owner.locator("[name=amount]").fill("1400");
    await owner.locator("[name=coach]").fill("600");
    await button(owner, "Добавить тариф").click();
    await expect(owner.getByRole("status")).toContainText("Тариф добавлен");

    const submit = () => button(dialog, "Забронировать корт").press("Enter");
    const response = p.waitForResponse(base + "/gateway");
    await submit();
    const stale = await response;
    assert.equal(stale.status(), 409);
    assert.equal((await stale.json()).error, "stale");
    const warning = p.getByRole("status").filter({ hasText: "Изменились цена корта и доплата за тренера." });
    await expect(warning).toBeFocused();
    await expect(warning).toContainText("Бронь не создана.");
    await expect(warning).toContainText(/Корт · было 1\s?200\s?₽, теперь 1\s?400\s?₽/);
    await expect(warning).toContainText(/Тренер · было 800\s?₽, теперь 600\s?₽/);
    await expect(warning).toContainText(/Итого без изменений · 2\s?000\s?₽/);
    await expect(date).toBeChecked();
    await expect(slot).toBeChecked();
    if (admin) await expect(p.locator("select[name=customer]")).toHaveValue("guest");
    await capture("changed", warning);

    const review = button(warning, "Проверить новые условия");
    await review.press("Enter");
    await p.emulateMedia({ reducedMotion: "reduce" });
    await expect(dialog).toHaveCSS("animation-name", "none");
    await p.keyboard.press("Escape");
    await expect(review).toBeFocused();
    assert.equal(writes.length, 1);
    await review.press("Enter");
    await expect(cost(dialog)).toContainText(/Тренер\s*600\s?₽/);
    await submit();
    const check = button(p, "Проверить результат");
    await expect(check).toBeVisible();
    await expect(p.getByText(/Бронь подтверждена · №/)).toHaveCount(0);
    assert.notEqual(writes[0].key, writes[1].key);
    assert.equal(writes[0].price, writes[1].price);
    assert.equal(writes[0].expectedCourtPrice, 120000);
    assert.equal(writes[1].expectedCourtPrice, 140000);
    await check.press("Enter");
    const success = p.getByRole("status").filter({ hasText: "Бронь подтверждена · №" });
    await expect(success).toBeFocused();
    await expect(success).toContainText(stored.number);
    await expect(cost(success)).toContainText(/Аренда корта\s*1\s?400\s?₽/);
    await expect(cost(success)).toContainText(/Тренер\s*600\s?₽/);
    await capture("confirmed", success);
    await expect(p.getByRole("article").filter({ hasText: stored.number })).toHaveCount(1);
    assert.deepEqual(reads, [writes[1]]);
    assert.equal(writes.length, 2);
    assert.deepEqual(errors, []);
    console.log(engine, width, admin ? "admin" : "player", "equal total conflict, review, lookup, single receipt and axe OK");
  } finally { await browser.close(); }
}

(async () => {
  await scenario("chrome", 320, 1, false);
  await scenario("chrome", 1440, 2, true);
  await scenario("chrome", 390, 3, false);
  await scenario("webkit", 768, 4, false);
  await scenario("firefox", 820, 5, true);
})().catch(err => { console.error(err); process.exitCode = 1; });
