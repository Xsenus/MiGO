// Dedicated saved synthetic club, initially code-only, with linked-roster.json.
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
const button = (p,name)=>p.getByRole("button",{name,exact:true});
const title = "Вход сотрудников";
const settings = base+"/channel/settings";

async function scenario(browserType,width) {
  const browser = await browserType.launch(browserType===chromium ? {channel:"chrome"} : {});
  const errors = [];
  try {
    async function device(index) {
      const ctx = await browser.newContext({locale:"ru-RU",viewport:{width,height:900},
        reducedMotion:width===320 ? "reduce":"no-preference"});
      ctx.setDefaultTimeout(7500);
      const page = await ctx.newPage();
      page.on("pageerror",e=>errors.push(e.name));
      const methods = page.waitForResponse(r=>r.url()===settings);
      await page.goto(base);
      await methods;
      await page.getByLabel("Личный код").waitFor();
      if (index!==undefined) {
        await page.getByLabel("Личный код").fill(codes[index]);
        await button(page,"Войти").press("Enter");
        await button(page,"Выйти").waitFor();
      }
      return page;
    }
    const a=await device(0), b=await device(1), admin=await device(2);
    await expect(button(admin,title)).toHaveCount(0);
    const dialog=a.getByRole("dialog");
    const trigger=button(a,title);
    const save=button(dialog,"Сохранить правила");
    const review=button(dialog,"Проверить изменения");
    const field=(p,name)=>p.getByRole("combobox",{name,exact:true});
    const max=field(a,"MAX · Тренер"), telegram=field(a,"Telegram · Тренер");
    const alert=dialog.getByRole("alert"), status=dialog.getByRole("status");
    let writes=0;
    a.on("request",r=>{if(r.url()===settings && r.postDataJSON().action==="save") writes++;});
    async function audit(label) {
      await a.evaluate(()=>document.fonts.ready);
      await a.evaluate(()=>Promise.all(document.getAnimations().filter(x=>x.playState==="running" &&
        x.effect.getTiming().iterations===1).map(x=>x.finished.catch(()=>{}))));
      assert(await dialog.evaluate(el=>el.scrollWidth<=el.clientWidth && document.documentElement.scrollWidth<=innerWidth &&
        [...el.querySelectorAll("button,select")].every(e=>e.offsetHeight>=44 && e.scrollWidth<=e.clientWidth+1)),label);
      if (process.env.CLUB_SCREENSHOTS)
        await a.screenshot({path:path.join(process.env.CLUB_SCREENSHOTS,"policy-"+label+"-"+width+".png")});
      const {violations}=await new AxeBuilder({page:a}).analyze();
      assert.deepEqual(violations.map(v=>[v.id,v.nodes.map(n=>n.target)]),[],label);
    }
    await a.route(settings,route=>route.fulfill({status:503,json:{error:"unavailable"}}),{times:1});
    await trigger.press("Enter");
    await expect(alert).toBeFocused();
    await audit("retry");
    await button(dialog,"Проверить настройки").press("Enter");
    await expect(max).toHaveValue("off");
    await expect(dialog.getByRole("combobox")).toHaveCount(8);
    await expect(review).toBeDisabled();
    await max.focus();
    await max.selectOption("linked");
    await expect(max).toBeFocused();
    await a.keyboard.press("Escape");
    await expect(dialog.getByRole("heading")).toContainText("Закрыть без сохранения");
    await a.keyboard.press("Escape");
    await expect(max).toHaveValue("linked");
    await telegram.selectOption("code");
    await audit("choice");

    // The second owner changes an unrelated role and, on mobile, the same
    // field. Reconciliation must show both values before any further write.
    await button(b,title).press("Enter");
    await field(b,"MAX · Администратор").selectOption("code");
    if (browserType===webkit) await field(b,"MAX · Тренер").selectOption("code");
    await button(b,"Проверить изменения").press("Enter");
    await button(b,"Сохранить правила").press("Enter");
    await expect(b.getByRole("dialog").getByRole("status")).toContainText("сохранены");
    await a.bringToFront();
    await review.press("Enter");
    await expect(dialog.getByRole("heading")).toBeFocused();
    await save.press("Enter");
    await expect(alert).toContainText("Другой владелец");
    await button(dialog,"Проверить настройки").press("Enter");
    await expect(alert).toContainText("Сравните");
    await expect(alert).toBeFocused();
    await expect(alert).toBeInViewport({ratio:1});
    const conflicting=dialog.getByRole("listitem").filter({hasText:"MAX · Тренер"});
    await expect(conflicting).toHaveCount(1);
    const previous=browserType===webkit ? "С личным кодом" : "Выключен";
    await expect(conflicting).toContainText("В клубе — "+previous+". Ваш выбор — Без повтора кода.");
    await audit("conflict");
    await button(dialog,"Совместить изменения").press("Enter");
    await expect(max).toHaveValue("linked");
    await expect(telegram).toHaveValue("code");
    await expect(field(a,"MAX · Администратор")).toHaveValue("code");
    await field(a,"MAX · Администратор").selectOption("off");
    await review.press("Enter");
    assert.equal(writes,1);
    await expect(dialog.getByRole("listitem")).toHaveCount(3);
    await expect(conflicting).toContainText(previous+" → Без повтора кода");
    await audit("review");
    await a.route(settings,async route=>{
      if (route.request().postDataJSON().action!=="save") return route.continue();
      const reply=await route.fetch();
      assert.equal(reply.status(),200);
      await route.fulfill({response:reply,body:"{"});
    });
    await save.press("Enter");
    await expect(alert).toContainText("Ответ не получен");
    await expect(alert).toBeFocused();
    await button(dialog,"Проверить настройки").press("Enter");
    await expect(status).toContainText("уже действуют");
    await expect(status).toBeFocused();
    await expect(status).toBeInViewport({ratio:1});
    await expect(review).toBeDisabled();
    assert.equal(writes,2);
    await audit("saved");
    await a.unroute(settings);
    await button(dialog,"Закрыть").press("Enter");
    await expect(trigger).toBeFocused();
    await expect(trigger).toBeInViewport({ratio:1});
    const visitor=await device();
    await button(visitor,"Войти через мессенджер").press("Enter");
    await expect(visitor.getByLabel("Мессенджер и роль").locator("option"))
      .toHaveText(["MAX · Тренер","Telegram · Тренер"]);
    if (browserType===chromium) {
      await trigger.press("Enter");
      await max.selectOption("off");
      await telegram.selectOption("off");
      await review.press("Enter");
      await expect(dialog).toContainText("только личный код");
      await save.press("Enter");
      await expect(status).toContainText("сохранены");
      const codeOnly=await device();
      await expect(button(codeOnly,"Войти через мессенджер")).toHaveCount(0);
      await visitor.bringToFront();
      await visitor.evaluate(()=>window.dispatchEvent(new Event("focus")));
      const changed = visitor.getByRole("main").getByRole("alert");
      await expect(changed).toContainText("Клуб изменил правила");
      await expect(changed).toBeFocused();
      await button(visitor,"Вернуться к личному коду").press("Enter");
      await expect(visitor.getByLabel("Личный код")).toBeFocused();
      await expect(button(visitor,"Войти через мессенджер")).toHaveCount(0);
    }
    assert.deepEqual(errors,[]);
    console.log("Owner login settings, conflict, preservation, recovery, keyboard and axe OK",browserType.name(),width);
  } finally { await browser.close(); }
}

(async()=>{
  await scenario(chromium,1440);
  await scenario(webkit,320);
})().catch(err=>{console.error(err.message.slice(0,800));process.exitCode=1;});
