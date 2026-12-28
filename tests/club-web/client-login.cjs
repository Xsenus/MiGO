// A fresh browser with no previous staff login. Only the test controller
// receives the pair number and uses the independent channel, outside Next.
const {chromium,webkit,expect}=require("@playwright/test");
const {AxeBuilder}=require("@axe-core/playwright");
const {createInterface}=require("node:readline");
const path=require("node:path");
const assert=require("node:assert/strict");

async function scenario(engine,width,provider,code,lesson,lines){
  const port=process.env.CLUB_TEST_PORT;
  assert.match(port,/^[1-9]\d{0,4}$/);
  const base="http://127.0.0.1:"+port+"/club/staff";
  const label=provider==="Max"?"MAX":provider;
  const needsCode=provider==="Telegram";
  const browser=await engine.launch(engine===chromium?{channel:"chrome"}:{});
  try {
    const context=await browser.newContext({locale:"ru-RU",viewport:{width,height:860},
      reducedMotion:width===320?"reduce":"no-preference"});
    const page=await context.newPage();
    const errors=[],actions=[];
    page.on("pageerror",error=>errors.push(error.name));
    page.on("request",r=>{
      if(r.url()===base+"/channel") actions.push(r.headers()["x-club-operation"]);
    });
    const button=name=>page.getByRole("button",{name,exact:true});
    const notice=page.getByRole("main").getByRole("alert");
    const title=page.locator("#device-title");
    const selection=page.locator("#device-method");
    const login=button("Войти в кабинет");
    const issue=button("Получить номер");
    const input=page.locator("#device-code");
    const display=page.locator("[data-request-number]");
    async function audit(state) {
      await page.evaluate(()=>document.fonts.ready);
      assert(await page.evaluate(()=>document.documentElement.scrollWidth<=innerWidth &&
        [...document.querySelectorAll("main form button")].every(el=>el.offsetHeight>=44) &&
        document.activeElement?.closest("main")!==null),"Form overflow or focus loss");
      if(process.env.CLUB_SCREENSHOTS)
        await page.screenshot({path:path.join(process.env.CLUB_SCREENSHOTS,"channel-"+state+"-"+width+".png"),
          mask:[display,page.locator("input[type=password]:visible")],maskColor:"#5f6860",fullPage:true});
      const {violations}=await new AxeBuilder({page}).analyze();
      if(violations.length) console.error("axe",state,violations.map(v=>v.id));
      assert.deepEqual(violations.map(v=>v.id),[]);
    }
    await page.goto(base);
    const start=button("Войти через мессенджер");
    async function choose(){
      await start.press("Enter");
      await expect(title).toBeFocused();
      await page.keyboard.press("Tab");
      await expect(selection).toBeFocused();
      await selection.selectOption({label:label+" · Тренер"});
      await audit("choose");
      await expect(page.getByText(/отдельном учебном клиенте/)).toBeVisible();
    }
    await choose();
    await page.route(base+"/channel",r=>r.fulfill({status:403,json:{error:"denied"}}),{times:1});
    await issue.press("Enter");
    await expect(notice).toBeFocused();
    await audit("denied");
    await expect(notice).toContainText("Вход через "+label+" сейчас недоступен");
    await page.keyboard.press("Tab");
    await expect(issue).toBeFocused();
    await page.keyboard.press("Tab");
    await expect(button("Вернуться к личному коду")).toBeFocused();
    await page.keyboard.press("Enter");
    await expect(page.locator("#staff-code")).toBeFocused();
    await choose();
    await page.route(base+"/channel",r=>r.fulfill({status:503,json:{error:"unavailable"}}),{times:1});
    await issue.press("Enter");
    await expect(notice).toContainText("Нет ответа");
    await expect(notice).toBeFocused();
    await audit("retry");
    await page.keyboard.press("Tab");
    await expect(issue).toBeFocused();
    await page.keyboard.press("Enter");
    await expect(title).toHaveText("Подтвердите вход");
    await expect(title).toBeFocused();
    await button("Отменить запрос").press("Enter");
    await expect(page.locator("#staff-code")).toBeFocused();
    await choose();
    await issue.press("Enter");
    await expect(title).toHaveText("Подтвердите вход");
    await expect(title).toBeFocused();
    await expect(page.getByText("В учебном клиенте "+label,{exact:false})).toBeVisible();
    await expect(input).toHaveCount(needsCode?1:0);
    const number=(await display.innerText()).replace(/\s/g,"");
    assert(/^[1-9]\d{7}$/.test(number));
    await audit("request");
    await page.setViewportSize({width:width===320?390:768,height:860});
    await page.addStyleTag({content:"html {font-size:125% !important}"});
    if(needsCode) await input.fill(code);
    await login.press("Enter");
    await expect(notice).toContainText("Подтверждения пока нет");
    await expect(notice).toBeFocused();
    await expect(notice).toContainText(label);
    if(needsCode) assert(await input.inputValue()===code);
    await audit("waiting");
    await page.setViewportSize({width,height:860});
    process.stdout.write("LOGIN "+JSON.stringify({number,provider})+"\n");
    assert.equal((await lines.next()).value,"accepted");
    await page.keyboard.press("Tab");
    await expect(login).toBeFocused();
    await page.keyboard.press("Enter");
    const link=page.getByRole("link",{name:"Мои тренировки",exact:true});
    await expect(link).toBeVisible();
    await expect(page.getByRole("link",{name:"Сверка платежей"})).toHaveCount(0);
    await button("Мессенджеры").press("Enter");
    const region=page.getByRole("dialog").getByRole("region",{name:label,exact:true});
    await expect(region.getByText("Профиль привязан")).toBeVisible();
    await expect(region.locator("summary")).toHaveCount(0);
    await page.keyboard.press("Escape");
    await link.press("Enter");
    const days=page.getByRole("region",{name:"Мои смены"}).getByRole("button");
    await expect(days).toHaveCount(7);
    await days.nth(1).press("Enter");
    await expect(page.getByRole("article")).toContainText(lesson);
    await expect(page.getByRole("article")).toContainText("11:00–12:00");
    await page.reload();
    await expect(days).toHaveCount(7);
    await expect(days.nth(1)).toContainText("Занятий · 1");
    await days.nth(1).press("Enter");
    await expect(page.getByRole("article")).toContainText(lesson);
    await expect(page.getByRole("article")).toContainText("11:00–12:00");
    assert(!page.url().includes(code)&&!page.url().includes(number));
    await page.goto(base);
    await button("Выйти").press("Enter");
    await expect(page.locator("#staff-code")).toBeVisible();
    assert(actions.every(a=>a==="request"||a==="login"));
    assert.deepEqual(errors,[]);
    await context.close();
    console.log(engine.name(),width,provider,"standalone login, code required",needsCode,
      "denial, return to code, cancel, retry, keyboard, axe and paid schedule after reload OK");
  } finally {await browser.close();}
}

async function main(){
  assert(process.argv.includes("--disposable"));
  const input=createInterface({input:process.stdin,crlfDelay:Infinity});
  try {
    const lines=input[Symbol.asyncIterator]();
    const {code,lesson}=JSON.parse((await lines.next()).value);
    assert(/^[a-f0-9]{24}$/.test(code)&&/^MG-\d+$/.test(lesson));
    await scenario(chromium,1440,"Max",code,lesson,lines);
    await scenario(webkit,320,"Telegram",code,lesson,lines);
  } finally {input.close();process.stdin.pause();}
}
main().catch(error=>{
  console.error(error.name,error.stack?.split("\n").filter(l=>l.includes("client-login.cjs")).slice(-2));
  process.exitCode=1;
});
