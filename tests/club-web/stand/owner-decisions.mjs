// Run only through scripts/check_decision_web.py. No persistent profile or network fixtures.
import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import { chromium } from "playwright-core";

let stage = "setup";
const button = (root, name) => root.getByRole("button", { name, exact: true });
const press = (root, name) => button(root, name).press("Enter");
const dialog = page => page.getByRole("dialog", { name: "Разбор расхождений" });

async function focused(locator) {
  await locator.waitFor();
  await locator.page().waitForFunction(node => document.activeElement === node, await locator.elementHandle());
}

async function check({ web, owner, finance, day, quiet, targets }) {
  assert.ok(Number.isInteger(web) && web > 0 && web <= 65535);
  const origin = "http://127.0.0.1:" + web;
  const browser = await chromium.launch({ channel: "chrome" });
  const errors = [];
  try {
    async function signIn(code, width, report, role) {
      stage = role + " sign-in";
      const context = await browser.newContext({
        viewport: { width, height: 900 }, reducedMotion: width < 400 ? "reduce" : "no-preference",
        serviceWorkers: "block",
      });
      await context.route("**/*", route => {
        if (new URL(route.request().url()).origin === origin) return route.continue();
        errors.push("external request");
        return route.abort();
      });
      const page = await context.newPage();
      page.setDefaultTimeout(7500);
      page.on("pageerror", () => errors.push("browser exception"));
      page.on("download", () => errors.push("unexpected export"));
      await page.goto(origin + "/club/staff");
      await page.getByLabel("Личный код").fill(code);
      await press(page, "Войти");
      await button(page, "Выйти").waitFor();
      stage = role + " report";
      await page.getByRole("link", { name: report, exact: true }).click();
      await page.locator('[data-club-report="' + role + '"]').waitFor();
      assert.equal(page.url(), origin + "/club/reports");
      return page;
    }

    const desk = await signIn(owner, 1440, "Загрузка кортов", "owner");
    const accounts = await signIn(finance, 390, "Сверка платежей", "finance");
    const summary = desk.locator('[data-club-report="owner-summary"]');
    const period = desk.locator("select[name=date]");
    const review = dialog(desk), row = dialog(accounts);
    const seat = "Решение по записи " + targets["14:00"];
    const another = "Решение по записи " + targets["10:00"];
    async function counts(waiting, closed) {
      const values = summary.locator('dl[aria-label="Решения за период"] dd');
      await values.filter({ hasText: waiting + " из 3" }).waitFor();
      assert.deepEqual(await values.allTextContents(), [waiting + " из 3", "0", String(closed)]);
      assert.equal(await period.inputValue(), day);
      assert.equal(await button(desk, "Скачать CSV").count(), 0);
    }

    stage = "day selection";
    await press(desk, "Сводка расхождений");
    await summary.waitFor();
    await period.selectOption(quiet);
    await summary.getByText(/нет расхождений для разбора/).waitFor();
    await period.selectOption(day);
    await counts(3, 0);

    stage = "default owner-only policy";
    await press(accounts, seat);
    await focused(row.getByText(/только владелец/));
    assert.equal(await button(row, "Закрыть расхождение").count(), 0);
    await accounts.keyboard.press("Escape");
    await focused(button(accounts, seat));

    stage = "owner inspection";
    await press(desk, "Разбор расхождений");
    const grant = review.getByRole("checkbox");
    await grant.waitFor();
    assert.equal(await grant.isChecked(), false);
    assert.equal(await review.locator("[name=gameDate]").inputValue(), day);
    await review.locator("[name=bookingNumber]").fill(targets["11:00"]);
    await review.locator("[name=gameStart]").selectOption("11:00");
    await press(review, "Проверить запись");
    await focused(review.getByText("Расхождение открыто"));
    await review.locator("[name=resolution]").selectOption("reconciled");

    // Forward exactly one real write. Drop only the response after the server
    // reports a committed decision. No stub may manufacture a success.
    stage = "response loss after commit";
    let committed = false, writes = 0;
    await desk.route("**/club/reports/dispute", async route => {
      if (route.request().postDataJSON().action !== "close") return route.continue();
      writes++;
      if (writes === 1) {
        const response = await route.fetch({ maxRedirects: 0, maxRetries: 0 });
        committed = response.status() === 200 && (await response.json()).closed === true;
        await response.dispose();
      }
      return route.abort();
    });
    await press(review, "Закрыть расхождение");
    await focused(review.getByText(/Не удалось подтвердить сохранение/));
    assert.equal(committed, true);
    assert.equal(await button(review, "Закрыть расхождение").count(), 0);
    stage = "read back committed decision";
    await press(review, "Проверить ещё раз");
    await focused(review.getByText("Расхождение закрыто"));
    await review.getByText("Данные сверены").waitFor();
    await press(review, "История решений");
    await focused(review.getByText("История решений по записи " + targets["11:00"]));
    assert.equal(await review.getByText("Данные сверены").count(), 1);
    await desk.keyboard.press("Escape");
    await counts(2, 1);
    await focused(button(desk, "Обновить"));

    stage = "grant and close Open Play seat";
    await press(desk, "Разбор расхождений");
    await grant.check();
    await press(review, "Разрешить доступ");
    await focused(review.getByText("Финансисты теперь могут закрывать расхождения."));
    await press(accounts, seat);
    await focused(row.getByText("Расхождение открыто"));
    await row.locator("[name=resolution]").selectOption("duplicate");
    await press(row, "Закрыть расхождение");
    await focused(row.getByText("Расхождение закрыто"));
    await row.getByText("Дубль подтверждён").waitFor();
    await accounts.keyboard.press("Escape");
    await focused(button(accounts, seat));

    stage = "revoke while a different booking is open";
    await press(accounts, another);
    await focused(row.getByText("Расхождение открыто"));
    await row.locator("[name=resolution]").selectOption("reconciled");
    await grant.uncheck();
    await press(review, "Отозвать доступ");
    await focused(review.getByText("Доступ оставлен только владельцу."));
    const [denial] = await Promise.all([
      accounts.waitForResponse(response => response.url() === origin + "/club/reports/dispute"
        && response.request().postDataJSON().action === "close"),
      press(row, "Закрыть расхождение"),
    ]);
    assert.equal(denial.status(), 403);
    await focused(row.getByText(/Доступ изменился/));
    assert.equal(await button(row, "Закрыть расхождение").count(), 0);
    await accounts.keyboard.press("Escape");
    await focused(button(accounts, another));

    stage = "final owner totals";
    await desk.keyboard.press("Escape");
    await focused(button(desk, "Разбор расхождений"));
    await press(desk, "Обновить");
    await counts(1, 2);
    assert.equal(writes, 1);
    for (const page of [desk, accounts])
      assert.ok(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth));
    assert.deepEqual(errors, []);
    console.log("D2 browser: owner day totals 3/3 -> 2/3 -> 1/3, real commit read back, revoked write refused.");
  } finally {
    await browser.close();
  }
}

try {
  await check(JSON.parse(readFileSync(0, "utf8")));
} catch {
  // Playwright diagnostics may include the value passed to fill(). Keep logs public-safe.
  console.error("D2 browser decision check failed at " + stage);
  process.exitCode = 1;
}
