// Synthetic staff club only. Supply controlled read pages after a real owner login.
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

async function login(page,i) {
  page.setDefaultTimeout(7500);
  await page.goto(base+"/staff");
  await page.getByLabel("Личный код").fill(codes[i]);
  await page.getByLabel("Личный код").press("Enter");
  await page.locator("#staff-sections").waitFor();
}
const buttons=page=>name=>page.getByRole("button",{name,exact:true});

async function scenario(engine,width) {
  const browser=await engine.launch(engine===chromium ? {channel:"chrome"} : {});
  try {
    const context=await browser.newContext({locale:"ru-RU",viewport:{width,height:860},
      reducedMotion:width===320 ? "reduce" : "no-preference"});
    const p=await context.newPage();
    const errors=[];
    p.on("pageerror",error=>errors.push(error.name));
    const button=buttons(p);
    const dialog=p.getByRole("dialog");
    const rows=dialog.getByRole("article");
    const more=button("Показать ещё");
    const history=button("История");
    const calls=[];
    let total=12;
    let fault;
    await login(p,0);
    await p.route("**/club/coach-pay/data",async route=>{
      const body=route.request().postDataJSON();
      assert.equal(body.action,"read");
      calls.push(body.before ?? null);
      if (fault==="offline") {
        fault=undefined;
        return route.fulfill({status:503,json:{error:"unavailable"}});
      }
      const response=await route.fetch();
      assert(response.ok());
      const snapshot=await response.json();
      const last=(body.before ?? total+1)-1;
      const history=Array.from({length:Math.min(12,last)},(_,i)=>({
        revision:last-i,coachId:5,from:snapshot.day,at:snapshot.day+"T10:00:00+07:00",
        author:"Анна Александровна Белова-Рождественская",
        terms:{lesson:{kind:"fixed",value:10000+last-i},trigger:"paid_attended",noShow:null,cancellation:null}
      }));
      if (fault==="duplicate") history[1]=history[0];
      if (fault==="short") history.pop();
      const revision=fault==="changed" ? total+1 : total;
      fault=undefined;
      return route.fulfill({response,json:{...snapshot,history,revision}});
    });
    async function audit(id) {
      await p.evaluate(()=>document.fonts.ready);
      assert(await p.evaluate(()=>[document.documentElement,...document.querySelectorAll("dialog[open]")]
        .every(el=>el.scrollWidth<=el.clientWidth+1)),id);
      if(process.env.CLUB_SCREENSHOTS)
        await p.screenshot({path:path.join(process.env.CLUB_SCREENSHOTS,"rules-"+id+"-"+width+".png")});
      const {violations}=await new AxeBuilder({page:p}).analyze();
      assert.deepEqual(violations.map(v=>[v.id,v.nodes.map(n=>n.target)]),[],id);
    }
    async function open() {
      await history.press("Enter");
      await expect(dialog.getByRole("heading",{level:2})).toBeFocused();
      await expect(rows).toHaveCount(12);
    }
    await p.getByRole("link",{name:/Начисления тренерам/}).click();
    await open();
    await expect(rows.last()).toContainText("Редакция 1 ·");
    await expect(more).toHaveCount(0);
    await p.keyboard.press("Escape");
    await expect(history).toBeFocused();

    total=13;
    const tailCalls=calls.length;
    await p.reload();
    await open();
    const savedRows=await rows.allTextContents();
    assert.deepEqual(savedRows.map(text=>Number(text.match(/Редакция (\d+) ·/)[1])),
      Array.from({length:12},(_,i)=>13-i));
    assert.deepEqual(calls.slice(tailCalls),[null]);
    fault="short";
    await more.press("Enter");
    const emptyError=dialog.getByRole("alert");
    await expect(emptyError).toBeFocused();
    await expect(emptyError).toHaveText("Не удалось загрузить историю. Повторите запрос.");
    await expect(rows).toHaveCount(12);
    assert.deepEqual(await rows.allTextContents(),savedRows);
    await expect(more).toHaveCount(0);
    assert.deepEqual(calls.slice(tailCalls),[null,2]);
    await p.keyboard.press("Tab");
    await expect(button("Повторить загрузку")).toBeFocused();
    await p.keyboard.press("Enter");
    await expect(rows).toHaveCount(13);
    await expect(rows.last()).toHaveText(/Редакция 1 ·/);
    await expect(rows.last()).toBeFocused();
    await expect(rows.last()).toBeInViewport();
    assert.deepEqual((await rows.allTextContents()).slice(0,12),savedRows);
    await expect(emptyError).toHaveCount(0);
    await expect(button("Повторить загрузку")).toHaveCount(0);
    await expect(more).toHaveCount(0);
    assert.deepEqual(calls.slice(tailCalls),[null,2,2]);
    await p.keyboard.press("Escape");
    await expect(history).toBeFocused();

    total=25;
    await p.reload();
    await open();
    await expect(rows.last()).toContainText("Редакция 14 ·");
    for (const kind of ["offline","duplicate","short"]) {
      fault=kind;
      if (kind==="offline") await more.press("Enter");
      else await p.keyboard.press("Enter");
      const error=dialog.getByRole("alert");
      await expect(error).toBeFocused();
      await expect(error).toContainText("Не удалось загрузить историю");
      await expect(rows).toHaveCount(12);
      await expect(rows.last()).toContainText("Редакция 14 ·");
      await p.keyboard.press("Tab");
      await expect(button("Повторить загрузку")).toBeFocused();
    }
    await audit("retry");
    await p.keyboard.press("Enter");
    await expect(rows).toHaveCount(24);
    await expect(rows.nth(12)).toBeFocused();
    await expect(rows.nth(12)).toBeInViewport();
    await expect(rows.nth(12)).toContainText("Редакция 13 ·");
    await audit("middle");
    await p.keyboard.press("Tab");
    await expect(more).toBeFocused();
    await p.keyboard.press("Enter");
    await expect(rows).toHaveCount(25);
    await expect(rows.last()).toBeFocused();
    await expect(rows.last()).toBeInViewport();
    await expect(more).toHaveCount(0);
    assert.deepEqual((await rows.allTextContents()).map(text=>Number(text.match(/Редакция (\d+) ·/)[1])),
      Array.from({length:25},(_,i)=>25-i));
    await audit("last");
    await p.keyboard.press("Escape");
    await expect(history).toBeFocused();
    await open();
    fault="changed";
    await more.press("Enter");
    await expect(dialog).toHaveCount(0);
    const stale=p.getByRole("main").getByRole("alert");
    await expect(stale).toBeFocused();
    await expect(stale).toContainText("Данные изменились");
    await p.keyboard.press("Tab");
    await expect(button("Повторить загрузку")).toBeFocused();
    total=26;
    await p.keyboard.press("Enter");
    await expect(p.getByRole("main").getByRole("status")).toHaveText("Данные обновлены.");
    await open();
    await expect(rows.first()).toContainText("Редакция 26 ·");
    assert.deepEqual(calls,[null,null,2,2,null,14,14,14,14,2,14,null]);
    assert.deepEqual(errors,[]);
    console.log("Coach policy pagination OK",engine.name(),width);
  } finally {await browser.close();}
}

(async()=>{
  await scenario(chromium,1440);
  await scenario(webkit,320);
})().catch(error=>{console.error(error);process.exitCode=1;});
