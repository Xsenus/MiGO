// Standalone keyboard regression after npm run build in src/web. No database or real user.
import assert from "node:assert/strict";
import { randomBytes } from "node:crypto";
import { createServer } from "node:http";
import { chromium, firefox, webkit } from "playwright-core";
import { withReceiptStand } from "../../../src/web/tests/receipt-host.mjs";
import { button, focused, press } from "./club.mjs";

const engines = { chrome: chromium, firefox, webkit };
const name = process.argv[2] ?? "chrome";
assert.ok(Object.hasOwn(engines, name));
const proofs = Array.from({ length: 3 }, () => randomBytes(32).toString("hex"));
const booking = "41000000-0000-0000-0000-000000000001";
const start = "2044-01-15T09:05:00.000000+01:00";
const requests = [];
const sites = [
  { key: "bb000000-0000-0000-0000-000000000001", name: "Берлин", zone: "Europe/Berlin", courts: 1 },
  { key: "bb000000-0000-0000-0000-000000000002", name: "Новосибирск", zone: "Asia/Novosibirsk", courts: 1 },
];
const api = createServer((req, res) => {
  if (req.url !== "/_proof/history" || req.method !== "POST" || req.headers["x-migo-proof"] !== proofs[0])
    return res.writeHead(404).end();
  let body = "";
  req.on("data", chunk => { body += chunk; });
  req.on("end", () => {
    if (body === "[]" && !req.headers["x-migo-site"])
      return res.writeHead(200, { "Content-Type": "application/json" }).end(JSON.stringify({ sites }));
    if (req.headers["x-migo-site"] !== sites[requests.length < 12 ? 0 : 1].key)
      return res.writeHead(400).end();
    requests.push(body);
    if (requests.length === 11) return res.writeHead(503).end();
    // Leave the last request pending until the browser changes the venue.
    if (requests.length === 14) return;
    const receipt = requests.length === 12 ? { booking, start, end: "2044-01-15T09:50:00.000000+01:00",
      court: 1, withCoach: true, zone: "Europe/Berlin", currency: "XXX", minorUnits: "1100" } : null;
    res.writeHead(200, { "Content-Type": "application/json" }).end(JSON.stringify({ receipt }));
  });
});

async function keyboard({ origin, url, cookie }) {
  const browser = await engines[name].launch(name === "chrome" ? { channel: "chrome" } : {});
  try {
    const context = await browser.newContext({ viewport: { width: 320, height: 820 }, reducedMotion: "reduce" });
    const [key, value] = cookie(0).split("=");
    await context.addCookies([{ name: key, value, url: origin, httpOnly: true, sameSite: "Strict" }]);
    const page = await context.newPage();
    page.setDefaultTimeout(6000);
    const errors = [];
    page.on("pageerror", () => errors.push("Page error"));
    await page.goto(url);
    assert.equal(page.url(), url);
    await page.getByRole("heading", { name: "Мои квитанции", exact: true }).waitFor();
    const day = page.locator("input[name=date]");
    const number = page.locator("input[name=booking]");
    const select = page.locator("select[name=site]");
    const court = page.locator("select[name=court]");
    assert.equal(await day.count(), 0);
    await select.selectOption(sites[0].key);
    assert.equal(await court.inputValue(), "");
    await page.getByLabel("Корт · Берлин").selectOption("1");
    await day.fill("2044-01-15");
    await page.locator("input[name=time]").fill("09:05");
    await page.locator("select[name=offset]").selectOption("+01:00");

    for (let n = 0; n < 10; n++) {
      if (n > 0) {
        await press(page, "По времени");
        await focused(day);
      }
      await press(page, "Найти квитанцию");
      await focused(page.locator("h3").filter({ hasText: "однозначно" }));
      await page.keyboard.press("Tab");
      await focused(button(page, "Уточнить по номеру"));
      await page.keyboard.press("Enter");
      await focused(number);
      assert.equal(requests[n], JSON.stringify([1, start]));
    }
    await number.fill(booking);
    await number.press("Enter");
    await focused(button(page, "Повторить поиск"));
    assert.equal(await number.inputValue(), booking);
    await page.keyboard.press("Enter");
    await focused(page.getByRole("heading", { name: "Квитанция при оформлении" }));
    await page.getByText("1100 уч. ед.").waitFor();
    await page.getByText("Берлин · Корт 1 · с тренером").waitFor();
    assert.deepEqual(requests.slice(10), Array(2).fill(JSON.stringify([booking])));
    await select.focus();
    await select.selectOption(sites[1].key);
    await focused(select);
    await page.getByText(/Asia\/Novosibirsk/).waitFor();
    assert.equal(await court.inputValue(), "");
    assert.equal(await day.inputValue(), "");
    assert.equal(await number.inputValue(), "");
    assert.equal(await page.locator("input[name=time]").inputValue(), "");
    assert.equal(await page.locator("select[name=offset]").inputValue(), "+07:00");
    assert.equal(await page.locator("dd").count(), 0);
    await page.getByLabel("Корт · Новосибирск").selectOption("1");
    await day.fill("2044-01-15");
    await page.locator("input[name=time]").fill("09:05");
    await press(page, "Найти квитанцию");
    await focused(page.locator("h3").filter({ hasText: "однозначно" }));
    assert.equal(requests[12], JSON.stringify([1, start.replace("+01", "+07")]));
    assert.equal(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth), true);

    const readUrl = url + "/read";
    const [pending] = await Promise.all([
      page.waitForRequest(readUrl),
      press(page, "Найти квитанцию"),
    ]);
    await focused(page.locator("h3").filter({ hasText: "Ищем" }));
    await select.focus();
    await Promise.all([
      page.waitForEvent("requestfailed", request => request === pending),
      select.selectOption(sites[0].key),
    ]);
    await focused(select);
    assert.equal(await day.inputValue(), "");
    assert.equal(await page.locator("select[name=offset]").inputValue(), "");
    assert.equal(await court.inputValue(), "");
    assert.equal(await page.locator("#feedback, dd").count(), 0);
    assert.deepEqual(errors, []);
  } finally {
    await browser.close();
  }
}

await new Promise((ok, fail) => api.once("error", fail).listen(0, "127.0.0.1", ok));
try {
  await withReceiptStand(api.address().port, proofs, keyboard);
  console.log("D5 keyboard passed", name, "10 refinements, retry, switch and cancellation");
} catch (error) {
  // The programmatic Next host can intercept an uncaught top-level rejection.
  // Keep the failure visible to the caller without logging the page or bindings.
  process.exitCode = 1;
  console.error("D5 keyboard failed", name, "after", requests.length, "requests",
    error instanceof Error ? error.name : "unknown");
} finally {
  api.closeAllConnections();
  api.close();
}
