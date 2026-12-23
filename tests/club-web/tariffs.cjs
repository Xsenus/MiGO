// Run against an isolated, freshly initialized LocalClub. End each scenario at the default policy.
const { chromium, webkit, expect } = require("@playwright/test");
const { AxeBuilder } = require("@axe-core/playwright");
const assert = require("node:assert/strict");
const path = require("node:path");
const port = process.env.CLUB_TEST_PORT || "3137";
assert.match(port,/^[1-9]\d{0,4}$/);
const base = "http://127.0.0.1:" + port + "/club";
const button = (page,name) => page.getByRole("button",{name,exact:true});
const ready = page => page.locator("[data-rates-ready]").waitFor();
const status = page => page.getByRole("status");
const rows = page => page.getByRole("region",{name:"Особые тарифы"}).getByRole("listitem");

async function scenario(engine,width) {
  const browser = await engine.launch(engine===chromium ? {channel:"chrome"} : {});
  try {
    const ctx = await browser.newContext({locale:"ru-RU",viewport:{width,height:900},
      reducedMotion:width===320 ? "reduce" : "no-preference"});
    ctx.setDefaultTimeout(7000);
    const owner=await ctx.newPage(), admin=await ctx.newPage();
    const errors=[];
    for (const p of [owner,admin]) p.on("pageerror",error=>errors.push(error.message));
    async function capture(page,label) {
      if (process.env.CLUB_SCREENSHOTS)
        await page.screenshot({path:path.join(process.env.CLUB_SCREENSHOTS,"rates-"+label+"-"+width+".png"),fullPage:true});
      assert(await page.evaluate(()=>document.documentElement.scrollWidth<=innerWidth),label);
      const {violations}=await new AxeBuilder({page}).analyze();
      assert.deepEqual(violations.map(v=>[v.id,v.nodes.map(n=>n.target)]),[],label);
    }
    await owner.goto(base+"/settings");
    await owner.getByRole("link",{name:"Тарифы",exact:true}).click();
    await ready(owner);
    await admin.goto(base+"/tariffs");
    await ready(admin);
    await admin.locator("select[name=role]").selectOption("admin");
    await expect(admin.getByText(/Доступен только просмотр/)).toBeVisible();
    await expect(button(admin,"Добавить тариф")).toHaveCount(0);
    const grant=owner.locator("[name=admin]"), today=owner.locator("[name=today]");
    const save=button(owner,"Сохранить настройки");
    await grant.focus();
    await grant.press("Space");
    await save.press("Enter");
    await expect(status(owner)).toContainText("Настройки сохранены");
    await expect(status(owner)).toBeFocused();
    await button(admin,"Обновить").click();
    const amount=admin.locator("[name=amount]");
    await admin.locator("[name=court]").selectOption("2");
    await admin.locator("[name=start]").selectOption("16");
    await admin.locator("[name=end]").selectOption("18");
    await amount.fill("1575,50");
    await admin.locator("[name=coach]").fill("625");
    const add=button(admin,"Добавить тариф");
    // Discard the first successful response after the real server write.
    let first;
    await admin.route("**/club/tariffs/data",async route=>{
      first=route.request().postDataJSON();
      const committed=await route.fetch();
      assert.equal(committed.status(),200);
      await route.abort("failed");
    },{times:1});
    await add.press("Enter");
    await expect(status(admin)).toContainText("Ответ не получен");
    await expect(amount).toHaveValue("1575,50");
    await capture(admin,"lost");
    const [retry]=await Promise.all([
      admin.waitForRequest(r=>r.url().endsWith("/tariffs/data")),button(admin,"Повторить").press("Enter")
    ]);
    assert.deepEqual(retry.postDataJSON(),first);
    await expect(status(admin)).toContainText("Тариф добавлен");
    await expect(rows(admin)).toHaveCount(1);
    const calendar=await ctx.request.post(base+"/gateway",{headers:{Origin:new URL(base).origin},data:{actor:"player"}});
    assert.equal(calendar.status(),200);
    const quote=(await calendar.json()).calendar.slots.find(s=>s.start==="17:00" && s.court===2 && s.date===first.band.from);
    assert.deepEqual([quote.price,quote.coachedPrice],[157550,220050]);
    await owner.locator("[name=amount]").fill("999999,99");
    await button(owner,"Добавить тариф").press("Enter");
    await expect(status(owner)).toContainText("Список изменился");
    await button(owner,"Обновить тарифы").press("Enter");
    await expect(rows(owner)).toHaveCount(1);
    await expect(owner.locator("[name=amount]")).toHaveValue("999999,99");
    await button(owner,"Добавить тариф").press("Enter");
    await expect(status(owner)).toContainText("уже действует другой тариф");
    await expect(status(owner)).toBeFocused();
    await capture(owner,"overlap");
    await grant.uncheck();
    await today.check();
    await save.click();
    await expect(status(owner)).toContainText("Настройки сохранены");
    await expect(owner.getByText(/Можно начать сегодня/)).toBeVisible();
    await button(admin,"Завершить").click();
    await button(admin,"Подтвердить завершение").click();
    await expect(status(admin)).toContainText("Доступ изменился");
    await button(admin,"Обновить тарифы").click();
    await expect(admin.getByText(/Доступен только просмотр/)).toBeVisible();
    await expect(rows(admin)).toHaveCount(1);
    await button(owner,"Изменить цену").press("Enter");
    const edit = owner.getByRole("form",{name:"Изменить цену"});
    await expect(edit.locator("[name=amount]")).toHaveValue("1575.5");
    await edit.locator("[name=amount]").fill("1400,99");
    await edit.locator("[name=coach]").fill("0");
    await capture(owner,"reprice");
    await button(owner,"Сохранить цену").press("Enter");
    await expect(status(owner)).toContainText("Цена изменена");
    await expect(rows(owner)).toHaveCount(1);
    await expect(rows(owner)).toContainText(/1\s?400,99/);
    const updated=await ctx.request.post(base+"/gateway",{headers:{Origin:new URL(base).origin},data:{actor:"player"}});
    assert.equal(updated.status(),200);
    const latest=(await updated.json()).calendar.slots.find(s=>s.start==="17:00" && s.court===2 && s.date===first.band.from);
    assert.deepEqual([latest.price,latest.coachedPrice],[140099,140099]);
    await owner.locator("summary").press("Enter");
    const lastChange = owner.locator('details ol > li:first-child');
    await expect(lastChange).toContainText('Цена изменена');
    await expect(lastChange.getByText(/Было 1\s?575,50?\s?₽\/ч · тренер \+625\s?₽/)).toBeVisible();
    await button(owner,"Завершить").click();
    await capture(owner,"stop");
    await button(owner,"Подтвердить завершение").press("Enter");
    await expect(status(owner)).toContainText("Тариф завершён");
    await expect(rows(owner)).toHaveCount(0);
    await today.uncheck();
    await save.click();
    await expect(status(owner)).toContainText("Настройки сохранены");
    assert.deepEqual(errors,[]);
    console.log(engine.name(),width,"tariffs, stale tabs, grant, lost reply, retry, prices, revoke and axe OK");
  } finally { await browser.close(); }
}

(async()=>{
  await scenario(chromium,320);
  await scenario(webkit,1440);
})().catch(err=>{console.error(err);process.exitCode=1;});
