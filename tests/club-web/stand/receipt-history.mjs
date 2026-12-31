// Standalone keyboard regression after npm run build in src/web. No database or real user.
import assert from "node:assert/strict";
import { randomBytes } from "node:crypto";
import { createServer } from "node:http";
import { chromium, firefox, webkit } from "playwright-core";
import { withReceiptStand } from "../../../src/web/tests/receipt-host.mjs";
import { button, focused, press } from "./club.mjs";
import { paintedFocus } from "./painted-focus.mjs";

const engines = { chrome: chromium, firefox, webkit };
const name = process.argv[2] ?? "chrome";
assert.ok(Object.hasOwn(engines, name));
const key = randomBytes(32).toString("hex");
const code = randomBytes(12).toString("hex");
let device, view;
let revokeOnList = false;
const booking = "41000000-0000-0000-0000-000000000001";
const start = "2044-01-15T09:05:00.000000+01:00";
const requests = [];
const clockReads = [];
const remapReads = [];
let remapping = false;
const fold = "2044-10-30T02:30:00.000000";
const sites = [
  { key: "bb000000-0000-0000-0000-000000000001", context: "cc000000-0000-0000-0000-000000000001",
    name: "Берлин", zone: "Europe/Berlin", courts: 2 },
  { key: "bb000000-0000-0000-0000-000000000002", context: "cc000000-0000-0000-0000-000000000002",
    name: "Новосибирск", zone: "Asia/Novosibirsk", courts: 1 },
];
const api = createServer((req, res) => {
  if (req.method !== "POST" || req.headers["x-club-key"] !== key || req.headers.cookie)
    return res.writeHead(404).end();
  let body = "";
  req.on("data", chunk => { body += chunk; });
  req.on("end", () => {
    const reply = (data, status = 200) =>
      res.writeHead(status, { "Content-Type": "application/json" }).end(JSON.stringify(data));
    if (req.url === "/local/club/staff") {
      const cmd = JSON.parse(body);
      if (cmd.action === "login" && cmd.code === code) {
        device = randomBytes(16).toString("hex");
        view = randomBytes(16).toString("hex");
        res.setHeader("X-Club-Staff", device);
      } else if (!device || req.headers["x-club-staff"] !== device) return reply({ error: "denied" }, 403);
      else if (cmd.action === "logout" && req.headers["x-club-view"] === view) {
        device = undefined;
        res.setHeader("X-Club-Staff", "clear");
        return reply({ signedIn: false });
      } else if (cmd.action !== "current") return reply({ error: "denied" }, 403);
      return reply({ signedIn: true, name: "Администратор площадок", actor: "admin", view });
    }
    if (!device || req.url !== "/local/club/staff/receipts" ||
        req.headers["x-club-staff"] !== device || req.headers["x-club-view"] !== view)
      return reply({}, 403);
    if (body === "[]" && !req.headers["x-migo-site"]) {
      if (revokeOnList) {
        device = undefined;
        revokeOnList = false;
        return reply({}, 403);
      }
      return reply({ sites });
    }
    if (remapping) {
      remapReads.push([req.headers["x-migo-site"], JSON.parse(body)]);
      if (remapReads.length === 1 || remapReads.length === 3) {
        sites[0] = { ...sites[0], key: remapReads.length === 1 ? nextKey : lastKey };
        return reply({ receipt: null });
      }
      return reply({ receipt: {
        booking, start: fold + "+01:00", end: fold.replace("02:30:", "02:45:") + "+01:00",
        court: 2, withCoach: true, zone: "Europe/Berlin", currency: "XXX", minorUnits: "1100",
      } });
    }
    if (req.headers["x-migo-site"] !== sites[requests.length < 12 ? 0 : 1].key)
      return res.writeHead(400).end();
    const query = JSON.parse(body);
    if (query[1]?.startsWith(fold)) {
      clockReads.push(query);
      return reply({ receipt: {
        booking: query[1].endsWith("+02:00") ? booking : "41000000-0000-0000-0000-000000000002",
        start: query[1], end: query[1].replace("02:30:", "02:45:"),
        court: 1, withCoach: false, zone: "Europe/Berlin", currency: "XXX", minorUnits: "1100",
      } });
    }
    requests.push(body);
    if (requests.length === 11) return res.writeHead(503).end();
    // Leave the last request pending until the browser changes the venue.
    if (requests.length === 14) return;
    const receipt = requests.length === 12 ? { booking, start, end: "2044-01-15T09:50:00.000000+01:00",
      court: 1, withCoach: true, zone: "Europe/Berlin", currency: "XXX", minorUnits: "1100" } : null;
    res.writeHead(200, { "Content-Type": "application/json" }).end(JSON.stringify({ receipt }));
  });
});

