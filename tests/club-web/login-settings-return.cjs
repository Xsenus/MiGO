// Fresh synthetic --channel-links club with linked-roster.json, default rules.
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
const roster = require("./linked-roster.json");

async function scenario(engine,width) {
  const browser = await engine.launch(engine===chromium ? {channel:"chrome"} : {});
  try {
    const owner=await browser.newPage({locale:"ru-RU"});
    const context=await browser.newContext({locale:"ru-RU",viewport:{width,height:820},
      reducedMotion:width===320 ? "reduce":"no-preference"});
    const editor=await context.newPage();
    owner.setDefaultTimeout(7500);
    editor.setDefaultTimeout(7500);
    const errors=[],prompts=[];
    let writes=0;
    editor.on("pageerror",error=>errors.push(error.name));
    editor.on("dialog",async d=>{prompts.push(d.type());await d.dismiss();});
    editor.on("request",r=>{if(r.url()===settings && r.postDataJSON().action==="save") writes++;});
    const modal=editor.getByRole("dialog",{name:title});
    const open=button(editor,title);
    const field=editor.getByRole("combobox",{name:"MAX · Тренер",exact:true});
    const save=button(editor,"Сохранить правила");
    const code=editor.locator("#staff-code");
    const pause=button(owner,"Приостановить доступ · "+roster.owner[1]);
    const restore=button(owner,"Восстановить доступ · "+roster.owner[1]);
    const heading=editor.getByRole("heading",{name:roster.owner[1],exact:true});

    async function signIn(page,index) {
      await page.locator("#staff-code").fill(codes[index]);
      await button(page,"Войти").press("Enter");
      await button(page,title).waitFor();
    }
    async function draft() {
      await open.press("Enter");
      await expect(field).toHaveValue("off");
      await field.selectOption("linked");
      await button(modal,"Проверить изменения").press("Enter");
      await save.waitFor();
    }
    async function denied() {
      const refusal=editor.waitForResponse(r=>r.url()===settings && r.request().postDataJSON().action==="save");
      await save.press("Enter");
      assert.equal((await refusal).status(),403);
      await expect(editor.getByRole("dialog")).toHaveCount(0);
      assert.deepEqual(prompts,[],"No browser prompt on denial");
    }
    async function audit(label) {
      await editor.evaluate(()=>document.fonts.ready);
      assert(await editor.evaluate(()=>document.documentElement.scrollWidth<=innerWidth));
      if (process.env.CLUB_SCREENSHOTS)
        await editor.screenshot({path:path.join(process.env.CLUB_SCREENSHOTS,label+"-"+width+".png")});
      const {violations}=await new AxeBuilder({page:editor}).analyze();
      assert.deepEqual(violations.map(v=>v.id),[],label);
    }

    await owner.goto(base);
    await signIn(owner,0);
    await pause.waitFor();
    await editor.goto(base);
    await signIn(editor,1);
    await draft();
    // Closing then restoring the assignment still ends the old session.
    await pause.click();
    await button(owner,"Завершить сеансы").click();
    await restore.click();
    await button(owner,"Вернуть доступ").click();
    await pause.waitFor();
    await denied();
    await expect(code).toBeFocused();
    await expect(code).toHaveAccessibleDescription("Сеанс завершён. Войдите снова.");
    await expect(code).toHaveValue("");
    await expect(open).toHaveCount(0);
    await audit("rules-expired");

    await signIn(editor,1);
    await expect(heading).toBeFocused();
    await expect(editor.getByRole("dialog")).toHaveCount(0);
    assert.equal(writes,1);
    await draft();
    // A refusal of a single write can leave the owner session valid.
    await editor.route(settings,route=>route.fulfill({status:403,json:{error:"denied"}}),{times:1});
    await denied();
    await expect(heading).toBeFocused();
    await expect(editor.getByRole("main").getByRole("alert")).toContainText("Проверьте правила входа");
    await audit("rules-return");
    await open.press("Enter");
    await expect(field).toHaveValue("off");
    await expect(button(modal,"Проверить изменения")).toBeDisabled();
    await editor.keyboard.press("Escape");
    await expect(open).toBeFocused();
    await expect(editor.getByRole("main").getByRole("alert")).toHaveCount(0);
    assert.equal(writes,2);
    assert.deepEqual(errors,[]);
    console.log("Owner login settings, revoked and active assignments, clean reopen, focus and axe OK",width);
  } finally {await browser.close();}
}
(async()=>{
  await scenario(chromium,1440);
  await scenario(webkit,320);
})().catch(err=>{console.error(err.message.slice(0,700));process.exitCode=1;});
