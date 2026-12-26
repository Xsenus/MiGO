// LocalClub only. The test receives no external channel launches and never logs access material.
const { chromium, webkit, expect } = require("@playwright/test");
const { AxeBuilder } = require("@axe-core/playwright");
const { readFileSync } = require("node:fs");
const path = require("node:path");
const assert = require("node:assert/strict");
const port = process.env.CLUB_TEST_PORT;
assert.match(port,/^[1-9]\d{0,4}$/);
const base = "http://127.0.0.1:"+port+"/club/staff";
const text = readFileSync(process.env.CLUB_TEST_CODES,"utf8").replaceAll("\r\n","\n");
assert(text.startsWith("MiGO · "+base+"\n"));
const codes = text.match(/^[a-f0-9]{24}$/gm);
assert.equal(codes?.length,9);
const button = (page,name) => page.getByRole("button",{name,exact:true});

// Compare the visible schedule of the original device and the new session.
// On a reopened fixture we also require two existing lessons on different days.
const scheduled = process.argv.includes("--scheduled");
async function coachWeek(dashboard) {
  const page = await dashboard.context().newPage();
  try {
    await page.goto(base);
    await page.getByRole("link",{name:"Мои тренировки"}).click();
    const days = page.getByRole("region",{name:"Мои смены"}).getByRole("button");
    await expect(days).toHaveCount(7);
    const result = [];
    for (const day of await days.all()) {
      await day.press("Enter");
      await expect(day).toHaveAttribute("aria-pressed","true");
      await expect(day).toBeFocused();
      const date = (await day.locator("span").first().innerText()).split(", ")[1];
      assert(date);
      await expect(page.locator("#record-heading")).toHaveText("Мои тренировки · "+date);
      const lessons = await page.getByRole("article").allInnerTexts();
      if (!lessons.length) await expect(page.getByText("На этот день записей нет.")).toBeVisible();
      for (const lesson of lessons) assert(lesson.includes(date+" · "), "lesson on a different day");
      result.push({shift:await day.innerText(), lessons});
    }
    if (scheduled) {
      const booked = result.filter(day => day.lessons.length);
      assert.equal(booked.length,2,"expected two booked days in the restored fixture");
      const numbers = booked.map(({shift,lessons})=>{
        assert.match(shift,/10:00–14:00/);
        assert.match(shift,/Занятий · 1/);
        assert.equal(lessons.length,1);
        assert.match(lessons[0],/11:00–12:00/);
        const number = lessons[0].match(/№\s*(MG-\d+)/);
        assert(number);
        return number[1];
      });
      assert.notEqual(numbers[0],numbers[1]);
    }
    return result;
  } finally { await page.close(); }
}

