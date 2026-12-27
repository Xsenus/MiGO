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
    await role.selectOption("coach");
    await button("Войти").press("Enter");
    await expect(heading).toBeFocused();
    await expect(change).toBeVisible();

    // Open on the first DOM update that exposes the dashboard. A delayed
    // effect belonging to the closed dialog must not close this new one.
    await page.addInitScript(() => {
      const observer = new MutationObserver(() => {
        const first = Array.from(document.querySelectorAll("button")).find(b => b.textContent === "Сменить роль");
        if (!first) return;
        observer.disconnect();
        first.focus();
        first.click();
      });
      observer.observe(document, { childList: true, subtree: true });
    });
    await page.reload();
    const target = page.getByRole("combobox", {name:"Новая роль"});
    await expect(target).toBeFocused();
    await page.evaluate(() => new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(resolve))));
    await expect(target).toBeFocused();
    await expect(target).toHaveValue("finance");
    await audit("first-open");
    await page.keyboard.press("Escape");
    await expect(change).toBeFocused();
    await page.keyboard.press("Enter");
    await expect(target).toBeFocused();
    await expect(input).toHaveValue("");
    await page.keyboard.press("Escape");
    await expect(change).toBeFocused();
    await expect(heading).toBeVisible();
    await expect(page.getByRole("link",{name:"Мои тренировки"})).toBeVisible();
    assert.deepEqual(errors,[]);
    console.log("First role action OK",engine.name(),width);
  } finally { await browser.close(); }
}

(async()=>{
  await scenario(chromium,1440);
  await scenario(webkit,320);
})().catch(error=>{console.error(error);process.exitCode=1;});
