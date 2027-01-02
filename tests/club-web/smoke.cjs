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
    // At 20:00 club time it is already tomorrow in this browser.
    const context = await browser.newContext({ viewport, locale: "ru-RU", reducedMotion: "reduce",
      timezoneId: "Asia/Anadyr" });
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
      await choose(page, "20:00-1");
    }
    await player.reload();
    await ready(player);
    await expect(player.locator('input[name=slot]:checked')).toHaveValue("20:00-1");
    const clubDay = await player.locator('input[name=date]:checked').inputValue();
    const label = new Intl.DateTimeFormat("ru-RU", { day: "numeric", month: "long", timeZone: "UTC" })
      .format(new Date(clubDay));
    await button(player, "К проверке").focus();
    await player.keyboard.press("Enter");
    await capture(player, name + "-dialog");
    await player.keyboard.press("Escape");
    await expect(player.getByRole("dialog")).toHaveCount(0);
    await expect(button(player, "К проверке")).toBeFocused();
    await button(player, "К проверке").click();
    // Drop a real success after commit. Reload must check the receipt without a second write.
    const calls = [];
    player.on("request", req => {
      if (req.url() === url + "/gateway" && req.method() === "POST") calls.push(req.postDataJSON());
    });
    await player.route("**/club/gateway", async route => {
      const result = await route.fetch();
      assert.equal(result.status(), 200);
      await route.abort("failed");
    }, { times: 1 });
    await button(player, "Забронировать корт").click();
    await button(player, "Проверить результат").waitFor();
    await expect(button(player, "Повторить запрос")).toHaveCount(0);
    await expect(player.getByRole("status").filter({ hasText: "Ответ не получен" })).toBeFocused();
    await capture(player, name + "-unknown");
    // The write committed. Neither temporary denial nor an unbound bad request is proof of no booking.
    for (const [status,error] of [[403,"denied"],[400,"invalid"]]) {
      await player.route("**/club/gateway", route => route.fulfill({ status, json:{error} }), { times:1 });
      await button(player, "Проверить результат").click();
      await expect(player.getByRole("status").filter({hasText:status===403?/Доступ ограничен/:/Статус запроса/})).toBeFocused();
      await expect(player.locator("[data-club-calendar]")).toHaveCount(0);
      await expect(button(player,"Повторить запрос")).toHaveCount(0);
      await expect(player.locator("article")).toHaveCount(0);
      await expect(player.getByRole("status")).not.toContainText("20:00");
    }
    await player.reload();
    await ready(player);
    await expect(player.getByRole("status").filter({hasText:/Бронь подтверждена · № MG-\d+/})).toBeVisible();
    assert.equal(calls[0].requirePublic, true);
    const read = { actor: "player", requirePublic: true, run: calls[0].run, lookup: calls[0].command };
    // On reload discover the current profile before opening either pending slot.
    assert.deepEqual(calls.slice(1), [read, read, { actor: "player" }, read]);
    await expect(player.locator("article").filter({ hasText: "Подтверждена" })).toHaveCount(1);
    await expect(player.locator("article").filter({ hasText: "Подтверждена" })).toContainText(label);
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
    await choose(rival, "20:00-2");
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
    // Drop the outgoing command before it reaches the server. An explicit replay is now necessary.
    await player.route("**/club/gateway", route => route.abort("failed"), { times: 1 });
    await button(player, "Подтвердить тестовую оплату").click();
    await button(player, "Проверить результат").click();
    await button(player, "Повторить запрос").waitFor();
    await expect(row).toContainText("Без оплаты");
    await capture(player, name + "-missing");
    await button(player, "Повторить запрос").click();
    await expect(row).toContainText("Оплачено");
    const [original, lookup, retry] = calls.slice(-3);
    assert.equal(original.requirePublic, true);
    assert.deepEqual(lookup, { actor: "player", requirePublic: true, run: original.run, lookup: original.command });
    assert.deepEqual(retry, original);
    await button(row, "Отменить").click();
    await button(player, "Отменить бронь").click();
    await expect(row).toContainText("Запрошен полный возврат");
    await expect(row).not.toContainText("возврат подтверждён");
    await capture(player, name + "-pending-refund");
    await context.setOffline(true);
    await expect(player.getByText(/Нет сети/)).toBeVisible();
    await context.setOffline(false);
    await expect.poll(async () => {
      await button(player, "Обновить").click();
      await expect(button(player,"Обновить")).toBeEnabled();
      return row.textContent();
    }, { timeout:10000, intervals:[350,650,1000] }).toContain("Полный возврат подтверждён");
    await expect(player.locator('input[name=slot][value="20:00-2"]')).toHaveCount(1);
    await capture(player, name + "-refund");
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
    const time = accounting.locator("tr").filter({ hasText: ref }).locator("time");
    await expect(time).toHaveAttribute("datetime", clubDay + "T20:00");
    await expect(time).toContainText(label);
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
