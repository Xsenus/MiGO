// Fresh synthetic --channel-links club with linked-roster.json.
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
const name = require("./linked-roster.json").people[0].name;
const button = (page, name) => page.getByRole("button", {name,exact:true});

async function scenario(engine, width, assignment) {
  const browser = await engine.launch(engine === chromium ? {channel:"chrome"} : {});
  try {
    const owner = await browser.newPage({locale:"ru-RU"});
    owner.setDefaultTimeout(10000);
    await owner.goto(base);
    await owner.getByLabel("Личный код").fill(codes[0]);
    await button(owner,"Войти").press("Enter");
    const role = assignment === "coach" ? "Тренер" : "Финансы";
    const pause = button(owner,"Приостановить доступ · "+name+" · "+role);
    const restore = button(owner,"Восстановить доступ · "+name+" · "+role);
    await pause.waitFor();

    const context = await browser.newContext({locale:"ru-RU", viewport:{width,height:820},
      reducedMotion:width === 320 ? "reduce" : "no-preference"});
    context.setDefaultTimeout(10000);
    const page = await context.newPage();
    const actions = [], errors = [];
    page.on("pageerror", e => errors.push(e.name));
    page.on("request", r => {
      if (r.url() === base+"/links") actions.push(r.postDataJSON().action);
    });
    const modal = page.getByRole("dialog",{name:"Мессенджеры"});
    const code = modal.getByLabel("Личный код");
    const login = page.locator("#staff-code");
    const open = button(page,"Мессенджеры");
    const remove = button(page,"Отключить MAX");
    const heading = page.getByRole("heading",{name,exact:true});

    async function signIn() {
      await login.fill(codes[8]);
      await login.press("Enter");
      const choose = page.getByLabel("Роль в клубе");
      await expect(choose).toBeFocused();
      await choose.selectOption(assignment);
      await button(page,"Войти").press("Enter");
      await expect(heading).toBeFocused();
    }
    async function audit(label) {
      await page.evaluate(() => document.fonts.ready);
      assert(await page.evaluate(() => {
        const rect = document.activeElement.getBoundingClientRect();
        return document.documentElement.scrollWidth <= innerWidth && rect.top >= 0 && rect.bottom <= innerHeight;
      }),label);
      if (process.env.CLUB_SCREENSHOTS)
        await page.screenshot({path:path.join(process.env.CLUB_SCREENSHOTS,label+"-"+width+".png")});
      const {violations} = await new AxeBuilder({page}).analyze();
      assert.deepEqual(violations.map(v => v.id),[],label);
    }

    await page.goto(base);
    await signIn();
    // A channel refusal by itself does not establish that the account expired.
    await page.route(base+"/links", route =>
      route.fulfill({status:403,json:{error:"denied"}}), {times:1});
    await open.press("Enter");
    await expect(page.getByRole("main").getByRole("alert")).toContainText("Проверьте статус");
    await expect(heading).toBeFocused();
    await expect(modal).toHaveCount(0);
    await open.press("Enter");
    await button(page,"Привязать MAX").press("Enter");
    await expect(modal.getByRole("status")).toContainText("Подтвердите привязку MAX");
    await expect(modal.getByRole("status")).toBeFocused();
    await page.keyboard.press("Tab");
    await expect(button(page,"Подтвердить MAX")).toBeFocused();
    await page.keyboard.press("Enter");
    await expect(modal.getByRole("status")).toContainText("профиль MAX привязан");
    await expect(modal.getByRole("status")).toBeFocused();
    await remove.press("Enter");
    await expect(code).toBeFocused();
    await code.fill(codes[8]);

    // Revoke and reinstate the role on a different device. The earlier session
    // remains invalid even though a fresh sign-in is now possible.
    await pause.click();
    await button(owner,"Завершить сеансы").click();
    await restore.click();
    await button(owner,"Вернуть доступ").click();
    await pause.waitFor();
    const denied = page.waitForResponse(r => r.url() === base+"/links" && r.request().postDataJSON().action === "remove");
    await code.press("Enter");
    assert.equal((await denied).status(),403);
    await expect(login).toBeFocused();
    await expect(login).toHaveAccessibleDescription("Сеанс завершён. Войдите снова.");
    await expect(page.locator("#login-note")).toHaveText("Сеанс завершён. Войдите снова.");
    await expect(modal).toHaveCount(0);
    await expect(page.locator("#disconnect-code")).toHaveCount(0);
    assert.equal(await login.inputValue(),"");
    await audit("expired");

    await signIn();
    await open.press("Enter");
    await remove.press("Enter");
    await expect(code).toBeFocused();
    assert.equal(await code.inputValue(),"");
    await audit("reopened");
    assert.deepEqual(actions,["status","status","start","simulate","remove","status"]);
    await code.fill(codes[8]);
    await code.press("Enter");
    await button(page,"Привязать MAX").waitFor();
    await expect(modal.getByRole("status")).toBeFocused();
    await page.keyboard.press("Escape");
    await expect(open).toBeFocused();
    await expect(page.getByRole("main").getByRole("alert")).toHaveCount(0);
    assert.deepEqual(actions,["status","status","start","simulate","remove","status","remove"]);
    assert.deepEqual(errors,[]);
    console.log(engine.name(),width,"current session rechecked, revoked assignment, focus, axe and explicit retry OK");
  } finally { await browser.close(); }
}

(async () => {
  await scenario(chromium,1440,"coach");
  await scenario(webkit,320,"finance");
})().catch(err => { console.error(err.message.slice(0,320)); process.exitCode = 1; });
