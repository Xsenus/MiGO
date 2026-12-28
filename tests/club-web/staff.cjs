// The harness never prints synthetic sign-in codes or session credentials.
const { chromium, webkit, expect } = require("@playwright/test");
const { AxeBuilder } = require("@axe-core/playwright");
const { readFileSync } = require("node:fs");
const path = require("node:path");
const assert = require("node:assert/strict");
const port = process.env.CLUB_TEST_PORT || "3137";
assert.match(port,/^[1-9]\d{0,4}$/);
const base = "http://127.0.0.1:" + port + "/club";
const source = readFileSync(process.env.CLUB_TEST_CODES, "utf8").replaceAll("\r\n","\n");
assert(source.startsWith("MiGO · " + base + "/staff\n"));
const codes = source.match(/^[a-f0-9]{24}$/gm);
assert.equal(codes?.length, 8);

async function scenario(engine, width) {
  const browser = await engine.launch(engine === chromium ? {channel:"chrome"} : {});
  try {
    const context = await browser.newContext({locale:"ru-RU", viewport:{width,height:900},
      reducedMotion:width===320 ? "reduce" : "no-preference"});
    context.setDefaultTimeout(7500);
    const page = await context.newPage();
    const errors = [];
    page.on("pageerror", e => errors.push(e.name));
    const input = page.getByLabel("Личный код");
    const button = name => page.getByRole("button",{name,exact:true});
    const link = name => page.getByRole("link",{name,exact:true});
    async function audit(label) {
      await page.evaluate(() => document.fonts.ready);
      assert(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth),label);
      if (process.env.CLUB_SCREENSHOTS)
        await page.screenshot({path:path.join(process.env.CLUB_SCREENSHOTS,"staff-"+label+"-"+width+".png"), fullPage:true});
      const {violations} = await new AxeBuilder({page}).analyze();
      assert.deepEqual(violations.map(v => [v.id,v.nodes.map(n => n.target)]),[],label);
    }
    async function enter(id) {
      await input.fill(codes[id]);
      await input.press("Enter");
      await button("Выйти").waitFor();
      await expect(page.getByRole("heading",{level:1})).toBeFocused();
      const session = (await context.cookies(base + "/staff")).find(c=>c.name === "migo-staff-"+port);
      assert(session?.httpOnly && session.sameSite==="Strict" && session.path==="/club");
      assert(await page.evaluate(() => !document.cookie.includes("migo-staff-") &&
        !JSON.stringify([localStorage,sessionStorage]).includes("X-Club-Staff")));
    }
    await page.goto(base+"/staff");
    await input.waitFor();
    await audit("login");
    await input.fill("wrong");
    await input.press("Enter");
    await expect(page.locator("#login-note")).toContainText("Код не подошёл");
    await expect(input).toBeFocused();
    await audit("error");
    await enter(0);
    const block=button("Приостановить доступ · Ирина Миронова");
    await block.waitFor();
    await audit("team");
    await block.press("Enter");
    await expect(button("Отмена")).toBeFocused();
    await audit("confirm");
    await button("Отмена").press("Enter");
    await expect(block).toBeFocused();
    await block.press("Enter");
    await button("Завершить сеансы").click();
    await expect(page.getByRole("status")).toContainText("Все сеансы завершены");
    await button("Восстановить доступ · Ирина Миронова").click();
    await button("Вернуть доступ").click();
    await expect(page.getByRole("status")).toContainText("Нужно войти заново");
    await link("Тарифы кортов").click();
    await page.locator("[data-rates-ready]").waitFor();
    assert.equal(await page.locator("select[name=role]").count(),0);
    await page.getByRole("link",{name:/Анна Белова.*Кабинет/}).click();
    await button("Выйти").click();
    await input.waitFor();
    await enter(3);
    await audit("admin");
    assert.equal(await link("Настройки клуба").count(),0);
    await link("Расписание").click();
    await page.getByRole("heading",{name:"Записи на день"}).waitFor();
    await page.goto(base+"/tariffs");
    await page.locator("[data-rates-ready]").waitFor();
    await expect(page.getByRole("link",{name:/Александр.*Администратор/})).toBeVisible();
    assert.equal(await page.locator("select[name=role]").count(),0);
    await page.goto(base+"/staff");
    await button("Выйти").click();
    await enter(4);
    await link("Мои тренировки").click();
    await page.getByRole("heading",{name:"Мои тренировки"}).waitFor();
    await page.goto(base+"/staff");
    await button("Выйти").click();
    await enter(6);
    await link("Сверка платежей").click();
    await page.getByRole("heading",{name:"Сверка платежей"}).waitFor();
    await page.goto(base+"/staff");
    await button("Выйти").click();
    await input.waitFor();
    await page.goto(base+"/tariffs");
    await input.waitFor();
    assert.deepEqual(errors,[]);
    console.log("Staff Web OK",engine.name(),width);
  } finally { await browser.close(); }
}

(async()=>{
  await scenario(chromium,1366);
  await scenario(webkit,320);
})().catch(error=>{console.error(error);process.exitCode=1;});
