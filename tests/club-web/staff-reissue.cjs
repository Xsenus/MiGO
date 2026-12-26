// Destructive to two generated test codes. Only use the throwaway club below.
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
const roster = require("./linked-roster.json");
const endpoint = base+"/reissue";
assert(process.argv.includes("--disposable"),"Use a disposable linked-roster.json installation");

// The coach inspects one particular session before the owner replaces the
// code. Both cancelled choices must leave every session for reissue to end.
async function inspectSessions(coach) {
  const panel=coach.getByRole("dialog");
  const rows=panel.getByRole("listitem");
  const details=scope=>scope.locator("strong, time").evaluateAll(nodes=>
    nodes.map(node=>[node.innerText,node.getAttribute("datetime")]));
  const actions=[];
  coach.on("request",r=>{
    if (r.url()===base+"/devices") actions.push(r.postDataJSON().action);
  });
  await button(coach,"Мои сеансы").press("Enter");
  await expect(rows).toHaveCount(2);
  const first=await details(rows.first());
  const selected=await details(rows.last());
  assert.equal(selected.length,3);
  assert.notEqual(first[0][0],selected[0][0]);
  const label=await rows.last().locator("bdi").innerText();
  const opener=button(panel,"Завершить сеанс "+label);
  for (const escape of [true,false]) {
    await opener.press("Enter");
    await expect(panel.locator("#end-code")).toBeFocused();
    await expect(panel.getByRole("heading",{name:"Завершить сеанс?"})).toBeVisible();
    assert.deepEqual(await details(panel.locator("form")),selected);
    if (escape) await coach.keyboard.press("Escape");
    else await button(panel,"Отмена").press("Enter");
    await expect(opener).toBeFocused();
    await expect(opener).toBeInViewport();
    assert.deepEqual(await details(rows.first()),first);
    assert.deepEqual(await details(rows.last()),selected);
  }
  await coach.keyboard.press("Escape");
  await expect(button(coach,"Мои сеансы")).toBeFocused();
  assert.deepEqual(actions,["list"]);
}

