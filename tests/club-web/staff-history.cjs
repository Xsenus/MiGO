// Run with the staff-history API and a fresh club with two people per role.
const {AxeBuilder}=require("@axe-core/playwright");
const {chromium,webkit,expect}=require("@playwright/test");
const fs=require("node:fs"),path=require("node:path"),assert=require("node:assert/strict");
const port=process.env.CLUB_TEST_PORT;
assert.match(port,/^[1-9]\d{0,4}$/);
const base="http://127.0.0.1:"+port+"/club";
const source=fs.readFileSync(process.env.CLUB_TEST_CODES,"utf8").replaceAll("\r\n","\n");
assert(source.startsWith("MiGO · "+base+"/staff\n"));
const codes=source.match(/^[a-f0-9]{24}$/gm);
assert.equal(codes.length,8);
const buttons=page=>name=>page.getByRole("button",{name,exact:true});

async function scenario(engine,width) {
  const browser=await engine.launch(engine===chromium ? {channel:"chrome"} : {});
  const errors=[];
  try {
    async function login(index) {
      const context=await browser.newContext({locale:"ru-RU",viewport:{width,height:880},
        reducedMotion:width===320 ? "reduce" : "no-preference"});
      const page=await context.newPage();
      page.setDefaultTimeout(7500);
      page.on("pageerror",e=>errors.push(e.name));
      await page.goto(base+"/staff");
      await page.getByLabel("Личный код").fill(codes[index]);
      await page.getByLabel("Личный код").press("Enter");
      await page.locator("#staff-sections").waitFor();
      return page;
    }
    async function audit(page,id) {
      await page.evaluate(()=>document.fonts.ready);
      assert(await page.evaluate(()=>[document.documentElement,...document.querySelectorAll("dialog[open]")]
        .every(el=>el.scrollWidth<=el.clientWidth+1)),id);
      if (process.env.CLUB_SCREENSHOTS)
        await page.screenshot({path:path.join(process.env.CLUB_SCREENSHOTS,"history-"+id+"-"+width+".png")});
      const {violations}=await new AxeBuilder({page}).analyze();
      assert.deepEqual(violations.map(v=>[v.id,v.nodes.map(n=>n.target)]),[],id);
    }

    const owner=await login(0);
    const button=buttons(owner);
    const settings=button("Доступ к истории");
    const dialog=owner.getByRole("dialog");
    const personal=dialog.getByRole("checkbox",{name:/Сотрудники видят свою историю/});
    const admin=dialog.getByRole("checkbox",{name:/Администраторы видят изменения/});
    const save=button("Сохранить настройки");
    await settings.press("Enter");
    await expect(personal).not.toBeChecked();
    await expect(admin).not.toBeChecked();
    await expect(save).toBeDisabled();
    await audit(owner,"default");
    await owner.keyboard.press("Escape");
    await expect(settings).toBeFocused();
    const team=owner.getByRole("region",{name:"Сотрудники"});
    const target=team.getByRole("listitem").filter({has:owner.getByRole("button",{name:/^Рабочий график · /})}).first();
    const edit=target.getByRole("button",{name:/^Рабочий график · /});
    const view=target.getByRole("button",{name:/^История · /});
    const result=team.getByRole("status");
    const monday=dialog.getByLabel("Понедельник · Начало");
    await view.press("Enter");
    await expect(dialog.getByRole("heading",{level:2})).toBeFocused();
    if (engine===chromium) await expect(dialog.getByText("Изменений пока нет.")).toBeVisible();
    else await expect(dialog.getByRole("article").first()).toContainText("Доступ восстановлен");
    await owner.keyboard.press("Escape");
    await expect(dialog).toHaveCount(0);
    await expect(view).toBeFocused();
    for (let n=0;n<13;n++) {
      await edit.press("Enter");
      await expect(dialog).toHaveAccessibleName("Рабочая неделя");
      const original=await monday.inputValue();
      await monday.selectOption(original==="10" ? "11" : "10");
      await button("Сохранить график").press("Enter");
      await expect(dialog).toHaveCount(0);
      await expect(result).toHaveText(/График сохранён/);
      await expect(result).toBeFocused();
    }
    const name=await target.locator("b").first().innerText();
    await target.getByRole("button",{name:/^Приостановить доступ/}).press("Enter");
    await button("Завершить сеансы").press("Enter");
    await team.getByRole("listitem").filter({hasText:name}).getByRole("button",{name:/^Восстановить доступ/}).press("Enter");
    await button("Вернуть доступ").press("Enter");
    await expect(result).toContainText("Доступ восстановлен");
    const historyOpener=await view.evaluateHandle(el=>el);
    await view.press("Space");
    const articles=dialog.getByRole("article");
    await expect(articles.first()).toContainText("Доступ восстановлен");
    await expect(articles.first()).toContainText("Владелец № 1");
    const closeHistory=dialog.getByRole("button",{name:"Закрыть",exact:true});
    const historyFilter=dialog.getByLabel("Что показать");
    await expect(historyFilter).toBeVisible();
    await expect(dialog.getByRole("heading",{level:2})).toBeFocused();
    await owner.keyboard.press("Tab");
    await expect(closeHistory).toBeFocused();
    await owner.keyboard.press("Tab");
    await expect(historyFilter).toBeFocused();
    await owner.keyboard.press("Shift+Tab");
    await expect(closeHistory).toBeFocused();
    await audit(owner,"access");
    await dialog.getByLabel("Что показать").selectOption({label:"Рабочий график"});
    await expect(articles).toHaveCount(12);
    await expect(articles.first()).toContainText("Понедельник");
    await expect(articles.first().locator("dt")).toHaveCount(1);
    const previous=await articles.allTextContents();
    const cursor=engine===chromium ? 3 : 16;
    const requests=[];
    const pending=Promise.withResolvers();
    const brokenContinuation=async route=>{
      const body=route.request().postDataJSON();
      assert.equal(body.action,"hours");
      assert.equal(body.role,"coach");
      assert.equal(body.person,5);
      requests.push(body.before);
      const response=await route.fetch();
      assert(response.ok());
      const data=await response.json();
      const page=data.history;
      assert.equal(page.entries[0].revision,cursor-1);
      if (requests.length===1) {
        await pending.promise;
        data.history={entries:[],more:false};
      }
      if (requests.length===2) data.history={...page,more:String(page.more)};
      await route.fulfill({response,json:data});
    };
    await owner.route("**/club/staff/history",brokenContinuation);
    await button("Показать ещё").press("Enter");
    try {
      await expect(dialog.getByRole("status")).toHaveText("Загружаем…");
      await expect(button("Показать ещё")).toBeDisabled();
      assert.deepEqual(await articles.allTextContents(),previous);
      await expect(articles.last()).toBeVisible();
    } finally {
      pending.resolve();
    }
    for (let attempt=1;attempt<=2;attempt++) {
      const alert=dialog.getByRole("alert");
      await expect(alert).toBeFocused();
      await expect(alert).toHaveText("Не удалось загрузить историю. Повторите запрос.");
      assert.deepEqual(await articles.allTextContents(),previous);
      assert.deepEqual(requests,Array(attempt).fill(cursor));
      await expect(button("Показать ещё")).toHaveCount(0);
      await owner.keyboard.press("Tab");
      await expect(button("Повторить загрузку")).toBeFocused();
      if (attempt===1) await audit(owner,"retry");
      await owner.keyboard.press("Enter");
    }
    await expect(articles.nth(12)).toBeFocused();
    assert.deepEqual(requests,[cursor,cursor,cursor]);
    await owner.unroute("**/club/staff/history",brokenContinuation);
    assert.deepEqual((await articles.allTextContents()).slice(0,12),previous);
    await expect(dialog.getByRole("alert")).toHaveCount(0);
    await expect(articles).toHaveCount(engine===chromium ? 13 : 24);
    await expect(articles.nth(12)).toBeInViewport();
    await audit(owner,"more");
    if (engine===webkit) {
      await button("Показать ещё").press("Enter");
      await expect(articles.nth(24)).toBeFocused();
    }
    await expect(button("Показать ещё")).toHaveCount(0);
    const count=cursor+10;
    await expect(articles).toHaveCount(count);
    assert.deepEqual((await articles.allTextContents()).map(text=>Number(text.match(/Версия (\d+)/)[1])),
      Array.from({length:count},(_,i)=>count+1-i));
    await expect(articles.last()).toContainText("09:00–21:00");
    await owner.keyboard.press("Escape");
    await expect(dialog).toHaveCount(0);
    await expect(view).toBeFocused();
    assert(await historyOpener.evaluate(el=>el===el.ownerDocument.activeElement));
    await historyOpener.dispose();

    let writes=0;
    await owner.route("**/club/staff/history",async route=>{
      const body=route.request().postDataJSON();
      if (body.action!=="save" || ++writes!==1) return route.continue();
      const saved=await route.fetch();
      assert(saved.ok());
      return route.fulfill({status:503,json:{error:"unavailable"}});
    });
    await settings.press("Enter");
    await personal.focus();
    await owner.keyboard.press("Space");
    await owner.keyboard.press("Tab");
    await expect(admin).toBeFocused();
    await owner.keyboard.press("Space");
    await owner.keyboard.press("Tab");
    await expect(save).toBeFocused();
    await owner.keyboard.press("Enter");
    await expect(dialog.getByRole("alert")).toBeFocused();
    await expect(save).toHaveCount(0);
    await owner.keyboard.press("Tab");
    await expect(button("Повторить загрузку")).toBeFocused();
    await audit(owner,"lost");
    await owner.keyboard.press("Enter");
    await expect(personal).toBeChecked();
    await expect(admin).toBeChecked();
    await expect(save).toBeDisabled();
    assert.equal(writes,1);
    await expect(dialog.getByRole("status")).toBeFocused();
    await owner.keyboard.press("Escape");
    const coach=await login(4);
    const self=buttons(coach)("История изменений");
    await self.press("Enter");
    const own=coach.getByRole("dialog");
    await expect(own.getByRole("article").first()).toContainText("Доступ восстановлен");
    await expect(own).not.toContainText("Владелец №");
    await own.getByLabel("Что показать").selectOption({label:"Рабочий график"});
    await expect(own.getByRole("article")).toHaveCount(12);
    await expect(own).not.toContainText("Владелец №");
    await audit(coach,"self");
    await coach.evaluate(()=>{
      Object.defineProperty(document,"hidden",{value:true,configurable:true});
      document.dispatchEvent(new Event("visibilitychange"));
    });
    await expect(own.getByRole("alert")).toBeFocused();
    await expect(own.getByRole("article")).toHaveCount(0);
    await coach.evaluate(()=>{
      Reflect.deleteProperty(document,"hidden");
      document.dispatchEvent(new Event("visibilitychange"));
    });
    await buttons(coach)("Повторить загрузку").press("Enter");
    await expect(own.getByRole("article").first()).toBeFocused();
    await coach.keyboard.press("Escape");
    await expect(self).toBeFocused();
    await self.press("Enter");
    await expect(own.getByRole("article").first()).toContainText("Доступ восстановлен");

    const manager=await login(2);
    await buttons(manager)("История изменений").press("Enter");
    const scope=manager.getByRole("dialog");
    const choose=scope.getByLabel("Что показать");
    await expect(choose.getByRole("option")).toHaveCount(3);
    await choose.focus();
    await choose.selectOption({index:1});
    await expect(scope.getByRole("article")).toHaveCount(12);
    await expect(choose).toBeFocused();
    await expect(scope).toContainText(name);
    await expect(scope).not.toContainText("Владелец №");
    await audit(manager,"admin");
    await settings.press("Enter");
    await personal.uncheck();
    await admin.uncheck();
    await save.press("Enter");
    await expect(dialog.getByRole("status")).toHaveText("Настройки истории сохранены.");
    await expect(dialog.getByRole("status")).toBeFocused();
    assert.equal(writes,2);
    await buttons(manager)("Показать ещё").press("Enter");
    await expect(scope.getByRole("alert")).toBeFocused();
    await expect(scope.getByRole("article")).toHaveCount(0);
    await expect(scope).not.toContainText(name);
    await audit(manager,"revoked");
    await coach.evaluate(()=>document.dispatchEvent(new Event("visibilitychange")));
    await expect(own.getByRole("alert")).toBeFocused();
    await expect(own.getByRole("article")).toHaveCount(0);
    await coach.keyboard.press("Escape");
    await expect(self).toHaveCount(0);
    await expect(coach.locator("#staff-sections")).toBeFocused();

    // Check each option on its own after both have been granted, then revoked.
    // Always read the saved configuration afresh before checking another role.
    const optionsSaved=async(personalOn,adminOn,total)=>{
      await expect(personal).toBeChecked({checked:personalOn});
      await expect(admin).toBeChecked({checked:adminOn});
      await save.press("Enter");
      await expect(dialog.getByRole("status")).toHaveText("Настройки истории сохранены.");
      await expect(dialog.getByRole("status")).toBeFocused();
      assert.equal(writes,total);
      await owner.keyboard.press("Escape");
      await expect(settings).toBeFocused();
      await settings.press("Enter");
      await expect(personal).toBeVisible();
      await expect(admin).toBeVisible();
      await expect(personal).toBeChecked({checked:personalOn});
      await expect(admin).toBeChecked({checked:adminOn});
      await expect(save).toBeDisabled();
    };
    const refreshRole=async page=>{
      const response=page.waitForResponse(r=>r.url()===base+"/staff/history" &&
        r.request().postDataJSON().action==="options");
      await page.reload();
      assert.equal((await response).status(),200);
      await expect(page.locator("#staff-sections")).toBeVisible();
    };
    await personal.press("Space");
    await expect(personal).toBeFocused();
    await owner.keyboard.press("Tab");
    await expect(admin).toBeFocused();
    await owner.keyboard.press("Shift+Tab");
    await expect(personal).toBeFocused();
    await optionsSaved(true,false,3);
    await audit(owner,"personal-only");
    await refreshRole(manager);
    await buttons(manager)("История изменений").press("Enter");
    await expect(scope).toContainText("Доступ к роли");
    await expect(choose).toHaveCount(0);
    await expect(scope).not.toContainText(name);
    await manager.keyboard.press("Escape");
    await refreshRole(coach);
    await self.press("Enter");
    await expect(own.getByRole("article").first()).toContainText("Доступ восстановлен");
    assert.deepEqual(await own.getByRole("option").allTextContents(),["Доступ к роли","Рабочий график"]);
    await coach.keyboard.press("Escape");

    await personal.press("Space");
    await expect(admin).not.toBeChecked();
    await dialog.getByText("Администраторы видят изменения графиков тренеров",{exact:true}).click();
    await optionsSaved(false,true,4);
    await audit(owner,"shifts-only");
    await refreshRole(manager);
    await buttons(manager)("История изменений").press("Enter");
    await expect(choose.getByRole("option")).toHaveCount(2);
    assert((await choose.getByRole("option").allTextContents()).every(t=>t.startsWith("График · ")));
    await expect(scope.getByRole("article")).toHaveCount(12);
    await expect(scope).not.toContainText("Доступ к роли");
    await expect(scope).not.toContainText("Владелец №");
    await refreshRole(coach);
    await expect(self).toHaveCount(0);
    await admin.press("Space");
    await expect(admin).toBeFocused();
    await optionsSaved(false,false,5);
    await owner.keyboard.press("Escape");
    assert.deepEqual(errors,[]);
    console.log("Staff history UI: four settings, lost save, 13 edits, self, admin, revocation and axe OK",engine.name(),width);
  } finally {await browser.close();}
}
(async()=>{
  await scenario(chromium,1440);
  await scenario(webkit,320);
})().catch(error=>{console.error(error);process.exitCode=1;});
