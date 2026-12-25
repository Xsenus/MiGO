// Fresh synthetic staff club. A saved CSV must match the reviewed, still-authorized report.
const { chromium, webkit, expect } = require("@playwright/test");
const { AxeBuilder } = require("@axe-core/playwright");
const { readFileSync } = require("node:fs");
const path = require("node:path");
const assert = require("node:assert/strict");
const port = process.env.CLUB_TEST_PORT;
assert.match(port,/^[1-9]\d{0,4}$/);
const base = "http://127.0.0.1:" + port + "/club/staff";
const source = readFileSync(process.env.CLUB_TEST_CODES,"utf8").replaceAll("\r\n","\n");
assert(source.startsWith("MiGO · " + base + "\n"));
const codes = source.match(/^[a-f0-9]{24}$/gm);
assert.equal(codes?.length,8);
const button = (page, name) => page.getByRole("button",{name,exact:true});

async function scenario(engine, width) {
  const browser = await engine.launch(engine === chromium ? {channel:"chrome"} : {});
  try {
    const owner = await browser.newPage();
    const page = await (await browser.newContext({viewport:{width,height:900},
      reducedMotion:width < 400 ? "reduce" : "no-preference"})).newPage();
    const errors = [];
    const files = [];
    page.on("pageerror", e => errors.push(e.name));
    page.on("download", item => files.push(item));
    for (const [tab,index] of [[owner,0],[page,6]]) {
      tab.setDefaultTimeout(7500);
      await tab.goto(base);
      await tab.getByLabel("Личный код").fill(codes[index]);
      await button(tab,"Войти").press("Enter");
      await button(tab,"Выйти").waitFor();
    }
    const save = button(page,"Скачать CSV");
    const reload = button(page,"Обновить");
    const data = page.locator("[data-club-report=finance]");
    const status = page.getByRole("status");
    const endpoint = "**/club/reports/data";
    const next = () => page.waitForResponse(r => r.url().endsWith("/reports/data"));
    async function audit(label) {
      assert(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth));
      if (process.env.CLUB_SCREENSHOTS)
        await page.screenshot({path:path.join(process.env.CLUB_SCREENSHOTS,"report-"+label+"-"+width+".png")});
      const {violations} = await new AxeBuilder({page}).analyze();
      assert.deepEqual(violations.map(v => [v.id,v.nodes.map(n => n.target)]),[],label);
    }

    const read = next();
    await page.getByRole("link",{name:"Сверка платежей"}).click();
    const original = await (await read).json();
    assert.equal(original.rows.length,0);
    await expect(save).toBeEnabled();
    await audit("empty");
    for (const value of [undefined,null,"","  ","truncated",{}]) {
      await page.route(endpoint, route => route.fulfill({json:{...original,csv:value}}), {times:1});
      await reload.press("Enter");
      await expect(status).toContainText("CSV недоступен");
      await expect(data).toBeVisible();
      await expect(save).toBeDisabled();
      if (value === null) await audit("incomplete");
      await reload.press("Enter");
      await expect(save).toBeEnabled();
    }
    await page.route(endpoint, route => route.fulfill({json:{...original,csv:null}}), {times:1});
    await save.press("Enter");
    await expect(status).toContainText("CSV недоступен");
    await expect(reload).toBeFocused();
    await reload.press("Enter");
    await expect(save).toBeEnabled();

    for (const [label,reply] of [
      ["offline",{status:503,json:{error:"unavailable"}}],
      ["limit",{status:413,json:{error:"limit"}}],
      ["wrong-role",{json:{...original,actor:"owner"}}],
    ]) {
      await page.route(endpoint, route => route.fulfill(reply), {times:1});
      await save.press("Enter");
      const retry = button(page,"Повторить");
      await expect(retry).toBeFocused();
      await expect(save).toBeDisabled();
      await expect(data).toHaveCount(0);
      assert.equal(files.length,0);
      await audit(label);
      await retry.press("Enter");
      await expect(data).toBeVisible();
      await expect(save).toBeEnabled();
      await expect(reload).toBeFocused();
    }

    // A changed but complete report requires another explicit confirmation.
    const changed = {...original, csv:original.csv.replace("Номер;", "Номер записи;")};
    await page.route(endpoint, route => route.fulfill({json:changed}), {times:1});
    await save.press("Enter");
    await expect(status).toContainText("Отчёт изменился");
    await expect(save).toBeFocused();
    assert.equal(files.length,0);
    await reload.press("Enter");
    await expect(status).toContainText("За этот период нет записей");
    // Simulate the browser declining the local save after a Blob URL exists.
    await page.evaluate(() => {
      const create = URL.createObjectURL, revoke = URL.revokeObjectURL;
      const click = HTMLAnchorElement.prototype.click;
      const live = new Set();
      window.csvFiles = {created:0, released:0};
      URL.createObjectURL = function(blob) {
        const url = create.call(URL,blob);
        if (blob.type.startsWith("text/csv")) { live.add(url); window.csvFiles.created++; }
        return url;
      };
      URL.revokeObjectURL = function(url) {
        if (live.delete(url)) window.csvFiles.released++;
        return revoke.call(URL,url);
      };
      HTMLAnchorElement.prototype.click = function() {
        if (live.has(this.href)) {
          HTMLAnchorElement.prototype.click = click;
          throw new Error("Local download declined");
        }
        return click.call(this);
      };
    });
    await save.press("Enter");
    await expect(status).toContainText("Не удалось скачать CSV");
    await expect(save).toBeFocused();
    assert.equal(files.length,0);
    const counts = () => page.evaluate(() => window.csvFiles);
    await expect.poll(counts).toEqual({created:1,released:1});
    const downloaded = page.waitForEvent("download");
    await save.press("Enter");
    const item = await downloaded;
    assert.equal(readFileSync(await item.path(),"utf8"),"\uFEFF"+original.csv);
    assert.equal(files.length,1);
    await expect.poll(counts).toEqual({created:2,released:2});

    // A pending export cannot complete for a different date.
    const checks = [];
    const observe = req => { if (req.url().endsWith("/reports/data")) checks.push(req); };
    page.on("request",observe);
    const held = Promise.withResolvers();
    const release = Promise.withResolvers();
    await page.route(endpoint, async route => {
      held.resolve();
      await release.promise;
      await route.fulfill({json:original});
    }, {times:1});
    try {
      await save.press("Enter");
      await expect(status).toContainText("Проверяем доступ");
      await held.promise;
      await expect(save).toHaveAttribute("aria-disabled","true");
      await save.evaluate(button => button.click());
      await page.locator("select[name=date]").selectOption({index:1});
    } finally { release.resolve(); }
    await expect(save).toBeEnabled();
    await expect(status).toContainText("За этот период нет записей");
    page.off("request",observe);
    assert.equal(checks.length,2,"One download check and one read for the new date");
    await button(owner,"Приостановить доступ · Мария Орлова").click();
    await button(owner,"Завершить сеансы").click();
    const restore = button(owner,"Восстановить доступ · Мария Орлова");
    await restore.waitFor();
    const denied = next();
    await save.press("Enter");
    assert.equal((await denied).status(),403);
    await expect(status).toContainText("Доступ к отчёту закрыт");
    await expect(data).toHaveCount(0);
    await expect(save).toBeDisabled();
    await expect(button(page,"Повторить")).toBeFocused();
    await audit("denied");
    assert.equal(files.length,1);
    await restore.click();
    await button(owner,"Вернуть доступ").click();
    await button(owner,"Приостановить доступ · Мария Орлова").waitFor();
    assert.deepEqual(errors,[]);
    console.log("CSV: incomplete, changed, retry, header only, date change and revoked assignment OK",engine.name(),width);
  } finally { await browser.close(); }
}

(async()=>{
  await scenario(chromium,1440);
  await scenario(webkit,320);
})().catch(error=>{console.error(error.message.slice(0,600));process.exitCode=1;});