async function scenario(engine,width,provider) {
  const browser = await engine.launch(engine===chromium ? {channel:"chrome"} : {});
  const code = provider==="Telegram";
  const errors = [];
  try {
    async function device() {
      const ctx = await browser.newContext({locale:"ru-RU", viewport:{width,height:900},
        reducedMotion:width===320 ? "reduce" : "no-preference"});
      ctx.setDefaultTimeout(7500);
      const page = await ctx.newPage();
      page.on("pageerror", e => errors.push(e.name));
      await page.goto(base);
      await button(page,"Войти через мессенджер").waitFor();
      return page;
    }
    async function audit(page,label) {
      await page.evaluate(() => document.fonts.ready);
      assert(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth &&
        [...document.querySelectorAll("dialog[open]")].every(d => d.scrollWidth<=d.clientWidth)),label);
      if (process.env.CLUB_SCREENSHOTS)
        await page.screenshot({path:path.join(process.env.CLUB_SCREENSHOTS,"device-"+label+"-"+width+".png"),
          maskColor:"#555e55", mask:[page.locator("[data-request-number]:visible, input[name=number]:visible, input[type=password]:visible")],
          fullPage:!(await page.locator("dialog[open]").count())});
      const {violations} = await new AxeBuilder({page}).analyze();
      assert.deepEqual(violations.map(v => [v.id,v.nodes.map(n => n.target)]),[],label);
    }

    const source = await device();
    const target = await device();
    const trigger = button(target,"Войти через мессенджер");
    const link = button(source,"Мессенджеры");
    const dialog = source.getByRole("dialog");
    const personal = source.getByLabel("Личный код");
    await personal.fill(codes[8]);
    await personal.press("Enter");
    await source.getByLabel("Роль в клубе").selectOption("coach");
    await button(source,"Войти").press("Enter");
    await link.waitFor();
    const original = await coachWeek(source);
    await link.press("Enter");
    const region = dialog.getByRole("region",{name:provider});
    await region.getByRole("heading",{name:provider}).waitFor();
    if (scheduled) await expect(region.getByText("Профиль привязан",{exact:true})).toBeVisible();
    else if (await button(source,"Привязать "+provider).isVisible()) {
      await button(source,"Привязать "+provider).click();
      await button(source,"Подтвердить "+provider).click();
    }
    const expand = region.locator("summary");
    await expand.press("Enter");
    const input = region.getByLabel("Номер запроса из другого окна");
    const approve = button(region,"Подтвердить вход");
    await input.fill("123");
    await approve.press("Enter");
    await expect(input).toBeFocused();
    await expect(region.getByRole("alert")).toContainText("восемь");
    await audit(source,"approve");
    const ask = button(target,"Получить номер");
    const method = target.getByLabel("Мессенджер и роль");
    const number = target.locator("[data-request-number]");
    const alert = target.getByRole("main").getByRole("alert");
    const complete = button(target,"Войти в кабинет");
    const field = target.getByLabel("Личный код");
    async function choose() {
      await trigger.press("Enter");
      await expect(target.locator("#device-title")).toBeFocused();
      await expect(method.locator("option")).toHaveText(["MAX · Тренер","Telegram · Тренер"]);
      await method.selectOption({label:provider+" · Тренер"});
    }
    async function begin() {
      await ask.press("Enter");
      await number.waitFor();
      await expect(target.locator("#device-title")).toBeFocused();
      await expect(field).toHaveCount(code ? 1 : 0);
      return (await number.innerText()).replace(/\s/g,"");
    }
    await choose();
    await button(target,"Вернуться к личному коду").press("Enter");
    await expect(field).toBeFocused();
    await choose();
    await audit(target,"choose");
    await target.route(base+"/channel",route=>route.fulfill({status:503,json:{error:"unavailable"}}),{times:1});
    await ask.press("Enter");
    await expect(alert).toBeFocused();
    await expect(method).toHaveValue(code ? "1" : "0");
    const cancelled = await begin();
    await button(target,"Отменить запрос").press("Enter");
    await expect(field).toBeFocused();
    await input.fill(cancelled);
    await approve.press("Enter");
    await expect(region.getByRole("alert")).toContainText("Номер не подходит");
    await choose();
    let pending = await begin();
    await audit(target,"request");
    if (code) await field.fill(codes[8]);
    await complete.press("Enter");
    await expect(alert).toContainText("Подтверждения пока нет");
    await expect(alert).toBeFocused();

    async function allow() {
      await input.fill(pending);
      await approve.press("Enter");
      await expect(region.getByRole("status")).toHaveCount(1);
      await expect(region.getByRole("status")).toContainText("Вход подтверждён");
      await expect(region.getByRole("status")).toBeFocused();
    }
    await allow();
    const other = await device();
    // Knowing a request number alone does not establish a session on another browser.
    const rejected = await other.request.post(base+"/channel",{
      headers:{Origin:new URL(base).origin,"X-Club-Operation":"login","X-Club-Pair":pending},
      data:{action:"login",assignment:"coach"},
    });
    assert.equal(rejected.status(),409);
    assert.deepEqual(await rejected.json(),{error:"stale"});
    if (code) {
      await field.fill(codes[0]);
      await complete.press("Enter");
      await expect(alert).toContainText("Проверьте личный код");
      pending = await begin();
      await allow();
      await field.fill(codes[8]);
    } else {
      // Keep the new HttpOnly cookie while losing the response body.
      await target.route(base+"/channel",async route=>{
        const reply = await route.fetch();
        assert.equal(reply.status(),200);
        await route.fulfill({response:reply,body:"{"});
      },{times:1});
    }
    await complete.press("Enter");
    if (!code) {
      await expect(alert).toContainText("Ответ не получен");
      await button(target,"Проверить вход").press("Enter");
    }
    await target.getByRole("link",{name:"Мои тренировки"}).waitFor();
    await expect(target.getByRole("link",{name:"Сверка платежей"})).toHaveCount(0);
    await expect(target.getByRole("heading",{level:1})).toContainText(require("./linked-roster.json").people[0].name);
    await audit(target,"signed");
    assert.deepEqual(await coachWeek(target),original);
    if (process.argv.includes("--end-other")) {
      await source.keyboard.press("Escape");
      await expect(link).toBeFocused();
      const start=button(source,"Мои сеансы");
      await button(target,"Мои сеансы").press("Enter");
      await target.getByRole("dialog").getByRole("button",{name:/^Завершить сеанс /}).waitFor();
      const current=await target.getByRole("dialog").locator("bdi").first().innerText();
      await target.keyboard.press("Escape");
      await start.press("Enter");
      const selected=button(dialog,"Завершить сеанс "+current);
      await selected.waitFor();
      await expect(dialog.getByRole("listitem").filter({hasText:current})).toContainText(provider);
      await audit(source,"sessions");
      await selected.press("Enter");
      await expect(dialog.locator("#end-code")).toBeFocused();
      await expect(dialog).toContainText(provider);
      await expect(dialog).toContainText(current);
      await audit(source,"confirm");
      await dialog.locator("#end-code").fill(codes[8]);
      await button(dialog,"Завершить сеанс").press("Enter");
      await dialog.getByText("Сеанс "+current+" больше не активен.").waitFor();
      await dialog.getByText("Других активных сеансов нет.").waitFor();
      await audit(source,"closed");
      await target.reload();
      await trigger.waitFor();
      await source.keyboard.press("Escape");
      await expect(start).toBeFocused();
    } else {
      await button(target,"Выйти").press("Enter");
      await trigger.waitFor();
      await source.keyboard.press("Escape");
      await expect(link).toBeFocused();
    }
    await source.reload();
    await link.waitFor();
    assert.deepEqual(await coachWeek(source),original);
    if (process.argv.includes("--end-other")) {
      await button(source,"Выйти").press("Enter");
      await button(source,"Войти через мессенджер").waitFor();
      console.log("Closed matching other session, same coach week OK",width);
    }
    assert.deepEqual(errors,[]);
    console.log("Staff browser pairing OK",engine.name(),width,provider,code?"code":"linked");
  } finally { await browser.close(); }
}

(async()=>{
  await scenario(chromium,1440,"MAX");
  await scenario(webkit,320,"Telegram");
})().catch(error=>{
  console.error(error.name,String(error.message).split("Call log:")[0].slice(0,200).replace(/[a-f0-9]{8,}/gi,"…"),
    error.stack?.split("\n").filter(l=>l.includes("device-login.cjs")).slice(-2));
  process.exitCode=1;
});
