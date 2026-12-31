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
const api = createServer((req, res) => {
  if (req.url !== "/_proof/history" || req.method !== "POST" || req.headers["x-migo-proof"] !== proofs[0])
    return res.writeHead(404).end();
  let body = "";
  req.on("data", chunk => { body += chunk; });
  req.on("end", () => {
    requests.push(body);
    if (requests.length === 11) return res.writeHead(503).end();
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
    assert.deepEqual(requests.slice(10), Array(2).fill(JSON.stringify([booking])));
    assert.equal(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth), true);
    assert.deepEqual(errors, []);
  } finally {
    await browser.close();
  }
}

await new Promise((ok, fail) => api.once("error", fail).listen(0, "127.0.0.1", ok));
try {
  await withReceiptStand(api.address().port, proofs, keyboard);
  console.log("D5 keyboard passed", name, "10 refinements and one read retry");
} finally {
  api.closeAllConnections();
  api.close();
}
