// Run only with the synthetic linked-roster.json and a fresh, private codes file.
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

async function scenario(engine, width) {
  const browser = await engine.launch(engine === chromium ? {channel:"chrome"} : {});
  try {
    const context = await browser.newContext({locale:"ru-RU", viewport:{width, height:850},
      reducedMotion:width===320 ? "reduce" : "no-preference"});
    context.setDefaultTimeout(7500);
    const page = await context.newPage();
    const errors = [];
    page.on("pageerror", e => errors.push(e.name));
    const button = name => page.getByRole("button", {name, exact:true});
    const link = name => page.getByRole("link", {name, exact:true});
    const input = page.getByLabel("Личный код");
    const role = page.getByLabel("Роль в клубе");
    const change = button("Сменить роль");
    const heading = page.getByRole("heading", {name, exact:true});
    async function audit(label) {
      await page.evaluate(() => document.fonts.ready);
      assert(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth &&
        [...document.querySelectorAll("dialog[open]")].every(d => d.scrollWidth <= d.clientWidth)),label);
      if (process.env.CLUB_SCREENSHOTS)
        await page.screenshot({path:path.join(process.env.CLUB_SCREENSHOTS,"linked-"+label+"-"+width+".png")});
      const {violations} = await new AxeBuilder({page}).analyze();
      assert.deepEqual(violations.map(v => [v.id,v.nodes.map(n => n.target)]),[],label);
    }

    await page.goto(base);
    await input.fill(codes[8]);
    await input.press("Enter");
    await expect(role).toBeFocused();
    assert.deepEqual(await role.locator("option").allTextContents(), ["Выберите роль","Тренер","Финансы"]);
    assert(!(await context.cookies(base)).some(c => c.name === "migo-staff-"+port));
    await audit("choose");
    await role.selectOption("coach");
    await button("Войти").press("Enter");
    await expect(heading).toBeFocused();
    await link("Мои тренировки").waitFor();
    await expect(link("Сверка платежей")).toHaveCount(0);
    await audit("coach");
    const sibling = await context.newPage();
    await sibling.goto(base);
    await sibling.getByRole("link",{name:"Мои тренировки"}).waitFor();
    await page.bringToFront();
    await page.reload();
    await change.waitFor();
    async function openChange() {
      await change.press("Enter");
      const target = page.getByLabel("Новая роль");
      await expect(target).toBeFocused();
      // WebKit can ignore Tab before its first modal paint, even with a plain
      // HTML dialog. Verify initial focus both before and after that paint.
      if (engine === webkit) {
        await page.evaluate(() => new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(resolve))));
        await expect(target).toBeFocused();
      }
    }
    await openChange();
    await page.keyboard.press("Escape");
    await expect(change).toBeFocused();
    await openChange();
    await page.keyboard.press("Tab");
    await expect(input).toBeFocused();
    await input.fill("wrong");
    await input.press("Enter");
    await expect(page.locator("#change-note")).toContainText("код не подошёл");
    await expect(input).toBeFocused();
    await audit("retry");
    await input.fill(codes[8]);
    await input.press("Enter");
    await expect(heading).toBeFocused();
    await link("Сверка платежей").waitFor();
    await expect(link("Мои тренировки")).toHaveCount(0);
    await audit("finance");
    await sibling.bringToFront();
    await sibling.getByRole("link",{name:"Сверка платежей"}).waitFor();
    await expect(sibling.getByRole("link",{name:"Мои тренировки"})).toHaveCount(0);
    await sibling.close();
    await page.bringToFront();

    await change.click();
    await expect(input).toHaveValue("");
    await page.route("**/club/staff/data", route => {
      if (route.request().postDataJSON().action === "switch") return route.fulfill({status:503,json:{error:"unavailable"}});
      return route.continue();
    });
    await input.fill(codes[8]);
    await input.press("Enter");
    await button("Обновить кабинет").waitFor();
    await page.unroute("**/club/staff/data");
    await button("Обновить кабинет").click();
    await link("Сверка платежей").waitFor();
    await change.click();
    await input.fill(codes[8]);
    await input.press("Enter");
    await link("Мои тренировки").waitFor();
    await button("Выйти").click();
    await input.waitFor();
    // An immediate role selection must keep the focus moved to Submit. Act
    // when the selector appears, before deferred effects and the next paint.
    await input.fill(codes[8]);
    await page.evaluate(() => {
      const field = document.getElementById("staff-code");
      const watcher = new MutationObserver(() => {
        const select = document.getElementById("login-assignment");
        if (!select || select.disabled) return;
        watcher.disconnect();
        select.value = "coach";
        select.dispatchEvent(new Event("input", { bubbles:true }));
        select.dispatchEvent(new Event("change", { bubbles:true }));
        select.form.querySelector('button[type="submit"]').focus();
      });
      watcher.observe(field.form, { childList:true, subtree:true, attributes:true });
    });
    await input.press("Enter");
    await expect(role).toHaveValue("coach");
    await page.evaluate(() => new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(resolve))));
    await expect(button("Войти")).toBeFocused();
    await page.keyboard.press("Enter");
    await expect(heading).toBeFocused();
    await link("Мои тренировки").waitFor();
    await button("Выйти").click();
    await input.waitFor();
    assert.deepEqual(errors,[]);
    console.log("Linked login, re-authentication, retry, focus and axe OK", engine.name(), width);
  } finally { await browser.close(); }
}

(async()=>{
  await scenario(chromium,1440);
  await scenario(webkit,320);
  await scenario(chromium,768);
})().catch(error=>{console.error(error);process.exitCode=1;});
