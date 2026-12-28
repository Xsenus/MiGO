// Synthetic staff club only. Supply controlled lesson and journal pages after a real owner login.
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
    const lesson=button("Расчёт MG-0250");
    const retry=button("Повторить загрузку");
    const calls=[];
    let fault,run,day;
    let payment="refunded";
    const terms={lesson:{kind:"fixed",value:15000},trigger:"paid_attended",noShow:null,
      cancellation:{kind:"fixed",value:10000}};
    const entry="ae93ea19-dd53-4311-b5e2-7febe00571ed";
    let size=25;
    await login(p,0);
    await p.route("**/club/coach-pay/data",async route=>{
      const body=route.request().postDataJSON();
      if (body.action==="read") {
        const response=await route.fetch();
        assert(response.ok());
        const snapshot=await response.json();
        ({run,day}=snapshot);
        const author="Анна Александровна Белова-Рождественская";
        const rule={revision:1,coachId:null,from:day,terms,author,at:day+"T09:00:00+07:00"};
        const row={id:entry,number:"MG-0250",coachId:5,version:4,status:"cancelled",payment,
          court:1,start:"11:00",quoteVersion:1,tariffRevision:1,canRecord:false,noShowAmount:null,
          estimate:{ruleRevision:1,fee:50000,reason:"cancelled",amount:10000},
          posted:{sequence:size,ruleRevision:1,reason:"rate_error",outcome:"cancelled",amount:9999+size}};
        return route.fulfill({response,json:{...snapshot,revision:1,history:[rule],effective:[rule],
          preview:{rows:[row],total:10000,recorded:row.posted.amount}}});
      }
      assert.equal(body.action,"journal");
      assert.equal(body.entry,entry);
      assert.equal(body.run,run);
      calls.push(body.before ?? null);
      const issue=fault;
      fault=undefined;
      if (issue==="offline") return route.fulfill({status:503,json:{error:"unavailable"}});
      const newest=(body.before ?? size+1)-1;
      const journal=Array.from({length:Math.min(newest,12)},(_,index)=>{
        const sequence=newest-index;
        return {sequence,amount:9999+sequence,delta:sequence===1 ? 10000 : 1,
          reason:sequence===1 ? "cancelled" : "rate_error",author:sequence%2 ? "Анна Белова" : "Марк Елисеев",
          at:day+"T10:00:00+07:00",version:4,quoteVersion:1,fee:50000,ruleRevision:1,from:day,terms,personalCoach:null};
      });
      if (issue==="duplicate") journal[1]=journal[0];
      if (issue==="short") journal.pop();
      if (issue==="amount") journal[0].amount++;
      if (issue==="delta") journal.at(-1).delta++;
      if (issue==="changed") journal.unshift({...journal[0],sequence:size+1,amount:size+10000});
      return route.fulfill({json:{run,journal}});
    });
    async function audit(id) {
      await p.evaluate(()=>document.fonts.ready);
      assert(await p.evaluate(()=>[document.documentElement,...document.querySelectorAll("dialog[open]")]
        .every(el=>el.scrollWidth<=el.clientWidth+1)),id);
      if (process.env.CLUB_SCREENSHOTS)
        await p.screenshot({path:path.join(process.env.CLUB_SCREENSHOTS,"lesson-"+id+"-"+width+".png")});
      const {violations}=await new AxeBuilder({page:p}).analyze();
      assert.deepEqual(violations.map(v=>[v.id,v.nodes.map(n=>n.target)]),[],id);
    }
    await p.getByRole("link",{name:/Начисления тренерам/}).click();
    await lesson.press("Enter");
    await expect(rows).toHaveCount(12);
    await expect(dialog.getByText("Полный возврат подтверждён · Занятие отменено",{exact:true})).toBeVisible();
    await audit("refund");
    for (const kind of ["duplicate","short","amount","offline"]) {
      fault=kind;
      if (kind==="duplicate") await more.press("Enter");
      else await p.keyboard.press("Enter");
      await expect(dialog.getByRole("alert")).toBeFocused();
      await expect(rows).toHaveCount(12);
      await expect(rows.last()).toContainText("Версия 14");
      await p.keyboard.press("Tab");
      await expect(retry).toBeFocused();
    }
    await audit("retry");
    await p.keyboard.press("Enter");
    await expect(rows).toHaveCount(24);
    await expect(rows.nth(12)).toBeFocused();
    await expect(rows.nth(12)).toBeInViewport();
    await p.keyboard.press("Tab");
    await expect(more).toBeFocused();
    for (const kind of ["short","delta"]) {
      fault=kind;
      await p.keyboard.press("Enter");
      await expect(dialog.getByRole("alert")).toBeFocused();
      await expect(rows).toHaveCount(24);
      await p.keyboard.press("Tab");
      await expect(retry).toBeFocused();
    }
    await p.keyboard.press("Enter");
    await expect(rows).toHaveCount(25);
    await expect(rows.last()).toBeFocused();
    await expect(rows.last()).toBeInViewport();
    await expect(more).toHaveCount(0);
    assert.deepEqual((await rows.allTextContents()).map(text=>Number(text.match(/Версия (\d+)/)[1])),
      Array.from({length:25},(_,i)=>25-i));
    await audit("last");
    await p.keyboard.press("Escape");
    await expect(lesson).toBeFocused();
    size=12;
    payment="review";
    await button("Обновить").press("Enter");
    await expect(p.getByRole("main").getByRole("status")).toBeFocused();
    fault="short";
    await lesson.press("Enter");
    await expect(dialog.getByRole("alert")).toBeFocused();
    await expect(rows).toHaveCount(0);
    await expect(button("Проверить исправление")).toHaveCount(0);
    await p.keyboard.press("Tab");
    await expect(retry).toBeFocused();
    await p.keyboard.press("Enter");
    await expect(rows).toHaveCount(12);
    await expect(rows.first()).toBeFocused();
    await expect(more).toHaveCount(0);
    await expect(dialog.getByText("Возврат на проверке · Занятие отменено",{exact:true})).toBeVisible();
    await p.keyboard.press("Escape");
    size=2;
    for (const [state,label] of [["requested","Запрошен полный возврат"],["paid","Оплачено"],["unpaid","Без оплаты"]]) {
      payment=state;
      await button("Обновить").press("Enter");
      await expect(p.getByRole("main").getByRole("status")).toBeFocused();
      await lesson.press("Enter");
      await expect(rows).toHaveCount(2);
      await expect(dialog.getByText(label+" · Занятие отменено",{exact:true})).toBeVisible();
      await p.keyboard.press("Escape");
      await expect(lesson).toBeFocused();
    }
    fault="changed";
    await lesson.press("Enter");
    await expect(p.getByRole("main").getByRole("alert")).toBeFocused();
    await expect(dialog).toHaveCount(0);
    await expect(lesson).toBeDisabled();
    assert.deepEqual(calls,[null,14,14,14,14,14,2,2,2,null,null,null,null,null,null]);
    assert.deepEqual(errors,[]);
    console.log("Coach journal: refund, review, pages, retry, version change and focus OK",engine.name(),width);
  } finally {await browser.close();}
}

(async()=>{
  await scenario(chromium,1440);
  await scenario(webkit,320);
})().catch(error=>{console.error(error);process.exitCode=1;});
