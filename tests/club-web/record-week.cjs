// Synthetic calendar of a local role demo. Intercept every read and reject writes.
const assert = require("node:assert/strict");
const path = require("node:path");
const { expect } = require("@playwright/test");
const { AxeBuilder } = require("@axe-core/playwright");
const { launch, selectedBrowser } = require("./calendar-browser.cjs");
const port = process.env.CLUB_TEST_PORT;
assert.match(port, /^[1-9]\d{0,4}$/);
const base = "http://127.0.0.1:" + port + "/club";
const days = ["2026-12-29", "2026-12-30", "2026-12-31", "2027-01-01", "2027-01-02", "2027-01-03", "2027-01-04"];

function record(id, date, start, court, coachId, status = "confirmed") {
  return { id: "00000000-0000-4000-8000-00000000000" + id, number: "MG-000" + id,
    date: days[date], start, court, coach: !!coachId, coachId, status, price: 120000,
    player: "Саша", version: 1, game: false, canChange: false, canAttend: false, payment: "unpaid", fullRefund: false };
}

async function check(browser, width) {
  const context = await browser.newContext({ locale: "ru-RU", viewport: { width, height: 980 },
    timezoneId: width < 500 ? "Pacific/Kiritimati" : "America/Los_Angeles", reducedMotion: "reduce" });
  try {
    const page = await context.newPage();
    const requests = [], errors = [];
    const bookings = [
      record(1, 0, "09:00", 1, 5), record(2, 3, "14:00", 1, 5), record(3, 3, "10:00", 2, 6),
      record(4, 3, "10:00", 1, 5), record(5, 4, "09:00", 1, 5, "cancelled"),
      record(6, 5, "16:00", 2, null, "maintenance"), record(7, 6, "11:00", 1, 6),
    ];
    page.on("pageerror", error => errors.push(error.message));
    await page.route(base + "/gateway", route => {
      const request = route.request().postDataJSON();
      requests.push(request);
      if (request.command || request.lookup) return route.abort();
      return route.fulfill({ json: { key: null, run: "00000000-0000-4000-8000-000000000000", result: null,
        lookup: false, calendar: { days, zone: "Asia/Novosibirsk", coachName: "Тренер", providers: [],
          coaches: [5, 6].map(id => ({ id, enabled: true, name: "Тренер " + id, hours: Array(7).fill([9, 18]).flat() })),
          bookings: request.actor === "admin" ? bookings : [],
          slots: days.flatMap(date => [1, 2].map(court => ({ date, start: "15:00", court, available: true,
            elapsed: false, withCoach: true, availableCoaches: [5, 6], price: 120000, coachedPrice: 180000 }))),
        } } });
    });
    await page.goto(base);
    const role = page.getByLabel("Сменить роль");
    const region = page.getByRole("region", { name: "Записи на день" });
    const week = region.locator("[data-record-week]");
    const toggle = week.locator("summary");
    const dates = page.locator("input[name=date]");
    const rows = week.getByRole("listitem");
    const selected = page.locator('input[name=slot][value="15:00-2"]');
    const filter = name => region.locator("select[name=record-" + name + "]");
    const links = week.getByRole("link");
    await expect(page.locator("[data-record-week]")).toHaveCount(0);
    await role.selectOption("admin");
    await selected.press("Space");
    await expect(selected).toBeChecked();
    await expect(region.getByRole("status")).toContainText("Найдено 1 из 1");
    await expect(toggle).toHaveText("Записи за неделю · 7");
    await toggle.press("Enter");
    await expect(rows).toHaveCount(7);
    for (const [i, date] of days.entries()) await expect(rows.nth(i).locator("time")).toHaveAttribute("datetime", date);
    await expect(rows.nth(3)).toContainText("1 января");
    await expect(rows.nth(3)).toContainText("Записей · 3");
    await expect(rows.nth(3).getByRole("link")).toHaveAttribute("href", "#booking-" + bookings[3].id);
    await expect(rows.nth(1)).toContainText("Нет записей");
    await expect(rows.nth(1).getByRole("link")).toHaveCount(0);
    await filter("status").selectOption("maintenance");
    await expect(links).toHaveCount(1);
    await expect(links).toHaveAttribute("href", "#booking-" + bookings[5].id);
    await filter("coach").selectOption("5");
    await expect(links).toHaveCount(0);
    await expect(week).toContainText("За неделю нет записей по этим условиям.");
    await filter("status").selectOption("cancelled");
    await expect(links).toHaveAttribute("href", "#booking-" + bookings[4].id);
    await filter("status").selectOption("confirmed");
    await filter("court").selectOption("1");
    await expect(toggle).toHaveText("Записи за неделю · 3");
    await expect(rows.nth(3)).toContainText("Записей · 2");
    await expect(links).toHaveCount(2);
    await expect(week).toContainText("При переходе на другой день понадобится заново выбрать время.");
    await expect(dates.first()).toBeChecked();
    await expect(selected).toBeChecked();
    await page.evaluate(() => document.fonts.ready);
    assert(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth));
    assert(await links.evaluateAll(list => list.every(a => a.offsetWidth >= 44 && a.offsetHeight >= 44)));
    await region.evaluate(node => node.scrollIntoView({ block: "start" }));
    if (process.env.CLUB_SCREENSHOTS)
      await page.screenshot({ path: path.join(process.env.CLUB_SCREENSHOTS, "record-week-" + width + ".png") });
    const { violations } = await new AxeBuilder({ page }).analyze();
    assert.deepEqual(violations.map(v => [v.id, v.nodes.map(n => n.target)]), []);
    if (width === 320) {
      const enlarged = await page.addStyleTag({ content: "html {font-size:200% !important}" });
      assert(await week.evaluate(panel => panel.scrollWidth <= panel.clientWidth && document.documentElement.scrollWidth <= innerWidth));
      await enlarged.evaluate(node => node.remove());
    }
    await toggle.focus();
    await page.keyboard.press("Tab");
    await expect(links.first()).toBeFocused();
    await page.keyboard.press("Enter");
    await expect(region.getByRole("article")).toBeFocused();
    await expect(selected).toBeChecked();
    await links.last().press("Enter");
    await expect(region.getByRole("article").filter({ hasText: "MG-0004" })).toBeFocused();
    await expect(dates.nth(3)).toBeChecked();
    await expect(selected).not.toBeChecked();
    await expect(filter("court")).toHaveValue("1");
    await expect(filter("status")).toHaveValue("confirmed");
    await expect(filter("coach")).toHaveValue("5");
    await expect(region.getByRole("status")).toContainText("Найдено 2 из 3");
    assert.deepEqual(requests, [{ actor: "player" }, { actor: "admin" }]);
    // A failed read leaves the last known list intact. A new answer replaces it in the same panel.
    const { promise, resolve } = Promise.withResolvers();
    await page.route(base + "/gateway", async route => {
      await promise;
      await route.fulfill({ status: 503 });
    }, { times: 1 });
    await page.getByRole("button", { name: "Обновить", exact: true }).press("Enter");
    try {
      await expect(week).toContainText("Переход к записям временно недоступен.");
      await expect(links).toHaveCount(0);
      await expect(rows.nth(3)).toContainText("10:00 · Корт 1");
    } finally {
      resolve();
    }
    await expect(page.getByText(/Не удалось обновить расписание/)).toBeVisible();
    await expect(links).toHaveCount(2);
    bookings[3].status = "cancelled";
    await page.getByRole("button", { name: "Обновить расписание", exact: true }).press("Enter");
    await expect(toggle).toHaveText("Записи за неделю · 2");
    await expect(links.last()).toHaveAttribute("href", "#booking-" + bookings[1].id);
    await region.getByRole("button", { name: "Сбросить фильтры" }).press("Enter");
    await expect(filter("court")).toBeFocused();
    await expect(toggle).toHaveText("Записи за неделю · 7");
    await role.selectOption("coach");
    await expect(page.getByRole("heading", { name: "Тренировки", exact: true })).toBeVisible();
    await expect(page.locator("[data-record-week]")).toHaveCount(0);
    assert.deepEqual(errors, []);
    assert.deepEqual(requests, [{ actor: "player" }, { actor: "admin" }, { actor: "admin" }, { actor: "coach" }]);
    console.log("Record week", width, "OK");
  } finally {
    await context.close();
  }
}

(async () => {
  const chosen = selectedBrowser();
  for (const engine of chosen ? [chosen] : ["chrome", "webkit"]) {
    const browser = await launch(engine);
    try {
      for (const width of [1440, 820, 390, 320]) await check(browser, width);
    } finally {
      await browser.close();
    }
  }
})().catch(error => { console.error(error); process.exitCode = 1; });
