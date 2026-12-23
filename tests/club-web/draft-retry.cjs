// Run on a fresh isolated fixture. Exercise the same form with and without sessionStorage.
const { chromium, expect } = require("@playwright/test");
const assert = require("node:assert/strict");
const port = process.env.CLUB_TEST_PORT || "3137";
assert.match(port, /^[1-9]\d{0,4}$/);
const base = "http://127.0.0.1:" + port + "/club/play";
const button = (where, name) => where.getByRole("button", { name, exact: true });

async function prepare(browser, court, blocked) {
  const page = await browser.newPage({ viewport: {width: blocked ? 320 : 1440, height: 900}, locale: "ru-RU" });
  page.setDefaultTimeout(7000);
  if (blocked) await page.addInitScript(() => Object.defineProperty(window, "sessionStorage", {
    get() { throw new DOMException("Test", "SecurityError"); },
  }));
  const writes = [];
  page.on("request", r => {
    if (r.url() === base + "/data" && r.postDataJSON().command) writes.push(r.postDataJSON());
  });
  await page.goto(base);
  await page.locator("select[name=role]").selectOption("admin");
  const field = name => page.locator('form [name="' + name + '"]');
  await page.getByRole("combobox", {name: "Корт", exact: true}).selectOption(String(court));
  await field("cutoff").selectOption("0");
  const created = page.waitForResponse(r => r.url() === base + "/data" &&
    r.request().postDataJSON().command?.action === "create");
  await button(page, "Создать игру").click();
  const result = await (await created).json();
  const game = result.board.find(g => g.id === result.changed);
  await field("capacity").fill("7");
  await field("rubles").fill("725");
  await field("order").selectOption("manual");
  const checkDraft = async () => assert.deepEqual(await Promise.all(
    ["capacity", "rubles", "order"].map(k => field(k).inputValue())), ["7", "725", "manual"]);
  return { page, game, court, writes, checkDraft };
}

async function faultSequence({page, game, court, writes, checkDraft}) {
  await button(page, "Обновить").click();
  const card = page.getByRole("article").filter({hasText: "Корт " + court});
  const hold = button(card, "Провести игру");
  await expect(hold).toBeEnabled();
  await page.route("**/club/play/data", route =>
    route.fulfill({status: 409, json: {error: "stale"}}), {times: 1});
  await hold.click();
  const status = page.getByRole("status");
  await expect(status).toContainText("Обновите список");
  await checkDraft();
  await button(page, "Обновить список").click();
  await expect(hold).toBeEnabled();
  await checkDraft();

  // The actual server commits. Only the response observed by the UI is replaced.
  await page.route("**/club/play/data", async route => {
    const committed = await route.fetch();
    assert.equal(committed.status(), 200);
    assert.equal((await committed.json()).changed, game.id);
    await new Promise(resolve => setTimeout(resolve, 250));
    await route.fulfill({status: 503, json: {error: "unavailable"}});
  }, {times: 1});
  await hold.focus();
  await page.keyboard.press("Enter");
  await expect(status).toContainText("Ответ не получен");
  await expect(status).toBeFocused();
  await checkDraft();
  await button(page, "Повторить запрос").click();
  await expect(card).toContainText("Игра состоится");
  await expect(status).toBeFocused();
  await checkDraft();
  assert.deepEqual(writes.map(r => r.command.action), ["create", "hold", "hold", "hold"]);
  assert.deepEqual(writes[3], writes[2], "Retry must reuse the exact key and payload");
  assert.notEqual(writes[1].command.key, writes[2].command.key);
}

(async () => {
  const browser = await chromium.launch({channel: "chrome"});
  try {
    const regular = await prepare(browser, 1, false);
    const volatile = await prepare(browser, 2, true);
    const remaining = Math.max(...[regular, volatile].map(o => Date.parse(o.game.deadline))) - Date.now();
    assert(remaining > 0 && remaining <= 61000);
    await new Promise(resolve => setTimeout(resolve, remaining + 6000));
    await faultSequence(regular);
    await faultSequence(volatile);
    console.log("Draft retained through 409, refresh, committed 503 and exact retry, storage on/off OK");
  } finally { await browser.close(); }
})().catch(error => { console.error(error); process.exitCode = 1; });