async function scenario(engine,width) {
  const browser=await engine.launch(engine===chromium ? {channel:"chrome"} : {});
  try {
    async function signIn(index,role) {
      const ctx=await browser.newContext({locale:"ru-RU",viewport:{width,height:820},
        reducedMotion:width===320 ? "reduce" : "no-preference"});
      ctx.setDefaultTimeout(12000);
      const page=await ctx.newPage();
      await page.goto(base);
      await page.locator("#staff-code").fill(codes[index]);
      await button(page,"Войти").click();
      if (role) {
        await expect(page.locator("#login-assignment")).toBeFocused();
        await page.locator("#login-assignment").selectOption(role);
        await button(page,"Войти").click();
      }
      await button(page,"Выйти").waitFor();
      return page;
    }
    const p=await signIn(0);
    const coach=await signIn(8,"coach");
    const finance=await signIn(8,"finance");
    const more=[await signIn(8,"coach"),await signIn(8,"coach")];
    await inspectSessions(coach);
    const dialog=p.getByRole("dialog");
    const open=button(p,"Перевыпустить код · "+roster.people[0].name+" · Тренер");
    const field=dialog.locator("#reissue-code");
    const verify=dialog.getByRole("checkbox");
    const submit=button(dialog,"Выдать новый код");
    const errors=[];
    let writes=0;
    p.on("pageerror",error=>errors.push(error.name));
    p.on("request",r=>{if(r.url()===endpoint && r.postDataJSON().action==="issue") writes++;});
    async function audit(label) {
      await p.evaluate(()=>document.fonts.ready);
      assert(await dialog.evaluate(el=>el.scrollWidth<=el.clientWidth &&
        document.documentElement.scrollWidth<=innerWidth &&
        [...el.querySelectorAll("button,label:has(input)")].every(b=>b.offsetHeight>=44) &&
        el.contains(document.activeElement)));
      if (process.env.CLUB_SCREENSHOTS)
        await p.screenshot({path:path.join(process.env.CLUB_SCREENSHOTS,"reissue-"+label+"-"+width+".png"),
          maskColor:"#505954",mask:[p.locator("input[type=password]:visible, [translate=no]:visible")]});
      const {violations}=await new AxeBuilder({page:p}).analyze();
      assert.deepEqual(violations.map(v=>v.id),[]);
    }
    await p.route(endpoint,route=>route.fulfill({status:503,body:""}),{times:1});
    await open.press("Enter");
    await dialog.getByText(/Список ролей не загрузился/).waitFor();
    await expect(dialog.getByRole("heading")).toBeFocused();
    await button(dialog,"Повторить").click();
    await field.waitFor();
    await expect(dialog.getByRole("heading")).toBeFocused();
    await expect(dialog.getByText(roster.people[0].name,{exact:true})).toBeVisible();
    await expect(dialog.locator("form b")).toHaveText(["Тренер","Финансы"]);
    await expect(verify).not.toBeChecked();
    await expect(field).toBeEmpty();
    await audit("review");
    await submit.press("Enter");
    assert.equal(writes,0);
    await p.keyboard.press("Escape");
    await expect(open).toBeFocused();
    // Focus the checkbox as soon as the review arrives. A late focus effect
    // must not redirect Space. Locator.press() would hide that by refocusing it.
    await p.evaluate(()=>{
      const observer=new MutationObserver(()=>{
        const box=document.querySelector('dialog[open] [name="verified"]:enabled');
        if(!box) return;
        observer.disconnect();
        box.focus();
      });
      observer.observe(document.body,{subtree:true,childList:true,attributes:true});
    });
    await open.press("Enter");
    await verify.waitFor();
    await p.evaluate(()=>new Promise(resolve=>requestAnimationFrame(()=>requestAnimationFrame(resolve))));
    await expect(verify).toBeFocused();
    await p.keyboard.press("Space");
    await expect(verify).toBeChecked();
    assert.equal(writes,0);
    await field.fill(codes[4]);
    await submit.press("Enter");
    await dialog.getByText(/Код владельца не подошёл/).waitFor();
    await expect(field).toBeFocused();
    assert(await field.evaluate(e=>!e.value));
    await field.fill(codes[0]);
    await submit.press("Enter");
    await button(dialog,"Показать код").waitFor();
    await expect(dialog.locator("[translate=no]")).toHaveCount(0);
    await audit("issued");
    await button(dialog,"Показать код").click();
    const replacement=await dialog.locator("[translate=no]").innerText();
    assert(/^[a-f0-9]{24}$/.test(replacement) && !codes.includes(replacement));
    assert(!p.url().includes(replacement));
    await p.keyboard.press("Escape");
    await button(dialog,"Вернуться к выдаче").click();
    assert(!(await dialog.innerText()).includes(replacement));
    await button(dialog,"Закрыть").click();
    await button(dialog,"Закрыть и скрыть").click();
    await expect(open).toBeFocused();
    assert.equal(writes,2);
    for(const device of [coach,finance,...more]) {
      await device.reload();
      await device.locator("#staff-code").waitFor();
    }
    await coach.locator("#staff-code").fill(codes[8]);
    await button(coach,"Войти").press("Enter");
    await coach.getByText(/Код не подошёл/).waitFor();
    codes[8]=replacement;
    const refreshed=await signIn(8,"finance");
    await refreshed.getByRole("link",{name:"Сверка платежей"}).waitFor();
    await button(refreshed,"Выйти").press("Enter");
    await refreshed.locator("#staff-code").waitFor();
    const other=button(p,"Перевыпустить код · "+roster.admin[1]+" · Администратор");
    await other.press("Enter");
    await field.waitFor();
    await expect(dialog.getByRole("heading")).toBeFocused();
    await verify.press("Space");
    await expect(verify).toBeChecked();
    await field.fill(codes[0]);
    await p.route(endpoint,async route=>{
      const response=await route.fetch();
      assert.equal(response.status(),200);
      await route.fulfill({status:200,body:"{"});
    },{times:1});
    await submit.press("Enter");
    await expect(dialog.getByRole("heading",{name:"Проверка результата"})).toBeFocused();
    const read=p.waitForResponse(r=>r.url()===endpoint && r.request().postDataJSON().action==="preview");
    await button(dialog,"Проверить состояние").click();
    assert.equal((await read).status(),200);
    await dialog.getByText(/Данные изменились/).waitFor();
    await expect(verify).not.toBeChecked();
    assert(await field.evaluate(e=>!e.value));
    await audit("lost");
    await button(dialog,"Отмена").press("Enter");
    await expect(other).toBeFocused();
    assert.equal(writes,3);
    await button(p,"Выйти").press("Enter");
    await p.locator("#staff-code").waitFor();
    assert.deepEqual(errors,[]);
    console.log(engine.name(),width,"selected session, both cancellations, owner review, four sessions, two assignments, restart of access, lost response and axe OK");
  } finally { await browser.close(); }
}

(async()=>{
  await scenario(chromium,1440);
  await scenario(webkit,320);
})().catch(error=>{
  console.error(error.name,String(error.message).split("\n").slice(0,4).join(" ").replace(/[a-f0-9]{12,}/gi,"…"),
    error.stack?.split("\n").filter(l=>l.includes("staff-reissue.cjs")).slice(-2));
  process.exitCode=1;
});
