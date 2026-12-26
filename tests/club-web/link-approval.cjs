// Only the --recovery-client-web-check controller, which owns the disposable club,
// can return the independent confirmation. The browser never sees its proof.
const {chromium,webkit,expect}=require("@playwright/test");
const {AxeBuilder}=require("@axe-core/playwright");
const {readRequest}=require("./read-request.cjs");
const {createInterface}=require("node:readline");
const path=require("node:path");
const assert=require("node:assert/strict");

async function scenario(engine,width,provider,code,lines){
  const port=process.env.CLUB_TEST_PORT;
  assert.match(port,/^[1-9]\d{0,4}$/);
  const base="http://127.0.0.1:"+port+"/club/staff";
  const label=provider==="Max"?"MAX":provider;
  const browser=await engine.launch(engine===chromium?{channel:"chrome"}:{});
  try {
    const context=await browser.newContext({locale:"ru-RU",viewport:{width,height:820},
      reducedMotion:width===320?"reduce":"no-preference"});
    const page=await context.newPage();
    const errors=[],actions=[];
    page.on("pageerror",error=>errors.push(error.name));
    page.on("request",r=>{
      if(r.url()===base+"/links") actions.push(r.postDataJSON().action);
    });
    const button=name=>page.getByRole("button",{name,exact:true});
    const dialog=page.getByRole("dialog",{name:"Мессенджеры"});
    const row=dialog.getByRole("region",{name:label,exact:true});
    const result=row.getByRole("status");
    const check=button("Проверить привязку "+label);
    const trigger=button("Мессенджеры");
    async function audit(state) {
      await page.evaluate(()=>document.fonts.ready);
      assert(await dialog.evaluate(el=>{
        const active=document.activeElement.getBoundingClientRect();
        const bounds=el.getBoundingClientRect();
        return el.scrollWidth<=el.clientWidth && document.documentElement.scrollWidth<=innerWidth &&
          [...el.querySelectorAll("button")].every(b=>b.offsetHeight>=44) && el.contains(document.activeElement)
          && active.bottom>Math.max(0,bounds.top) && active.top<Math.min(innerHeight,bounds.bottom);
      }),"Dialog overflow or lost focus");
      if(process.env.CLUB_SCREENSHOTS)
        await page.screenshot({path:path.join(process.env.CLUB_SCREENSHOTS,"link-"+state+"-"+width+".png"),
          mask:[row.locator("textarea:visible")],maskColor:"#505954"});
      const {violations}=await new AxeBuilder({page}).analyze();
      if(violations.length) console.error("axe",state,violations.map(v=>v.id));
      assert.deepEqual(violations.map(v=>v.id),[]);
    }
    await page.goto(base);
    await page.locator("#staff-code").fill(code);
    await button("Войти").press("Enter");
    await page.locator("#login-assignment").selectOption("coach");
    await button("Войти").press("Enter");
    await trigger.press("Enter");
    const start=button("Привязать "+label);
    await start.press("Enter");
    await expect(result).toBeFocused();
    if(process.env.CLUB_SCREENSHOTS)
      await page.screenshot({path:path.join(process.env.CLUB_SCREENSHOTS,"link-start-"+width+".png")});
    await expect(button("Подтвердить "+label)).toHaveCount(0);
    await expect(result).toContainText("в тестовом клиенте "+label);
    await page.keyboard.press("Tab");
    await expect(check).toBeFocused();
    await page.keyboard.press("Enter");
    await expect(result).toContainText("Подтверждения пока нет");
    await expect(result).toBeFocused();
    await audit("pending");
    await button("Отменить запрос для "+label).press("Enter");
    await expect(result).toContainText("отменён");
    await expect(row.locator("textarea")).toHaveCount(0);
    const started=page.waitForResponse(r=>r.url()===base+"/links" && r.request().postDataJSON().action==="start");
    await start.press("Enter");
    const channel=(await (await started).json()).channels.find(v=>v.provider===provider);
    assert(channel.intent && !channel.confirmed);
    await check.waitFor();
    await page.route(base+"/links",r=>r.fulfill({status:503,body:""}),{times:1});
    await check.press("Enter");
    await expect(dialog.getByRole("alert")).toContainText("Нет ответа");
    await expect(button("Проверить статус")).toBeFocused();
    await audit("retry");
    await page.keyboard.press("Enter");
    await expect(check).toBeVisible();
    await expect(row).toContainText("Ждёт подтверждения");
    await expect(result).toBeFocused();
    await page.keyboard.press("Tab");
    await expect(check).toBeFocused();
    // Close during a delayed status read. The next open must load its own state.
    let release;
    const pending=page.waitForRequest(r=>r.url()===base+"/links" && r.postDataJSON().action==="status");
    const unblock=new Promise(resolve=>{release=resolve;});
    await page.route(base+"/links",async route=>{
      await unblock;
      await route.abort();
    },{times:1});
    await page.keyboard.press("Enter");
    await pending;
    await expect(check).toBeDisabled();
    await page.keyboard.press("Escape");
    await expect(trigger).toBeFocused();
    release();
    await page.keyboard.press("Enter");
    await expect(check).toBeVisible();
    await expect(row).toContainText("в тестовом клиенте "+label);
    await page.setViewportSize({width:width===320?390:768,height:820});
    await page.addStyleTag({content:"html {font-size:125% !important}"});
    await check.focus();
    await audit("zoom");
    await page.setViewportSize({width,height:820});
    const intent=await readRequest(page,row,label,channel.intent,()=>audit("request"));
    process.stdout.write("LINK "+JSON.stringify({provider,intent})+"\n");
    assert.equal((await lines.next()).value,"accepted");
    await check.press("Enter");
    await expect(result).toContainText(label+" привязан");
    await expect(result).toBeFocused();
    await expect(check).toHaveCount(0);
    await expect(row.locator("textarea")).toHaveCount(0);
    await expect(result).toBeInViewport({ratio:1});
    await expect(button("Отключить "+label)).toBeVisible();
    await audit("confirmed");
    await page.keyboard.press("Escape");
    await expect(trigger).toBeFocused();
    assert.equal(actions.filter(a=>a==="start").length,2);
    assert.equal(actions.filter(a=>a==="withdraw").length,1);
    assert(actions.every(a=>["start","status","withdraw"].includes(a)));
    await button("Выйти").press("Enter");
    await expect(page.locator("#staff-code")).toBeVisible();
    assert.deepEqual(errors,[]);
    await context.close();
    console.log(engine.name(),width,provider,"independent link, withdrawal, retry, keyboard and axe OK");
  } finally {await browser.close();}
}

async function main(){
  assert(process.argv.includes("--disposable"));
  const input=createInterface({input:process.stdin,crlfDelay:Infinity});
  try {
    const lines=input[Symbol.asyncIterator]();
    const code=(await lines.next()).value;
    assert(/^[a-f0-9]{24}$/.test(code));
    await scenario(chromium,1440,"Max",code,lines);
    await scenario(webkit,320,"Telegram",code,lines);
  } finally {input.close();process.stdin.pause();}
}
main().catch(error=>{
  console.error(error.name,error.stack?.split("\n").filter(l=>l.includes("link-approval.cjs")).slice(-2));
  process.exitCode=1;
});
