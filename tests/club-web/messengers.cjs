// Real synthetic staff sign-in. Use an unused --channel-links club with linked-roster.json.
const { chromium, webkit, expect } = require("@playwright/test");
const { AxeBuilder } = require("@axe-core/playwright");
const { readFileSync } = require("node:fs");
const path = require("node:path");
const assert = require("node:assert/strict");
const port = process.env.CLUB_TEST_PORT;
assert.match(port, /^[1-9]\d{0,4}$/);
const base = "http://127.0.0.1:" + port + "/club/staff";
const source = readFileSync(process.env.CLUB_TEST_CODES, "utf8").replaceAll("\r\n","\n");
assert(source.startsWith("MiGO · " + base + "\n"));
const codes = source.match(/^[a-f0-9]{24}$/gm);
assert.equal(codes?.length, 9);

async function scenario(engine, width, assignment) {
  const browser = await engine.launch(engine === chromium ? {channel:"chrome"} : {});
  try {
    const context = await browser.newContext({locale:"ru-RU", viewport:{width, height:850},
      reducedMotion:width===320 ? "reduce" : "no-preference"});
    context.setDefaultTimeout(7500);
    const page = await context.newPage();
    const errors = [];
    page.on("pageerror", e => errors.push(e.name));
    const button = name => page.getByRole("button", {name, exact:true});
    const open = button("Мессенджеры");
    const dialog = page.getByRole("dialog",{name:"Мессенджеры"});
    const target = page.locator("#messenger-title");
    const retry = button("Проверить статус");
    const status = dialog.getByRole("status");
    const max = dialog.getByRole("region", {name:"MAX"});
    const endpoint = base + "/links";
    const timings = {};
    async function audit(label) {
      await page.evaluate(() => document.fonts.ready);
      assert(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth &&
        [...document.querySelectorAll("dialog[open]")].every(d => d.scrollWidth <= d.clientWidth &&
          [...d.querySelectorAll("button")].every(b => b.offsetHeight >= 44 && b.offsetWidth >= 44))),label);
      if (process.env.CLUB_SCREENSHOTS)
        await page.screenshot({path:path.join(process.env.CLUB_SCREENSHOTS,"channels-"+label+"-"+width+".png")});
      const {violations} = await new AxeBuilder({page}).analyze();
      assert.deepEqual(violations.map(v => [v.id,v.nodes.map(n => n.target)]),[],label);
    }
    await page.goto(base);
    const input = page.getByLabel("Личный код");
    await input.fill(codes[8]);
    await input.press("Enter");
    await page.getByLabel("Роль в клубе").selectOption(assignment);
    await button("Войти").press("Enter");
    await open.waitFor();
    let began = Date.now();
    await open.press("Enter");
    await expect(target).toBeFocused();
    await button("Привязать MAX").waitFor();
    timings.open = Date.now()-began;
    await expect(dialog).toContainText(require("./linked-roster.json").people[0].name);
    if (width===320) assert.equal(await dialog.evaluate(el => getComputedStyle(el).animationName),"none");
    await audit("start");
    await page.keyboard.press("Escape");
    await expect(open).toBeFocused();
    await page.keyboard.press("Enter");
    await button("Привязать Telegram").waitFor();
    let count = 0;
    let release;
    const wait = new Promise(resolve => { release = resolve; });
    await page.route(endpoint, async route => {
      count++;
      await wait;
      await route.continue();
    });
    await button("Привязать Telegram").press("Enter");
    await expect(button("Привязать Telegram")).toBeDisabled();
    await page.keyboard.press("Enter");
    release();
    await expect(status).toBeFocused();
    await expect(status).toContainText("Подтвердите привязку Telegram");
    assert.equal(count,1);
    await page.unroute(endpoint);
    await page.keyboard.press("Tab");
    await expect(button("Подтвердить Telegram")).toBeFocused();
    await audit("pending");
    if (width === 1440) {
      for (const w of [390,639,640,641,768,820]) {
        await page.setViewportSize({width:w,height:820});
        await audit("pending-at-"+w);
      }
      await page.setViewportSize({width:720,height:425});
      await expect.poll(() => button("Подтвердить Telegram").evaluate(b => {
        const bounds = b.getBoundingClientRect(), box = b.closest("dialog").getBoundingClientRect();
        return document.activeElement===b && bounds.top>=box.top+3 && bounds.bottom<=box.bottom-3;
      })).toBe(true);
      await audit("zoom");
      await page.setViewportSize({width,height:850});
    }
    await button("Отменить запрос для Telegram").press("Enter");
    await expect(status).toContainText("отменён");
    await button("Привязать Telegram").waitFor();
    // A previous dialog can be closed while the server is committing.
    // Hold its real reply, reopen and withdraw before releasing it.
    const hold = Promise.withResolvers();
    const accepted = Promise.withResolvers();
    const delivered = Promise.withResolvers();
    await page.route(endpoint, async route => {
      try {
        const response = await route.fetch();
        accepted.resolve(response.ok() && !!(await response.json()).channels[1].intent);
        await hold.promise;
        await route.fulfill({response});
      } catch {
        // The original fetch may already be gone after Escape.
        accepted.resolve(false);
      } finally { delivered.resolve(); }
    }, {times:1});
    await button("Привязать Telegram").press("Enter");
    try {
      assert.equal(await accepted.promise,true);
      await page.keyboard.press("Escape");
      await expect(open).toBeFocused();
      await open.press("Enter");
      await button("Отменить запрос для Telegram").press("Enter");
      await expect(status).toContainText("отменён");
    } finally { hold.resolve(); }
    await delivered.promise;
    await expect(button("Привязать Telegram")).toBeEnabled();
    await expect(status).toContainText("отменён");

    // A second tab shares the device. An action on a stale pending row
    // must not confirm or withdraw a newer request for that same channel.
    await button("Привязать Telegram").press("Enter");
    await button("Подтвердить Telegram").waitFor();
    const sibling = await context.newPage();
    const siblingButton = name => sibling.getByRole("button", {name,exact:true});
    await sibling.goto(base);
    await siblingButton("Мессенджеры").press("Enter");
    await siblingButton("Отменить запрос для Telegram").press("Enter");
    await siblingButton("Привязать Telegram").press("Enter");
    await siblingButton("Подтвердить Telegram").waitFor();
    await sibling.close();
    await page.bringToFront();
    await button("Подтвердить Telegram").press("Enter");
    await expect(dialog.getByRole("alert")).toContainText("Запрос уже изменился");
    await expect(retry).toBeFocused();
    await retry.press("Enter");
    await button("Отменить запрос для Telegram").press("Enter");
    await expect(status).toContainText("отменён");
    await button("Привязать MAX").press("Enter");
    await button("Подтвердить MAX").waitFor();
    await page.keyboard.press("Escape");
    await open.press("Enter");
    await button("Подтвердить MAX").waitFor();
    // Drop the reply after a successful server response. Recovery must only read.
    let committed = false;
    await page.route(endpoint, async route => {
      const result = await route.fetch();
      committed = result.status()===200 && (await result.json()).channels[0].confirmed;
      await route.abort("failed");
    },{times:1});
    began = Date.now();
    await button("Подтвердить MAX").press("Enter");
    await expect(dialog.getByRole("alert")).toContainText("Нет ответа");
    assert.equal(committed,true);
    await expect(retry).toBeFocused();
    await expect(max).toHaveCount(0);
    await audit("lost");
    let followup;
    await page.route(endpoint, async route => {
      followup = route.request().postDataJSON().action;
      await route.continue();
    },{times:1});
    await retry.press("Enter");
    await expect(max).toContainText("Профиль привязан");
    assert.equal(followup,"status");
    timings.recovery = Date.now()-began;
    await expect(status).toBeFocused();
    await audit("restored");
    await button("Закрыть").press("Enter");
    await expect(open).toBeFocused();
    await page.reload();
    await open.press("Enter");
    await expect(max).toContainText("Профиль привязан");
    await button("Привязать Telegram").waitFor();
    await page.keyboard.press("Escape");
    await expect(open).toBeFocused();
    await button("Выйти").press("Enter");
    await input.waitFor();
    assert.deepEqual(errors,[]);
    console.log(engine.name(), width, "staff consent, delayed reply, stale tab, withdrawal, lost response, focus, axe OK (ms)", timings);
  } finally { await browser.close(); }
}

(async () => {
  await scenario(chromium,1440,"coach");
  await scenario(webkit,320,"finance");
})().catch(err => {console.error(err); process.exitCode = 1;});
