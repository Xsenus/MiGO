// Shared only by the disposable D2 browser checks. No persistent profile.
import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import { chromium } from "playwright-core";

export const button = (root, name) => root.getByRole("button", { name, exact: true });
export const press = (root, name) => button(root, name).press("Enter");

export async function focused(locator) {
  await locator.waitFor();
  await locator.page().waitForFunction(node => document.activeElement === node, await locator.elementHandle());
}

// Drop only the response after the real server commits. Fail on any second write.
export async function loseReply(page, path, action, accepted) {
  let committed = false, writes = 0;
  await page.route(path, async route => {
    if (route.request().postDataJSON().action !== action) return route.continue();
    writes++;
    if (writes === 1) {
      const response = await route.fetch({ maxRedirects: 0, maxRetries: 0 });
      committed = response.status() === 200 && accepted(await response.json());
      await response.dispose();
    }
    return route.abort();
  });
  return () => {
    assert.equal(committed, true);
    assert.equal(writes, 1);
  };
}

export async function exercise(scenario) {
  let stage = "setup";
  const step = next => { stage = next; };
  try {
    const { web, ...fixture } = JSON.parse(readFileSync(0, "utf8"));
    assert.ok(Number.isInteger(web) && web > 0 && web <= 65535);
    const origin = "http://127.0.0.1:" + web;
    const browser = await chromium.launch({ channel: "chrome" });
    const browsers = [browser], pages = [], errors = [];
    async function openPage(width, { separateBrowser = false } = {}) {
      const instance = separateBrowser ? await chromium.launch({ channel: "chrome" }) : browser;
      if (separateBrowser) browsers.push(instance);
      const context = await instance.newContext({
        viewport: { width, height: 900 }, reducedMotion: width < 400 ? "reduce" : "no-preference",
        serviceWorkers: "block",
      });
      await context.route("**/*", route => {
        if (new URL(route.request().url()).origin === origin) return route.continue();
        errors.push("external request");
        return route.abort();
      });
      const page = await context.newPage();
      pages.push(page);
      page.setDefaultTimeout(7500);
      page.on("pageerror", () => errors.push("browser exception"));
      page.on("download", () => errors.push("unexpected export"));
      return page;
    }

    async function closePage(page) {
      const index = pages.indexOf(page);
      assert.ok(index >= 0);
      assert.ok(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth));
      await page.context().close();
      pages.splice(index, 1);
    }

    async function signInOn(page, code, label, path, target) {
      step(label + " sign-in");
      await page.goto(origin + "/club/staff");
      await page.getByLabel("Личный код").fill(code);
      await press(page, "Войти");
      await button(page, "Выйти").waitFor();
      step(label + " screen");
      await page.getByRole("link", { name: label, exact: true }).click();
      await page.locator(target).waitFor();
      assert.equal(page.url(), origin + path);
      return page;
    }

    async function signIn(code, width, label, path, target) {
      return signInOn(await openPage(width), code, label, path, target);
    }

    async function signInClient(page, actor) {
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

    try {
      await scenario({ ...fixture, origin, step, signIn, signInOn, signInClient, openPage, closePage });
      step("browser checks");
      for (const page of pages)
        assert.ok(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth));
      assert.deepEqual(errors, []);
    } finally {
      await Promise.all(browsers.map(instance => instance.close()));
    }
  } catch {
    // Playwright diagnostics may include the value passed to fill(). Only log a fixed stage.
    console.error("D2 browser check failed at " + stage);
    process.exitCode = 1;
  }
}