const nextKey = "bb000000-0000-0000-0000-000000000003";
const lastKey = "bb000000-0000-0000-0000-000000000004";

async function visibleFocus(target) {
  await focused(target);
  await paintedFocus(target);
}

async function remap(page, day, court, number) {
  const original = sites[0].key;
  const time = page.locator("input[name=time]");
  const second = page.getByRole("radio", { name: "Второе 02:30 (UTC+01:00)" });
  const changed = page.getByRole("heading", { name: /Список кортов изменился/ });
  const current = page.getByText("Берлин · сейчас корт №2 · с тренером");
  remapping = true;
  await day.fill("2044-10-30");
  await time.fill("02:30");
  await second.press("Space");
  await press(page, "Найти квитанцию");
  await visibleFocus(changed);
  assert.equal(await court.inputValue(), "");
  assert.equal(await day.inputValue(), "2044-10-30");
  assert.equal(await time.inputValue(), "02:30");
  assert.equal(await second.isChecked(), true);
  assert.deepEqual(remapReads, [[original, [1, fold + "+01:00"]]]);
  await page.keyboard.press("Tab");
  await focused(button(page, "Выбрать корт"));
  await page.keyboard.press("Enter");
  await focused(court);
  await court.selectOption("2");
  await press(page, "Найти квитанцию");
  await current.waitFor();
  await visibleFocus(page.locator("#feedback"));
  await press(page, "По номеру");
  await number.fill(booking);
  // At 320 x 820 the number is visible while the two-line result crosses the fold.
  await page.evaluate(() => window.scrollTo(0, 0));
  await number.press("Enter");
  await visibleFocus(changed);
  assert.equal(await page.locator("dd").count(), 0);
  assert.equal(await number.inputValue(), booking);
  assert.equal(remapReads.length, 3);
  await page.keyboard.press("Tab");
  await focused(button(page, "Повторить поиск по номеру"));
  await page.keyboard.press("Enter");
  await current.waitFor();
  await visibleFocus(page.locator("#feedback"));
  assert.deepEqual(remapReads.slice(1), [
    [nextKey, [2, fold + "+01:00"]], [nextKey, [booking]], [lastKey, [booking]],
  ]);
  remapping = false;
  await number.fill("");
  await press(page, "По времени");
  await focused(court);
  await court.selectOption("1");
}

async function localTime(page, day) {
  const time = page.locator("input[name=time]");
  const first = page.getByRole("radio", { name: "Первое 02:30 (UTC+02:00)" });
  const second = page.getByRole("radio", { name: "Второе 02:30 (UTC+01:00)" });
  const submit = button(page, "Найти квитанцию");
  await day.fill("2044-03-27");
  await time.fill("02:30");
  await page.getByText(/местного времени 02:30 нет/).waitFor();
  assert.equal(await submit.getAttribute("aria-disabled"), "true");
  await time.press("Enter");
  await focused(time);
  assert.equal(await time.inputValue(), "02:30");
  assert.equal(await page.locator("[name=offset]").count(), 0);

  await day.fill("2044-10-30");
  await first.waitFor();
  await second.waitFor();
  assert.equal(await page.locator("[name=offset]:checked").count(), 0);
  assert.equal(await submit.getAttribute("aria-disabled"), "true");
  assert.deepEqual(clockReads, []);
  assert.deepEqual(requests, []);
  await time.press("Tab");
  await focused(first);
  await page.keyboard.press("Space");
  await page.keyboard.press("Tab");
  await focused(submit);
  await page.keyboard.press("Enter");
  await focused(page.getByRole("heading", { name: "Квитанция при оформлении" }));
  await page.getByText("30.10.2044 · 02:30 UTC+02:00").waitFor();
  await first.press("ArrowDown");
  await focused(second);
  assert.equal(await page.locator("dd").count(), 0);
  await press(page, "Найти квитанцию");
  await focused(page.getByRole("heading", { name: "Квитанция при оформлении" }));
  await page.getByText("30.10.2044 · 02:30 UTC+01:00").waitFor();
  assert.deepEqual(clockReads, ["+02:00", "+01:00"].map(offset => [1, fold + offset]));

  await day.focus();
  await day.fill("2044-07-15");
  await page.getByText("Местное время 02:30 · UTC+02:00").waitFor();
  await focused(day);
  assert.equal(await page.locator("dd, [name=offset]").count(), 0);
  await day.fill("2044-10-30");
  await first.waitFor();
  assert.equal(await page.locator("[name=offset]:checked").count(), 0);
  await second.press("Space");
  await time.fill("02:31");
  assert.equal(await page.locator("[name=offset]:checked").count(), 0);
  assert.equal(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth), true);
}

