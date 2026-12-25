// Start with an unused synthetic --channel-links club and linked-roster.json.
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
  const errors = [];
  async function open(employee) {
    const context = await browser.newContext({locale:"ru-RU", viewport:{width, height:850},
      reducedMotion:width===320 ? "reduce" : "no-preference"});
    context.setDefaultTimeout(7500);
    const page = await context.newPage();
    page.on("pageerror", e => errors.push(e.name));
    const button = name => page.getByRole("button", {name,exact:true});
    const dialog = page.getByRole("dialog",{name:"Мессенджеры"});
    const status = dialog.getByRole("status");
    const input = page.getByLabel("Личный код");
    await page.goto(base);
    await page.bringToFront();
    await input.fill(codes[employee ? 8 : 0]);
    await input.press("Enter");
    if (employee) {
      const role = page.getByLabel("Роль в клубе");
      await expect(role).toBeFocused();
      await role.selectOption(assignment);
      await expect(role).toHaveValue(assignment);
      await page.keyboard.press("Tab");
      await expect(button("Войти")).toBeFocused();
      await page.keyboard.press("Enter");
    }
    await button("Мессенджеры").waitFor();
    await button("Мессенджеры").press("Enter");
    await button("Привязать MAX").waitFor();
    return {page,button,dialog,status};
  }
  async function audit(page,label) {
    await page.evaluate(() => document.fonts.ready);
    assert(await page.evaluate(() => {
      const d = document.querySelector("dialog[open]");
      return document.documentElement.scrollWidth <= innerWidth && d.scrollWidth <= d.clientWidth &&
        [...d.querySelectorAll("button,input")].every(b => b.offsetHeight >= 44 && b.offsetWidth >= 44);
    }),label);
    if (process.env.CLUB_SCREENSHOTS)
      await page.screenshot({path:path.join(process.env.CLUB_SCREENSHOTS,"removal-"+label+"-"+width+".png")});
    const {violations} = await new AxeBuilder({page}).analyze();
    assert.deepEqual(violations.map(v => [v.id,v.nodes.map(n => n.target)]),[],label);
  }
  try {
    const owner = await open(false);
    const deny = owner.button("Запретить для всех");
    await deny.waitFor();
    await audit(owner.page,"rule");
    await deny.press("Enter");
    await expect(owner.dialog.getByRole("heading",{level:3})).toBeFocused();
    await owner.button("Отмена").press("Enter");
    await expect(deny).toBeFocused();

    const {page,button,dialog,status} = await open(true);
    const remove = button("Отключить MAX");
    const retry = button("Проверить статус");
    const code = dialog.getByLabel("Личный код");
    const submit = button("Подтвердить отключение");
    const attach = async () => {
      await button("Привязать MAX").press("Enter");
      await expect(status).toContainText("Подтвердите привязку MAX");
      await expect(status).toBeFocused();
      await page.keyboard.press("Tab");
      await expect(button("Подтвердить MAX")).toBeFocused();
      await page.keyboard.press("Enter");
      await expect(status).toContainText("профиль MAX привязан");
      await expect(status).toBeFocused();
      await remove.waitFor();
    };
    await expect(dialog).toContainText(require("./linked-roster.json").people[0].name);
    await expect(button("Запретить для всех")).toHaveCount(0);
    await attach();
    await remove.press("Enter");
    await expect(code).toBeFocused();
    await code.fill("cancelled");
    await page.keyboard.press("Escape");
    await expect(remove).toBeFocused();
    await remove.press("Enter");
    await expect(code).toBeFocused();
    await expect(code).toHaveValue("");
    await audit(page,"prompt");
    if (width===1440) {
      for (const w of [390,768]) {
        await page.setViewportSize({width:w,height:820});
        await audit(page,"prompt-at-"+w);
      }
      await page.setViewportSize({width,height:850});
    } else assert.equal(await dialog.evaluate(el => getComputedStyle(el).animationName),"none");
    await code.fill("wrong");
    await submit.press("Enter");
    await expect(dialog.getByRole("alert")).toContainText("Код не подошёл");
    await expect(code).toBeFocused();
    await audit(page,"error");

    await owner.page.bringToFront();
    await deny.press("Enter");
    await audit(owner.page,"confirm");
    await expect(owner.dialog.getByRole("heading",{level:3})).toBeFocused();
    await owner.button("Запретить отключение").press("Enter");
    await expect(owner.status).toBeFocused();
    await expect(owner.status).toContainText("запрещено");
    await page.bringToFront();
    await code.fill(codes[8]);
    await code.press("Enter");
    await expect(dialog.getByRole("alert")).toContainText("правило клуба изменились");
    await expect(retry).toBeFocused();
    await retry.press("Enter");
    await expect(dialog).toContainText("Клуб запретил");
    await expect(dialog).toContainText("Профиль привязан");
    await expect(remove).toHaveCount(0);
    await audit(page,"blocked");
    await owner.page.bringToFront();
    await owner.button("Разрешить для всех").press("Enter");
    await expect(owner.dialog.getByRole("heading",{level:3})).toBeFocused();
    await owner.button("Разрешить отключение").press("Enter");
    await expect(owner.status).toContainText("по личному коду");
    await page.bringToFront();
    await retry.press("Enter");
    await expect(status).toBeFocused();
    await remove.press("Enter");
    await expect(code).toBeFocused();
    await expect(code).toHaveValue("");
    await code.fill(codes[8]);
    const began = Date.now();
    await code.press("Enter");
    await expect(status).toContainText("MAX отключён");
    await expect(status).toBeFocused();
    const elapsed = Date.now()-began;
    await audit(page,"success");
    await attach();
    await remove.press("Enter");
    await expect(code).toBeFocused();
    await code.fill(codes[8]);
    const actions = [];
    await page.route(base+"/links",async route => {
      const action = route.request().postDataJSON().action;
      actions.push(action);
      if (action !== "remove") return route.continue();
      const response = await route.fetch();
      if (response.ok() && !(await response.json()).channels[0].confirmed) actions.push("committed");
      await route.abort("failed");
    });
    await submit.press("Enter");
    await expect(dialog.getByRole("alert")).toContainText("Нет ответа");
    await expect(retry).toBeFocused();
    await retry.press("Enter");
    await button("Привязать MAX").waitFor();
    assert.deepEqual(actions,["remove","committed","status"]);
    await button("Закрыть").press("Enter");
    await expect(button("Мессенджеры")).toBeFocused();
    assert.deepEqual(errors,[]);
    console.log(engine.name(),width,"policy, stale dialog, code, relink, lost reply, focus and axe OK. Remove ms",elapsed);
  } finally { await browser.close(); }
}

(async () => {
  await scenario(chromium,1440,"coach");
  await scenario(webkit,320,"finance");
})().catch(err => {console.error(err); process.exitCode = 1;});
