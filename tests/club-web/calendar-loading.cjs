// Read-only exercise on a disposable open club. Hold actual responses until
// the loading/refresh views are checked. No sleeps, no simulated client dates.
const {expect}=require("@playwright/test");
const {launch,selectedBrowser}=require("./calendar-browser.cjs");
const {AxeBuilder}=require("@axe-core/playwright");
const assert=require("node:assert/strict");
const path=require("node:path");
const port=process.env.CLUB_TEST_PORT;
assert.match(port,/^[1-9]\d{0,4}$/);
const base="http://127.0.0.1:"+port+"/club";
const gateway=base+"/gateway";

async function check(engine,width) {
  const b=await launch(engine);
  const errors=[];
  try {
    const context=await b.newContext({locale:"ru-RU",viewport:{width,height:width<=390?844:940},
      reducedMotion:width===320 ? "reduce" : "no-preference"});
    const p=await context.newPage();
    p.on("pageerror",e=>errors.push(e.name));
    let reads=0;
    async function hold() {
      const gate=Promise.withResolvers();
      await p.route(gateway,async route=>{
        await gate.promise;
        await route.continue();
      },{times:1});
      return gate.resolve;
    }
    const writes=[];
    p.on("request",r=>{
      if(r.url()===gateway && r.method()==="POST"){
        if (r.postDataJSON().command) writes.push("write");
        else reads++;
      }
    });
    const calendar=p.locator("[data-club-calendar]");
    const progress=p.getByRole("status").filter({hasText:"Обновляем расписание"});
    const link=p.getByRole("link",{name:"Мои брони",exact:true});
    const refresh=p.getByRole("button",{name:"Обновить",exact:true});
    async function snapshot(id) {
      await p.evaluate(()=>document.fonts.ready);
      if (process.env.CLUB_SCREENSHOTS)
        await p.screenshot({path:path.join(process.env.CLUB_SCREENSHOTS,id+"-"+width+".png")});
      return p.evaluate(()=>{
        const result={};
        for (const el of document.querySelectorAll("header,header a[href],h1,#days,#times")) {
          const r=el.getBoundingClientRect();
          result[el.getAttribute("href")||el.id||el.tagName]=[r.x,r.y+scrollY,r.width,r.height];
        }
        return result;
      });
    }
    function stable(before,after) {
      for (const [k,rect] of Object.entries(before)) {
        assert(after[k],k);
        rect.forEach((v,i)=>assert(Math.abs(v-after[k][i])<=1,k+" shifted by "+(after[k][i]-v)));
      }
    }
    const release=await hold();
    await p.goto(base);
    await expect(progress).toBeVisible();
    await expect(calendar).toHaveCount(0);
    await expect(link).toHaveCount(0);
    const loading=await snapshot("loading");
    const footer=await p.locator("footer").boundingBox();
    release();
    await expect(calendar).toHaveAttribute("aria-busy","false");
    await expect(link).toBeVisible();
    stable(loading,await snapshot("loaded"));
    assert(footer.y>=p.viewportSize().height,"The footer should not jump out of view");

    const panel=p.locator("[data-week-options]");
    await panel.locator("summary").press("Enter");
    await panel.locator("select[name=week-court]").selectOption("2");
    const before=await snapshot("chosen");
    const finish=await hold();
    await refresh.press("Enter");
    await expect(progress).toBeVisible();
    await expect(calendar).toHaveAttribute("aria-busy","true");
    await expect(refresh).toBeDisabled();
    await expect(panel.locator("select[name=week-court]")).toBeDisabled();
    const refreshing=await snapshot("refresh");
    finish();
    await expect(refresh).toBeFocused();
    await expect(calendar).toHaveAttribute("aria-busy","false");
    stable(before,refreshing);
    stable(before,await snapshot("updated"));
    await expect(panel.locator("select[name=week-court]")).toHaveValue("2");
    if (width===320 || width===1440)
      assert.deepEqual((await new AxeBuilder({page:p}).analyze()).violations.map(v=>v.id),[]);
    assert.equal(reads,2);

    // Failure of an ordinary refresh must not create an unresolved booking or lose the current choice.
    const dateInputs=calendar.locator('input[name=date]');
    const selectedDay=calendar.locator('input[name=date]:checked');
    const selectedSlot=calendar.locator('input[name=slot]:checked');
    const baselineDay=await selectedDay.inputValue();
    await expect(selectedSlot).toHaveCount(0);
    await dateInputs.last().check();
    const draftDay=await selectedDay.inputValue();
    const freeSlot=calendar.locator('input[name=slot]').first();
    await expect(freeSlot).toBeVisible();
    const draftSlot=await freeSlot.inputValue();
    await freeSlot.press("Space");
    await expect(selectedSlot).toHaveValue(draftSlot);
    const summary=p.getByRole("group",{name:"Выбор",exact:true});
    await expect(summary).toBeVisible();
    const [start,court]=draftSlot.split("-");
    const end=String(Number(start.slice(0,2))+1).padStart(2,"0")+":00";
    await expect(summary).toContainText(start+"–"+end);
    await expect(summary).toContainText("Корт "+court);
    const summaryText=await summary.innerText();
    const sameDraft=async()=>{
      await expect(calendar).toHaveAttribute("aria-busy","false");
      await expect(selectedDay).toHaveValue(draftDay);
      await expect(selectedSlot).toHaveValue(draftSlot);
      await expect(panel.locator('select[name=week-court]')).toHaveValue("2");
      await expect(summary).toHaveText(summaryText,{useInnerText:true});
      await expect(p.getByRole("button",{name:"Проверить результат",exact:true})).toHaveCount(0);
      await expect(p.getByRole("button",{name:"Повторить запрос",exact:true})).toHaveCount(0);
    };
    const plainReads=[];
    const observeRead=r=>{
      if(r.url()===gateway && r.method()==="POST") plainReads.push(r.postDataJSON());
    };
    p.on("request",observeRead);
    await p.route(gateway,r=>r.fulfill({status:503}),{times:1});
    await refresh.press("Enter");
    const readWarning=p.getByRole("status").filter({hasText:"Не удалось обновить"});
    await expect(readWarning).toBeFocused();
    await sameDraft();
    assert.deepEqual(plainReads,[{actor:"player"}]);
    await snapshot("draft-error");
    await readWarning.getByRole("button",{name:"Обновить расписание"}).press("Enter");
    await expect(readWarning).toHaveCount(0);
    await sameDraft();
    await snapshot("draft-recovered");
    if(baselineDay===draftDay) await dateInputs.first().check();
    await calendar.locator(`input[name=date][value="${baselineDay}"]`).check();
    await expect(selectedDay).toHaveValue(baselineDay);
    await expect(selectedSlot).toHaveCount(0);
    p.off("request",observeRead);
    assert.deepEqual(plainReads,[{actor:"player"},{actor:"player"}]);
    assert.deepEqual(writes,[]);
    assert.equal(reads,4);

    await p.route(gateway,r=>r.fulfill({status:503}),{times:1});
    await p.reload();
    const warning=p.getByRole("status").filter({hasText:"Не удалось обновить"});
    await expect(warning).toBeFocused();
    await expect(progress).toHaveCount(0);
    await expect(link).toHaveCount(0);
    await expect(calendar).toHaveCount(0);
    await snapshot("unavailable");
    await warning.getByRole("button",{name:"Обновить расписание"}).press("Enter");
    await expect(calendar).toHaveAttribute("aria-busy","false");
    await expect(link).toBeVisible();
    await expect(calendar.locator('input[name=date]:checked')).toBeFocused();
    await expect(progress).toHaveCount(0);
    assert.equal(reads,6);

    // Keep an explicit focus change made while the retry is in flight.
    await p.route(gateway,r=>r.fulfill({status:503}),{times:1});
    await p.reload();
    await expect(warning).toBeFocused();
    const unblock=await hold();
    await warning.getByRole("button",{name:"Обновить расписание"}).press("Enter");
    await expect(progress).toBeVisible();
    const games=p.getByRole("link",{name:"Открытые игры",exact:true});
    await games.focus();
    unblock();
    await expect(calendar).toHaveAttribute("aria-busy","false");
    await expect(games).toBeFocused();
    await p.keyboard.press("Tab");
    await expect(p.getByRole("link",{name:"Очередь на корт",exact:true})).toBeFocused();
    await p.keyboard.press("Shift+Tab");
    await expect(games).toBeFocused();
    await p.keyboard.press("Shift+Tab");
    await expect(link).toBeFocused();
    assert.deepEqual(writes,[]);
    assert.deepEqual(errors,[]);
    assert.equal(reads,8);
    console.log("Calendar navigation, initial and refresh geometry, keyboard, 503 and retry OK",engine,width);
  } finally {await b.close();}
}
(async()=>{
  const browser=selectedBrowser();
  for (const width of browser ? [390,1440] : [390,320,768,1440])
    await check(browser || (width===320 ? "webkit" : "chrome"),width);
})().catch(e=>{console.error(e.stack.replace(/[a-f0-9]{24,}/gi,"[redacted]"));process.exitCode=1;});