async function keyboard({ home, url }) {
  const browser = await engines[name].launch(name === "chrome" ? { channel: "chrome" } : {});
  try {
    const context = await browser.newContext({ viewport: { width: 320, height: 820 }, reducedMotion: "reduce" });
    const page = await context.newPage();
    page.setDefaultTimeout(6000);
    const errors = [];
    page.on("pageerror", () => errors.push("Page error"));
    await page.goto(home);
    const input = page.getByLabel("Личный код");
    await input.fill("неверный");
    await press(page, "Войти");
    await page.getByText(/Код не подошёл/).waitFor();
    await focused(input);
    await input.fill(code);
    await press(page, "Войти");
    await focused(page.getByRole("heading", { name: "Администратор площадок" }));
    await page.getByRole("link", { name: "Мои квитанции" }).press("Enter");
    await page.waitForURL(url);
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
    await remap(page, day, court, number);
    await localTime(page, day);
    await day.fill("2044-01-15");
    await page.locator("input[name=time]").fill("09:05");
    await page.getByText("Местное время 09:05 · UTC+01:00").waitFor();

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
    // Enlarge the text before the failed lookup. Keep the 320px viewport, so
    // the heading can wrap when the submit button returns after the retry.
    await page.evaluate(() => { document.documentElement.style.fontSize = "150%"; });
    assert.equal(await page.evaluate(() => getComputedStyle(document.documentElement).fontSize), "24px");
    await number.fill(booking);
    await number.press("Enter");
    await visibleFocus(button(page, "Повторить поиск"));
    assert.equal(await number.inputValue(), booking);
    await page.keyboard.press("Enter");
    await visibleFocus(page.getByRole("heading", { name: "Квитанция при оформлении" }));
    await page.getByText("1100 уч. ед.").waitFor();
    await page.getByText("Берлин · сейчас корт №1 · с тренером").waitFor();
    assert.equal(await number.inputValue(), booking);
    assert.equal(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth), true);
    assert.deepEqual(requests.slice(10), Array(2).fill(JSON.stringify([booking])));
    await page.evaluate(() => { document.documentElement.style.removeProperty("font-size"); });
    await select.focus();
    await select.selectOption(sites[1].key);
    await focused(select);
    await page.getByText(/Asia\/Novosibirsk/).waitFor();
    assert.equal(await court.inputValue(), "");
    assert.equal(await day.inputValue(), "");
    assert.equal(await number.inputValue(), "");
    assert.equal(await page.locator("input[name=time]").inputValue(), "");
    assert.equal(await page.locator("[name=offset]").count(), 0);
    assert.equal(await page.locator("dd").count(), 0);
    await page.getByLabel("Корт · Новосибирск").selectOption("1");
    await day.fill("2044-01-15");
    await page.locator("input[name=time]").fill("09:05");
    await page.getByText("Местное время 09:05 · UTC+07:00").waitFor();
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
    assert.equal(await page.locator("[name=offset]").count(), 0);
    assert.equal(await court.inputValue(), "");
    assert.equal(await page.locator("#feedback, dd").count(), 0);
    await page.getByRole("link", { name: "В кабинет" }).press("Enter");
    await page.waitForURL(home);
    await press(page, "Выйти");
    await focused(input);
    await page.getByRole("status").filter({ hasText: "Вы вышли из кабинета" }).waitFor();
    assert.equal(await input.inputValue(), "");
    assert.equal(device, undefined);
    await page.goto(url);
    await input.waitFor();
    assert.equal(await select.count(), 0);
    // Login may succeed just before the assignment closes on the directory read.
    revokeOnList = true;
    await input.fill(code);
    await press(page, "Войти");
    await focused(page.getByRole("heading", { name: /Доступ изменился/ }));
    assert.equal(await select.count(), 0);
    assert.equal(await page.locator("dd").count(), 0);
    await page.getByRole("link", { name: "Открыть кабинет" }).press("Enter");
    await page.waitForURL(home);
    await input.waitFor();
    assert.equal(await input.inputValue(), "");
    assert.deepEqual(errors, []);
  } finally {
    await browser.close();
  }
}

await new Promise((ok, fail) => api.once("error", fail).listen(0, "127.0.0.1", ok));
try {
  await withReceiptStand(api.address().port, key, keyboard);
  console.log("D5 keyboard passed", name, "remap, gap, both repeated hours, staff login, 10 refinements, retry, switch, cancellation and logout");
} catch (error) {
  // The programmatic Next host can intercept an uncaught top-level rejection.
  // Keep the failure visible to the caller without logging the page or bindings.
  process.exitCode = 1;
  const line = error instanceof Error ? error.stack?.match(/receipt-history\.mjs:(\d+):/)?.[1] : undefined;
  console.error("D5 keyboard failed", name, "line", line ?? "unknown", "clock reads", clockReads.length, "after", requests.length, "requests",
    error instanceof Error ? error.name : "unknown");
} finally {
  api.closeAllConnections();
  api.close();
}
