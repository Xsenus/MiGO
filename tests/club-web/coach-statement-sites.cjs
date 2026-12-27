// Two fresh PG18 clubs, identical staff labels and coach numbers. Both owners
// work in one browser profile on the same day. Their bookings have different hours.
const {chromium,webkit,expect}=require("@playwright/test");
const fs=require("node:fs"),assert=require("node:assert/strict");
const sites=["CLUB_TEST","CLUB_SECOND"].map(prefix=>{
  const port=process.env[prefix+"_PORT"];
  assert.match(port,/^[1-9]\d{0,4}$/);
  const base="http://127.0.0.1:"+port+"/club/staff";
  const source=fs.readFileSync(process.env[prefix+"_CODES"],"utf8").replaceAll("\r\n","\n");
  assert(source.startsWith("MiGO · "+base+"\n"));
  const codes=source.match(/^[a-f0-9]{24}$/gm);
  assert.equal(codes?.length,8);
  return {base,codes};
});
assert.notEqual(sites[0].base,sites[1].base);

async function scenario(engine,index) {
  const browser=await engine.launch(engine===chromium?{channel:"chrome"}:{});
  try {
    const context=await browser.newContext({locale:"ru-RU"});
    context.setDefaultTimeout(7500);
    const tabs=[];
    async function login(site,person) {
      // Keep booking staff separate. Only the two owners share one browser profile.
      const page=person===0 ? await context.newPage() : await browser.newPage({locale:"ru-RU"});
      page.setDefaultTimeout(7500);
      await page.goto(site.base);
      await page.getByLabel("Личный код").fill(site.codes[person]);
      await page.getByLabel("Личный код").press("Enter");
      await page.locator("#staff-sections").waitFor();
      return page;
    }
    for (const [site,time] of [[sites[0],"10:00"],[sites[1],"14:00"]]) {
      const desk=await login(site,2);
      await desk.getByRole("link",{name:/Расписание/}).click();
      const day=desk.locator("input[name=date]").nth(index);
      await day.check();
      const date=await day.getAttribute("value");
      await desk.locator("select[name=coach]").selectOption("5");
      await desk.locator('input[name=slot][value="'+time+'-1"]').press("Space");
      await desk.getByRole("button",{name:"К проверке",exact:true}).click();
      await desk.getByRole("button",{name:"Забронировать корт",exact:true}).click();
      await expect(desk.getByRole("region",{name:"Записи на день"}).getByRole("article")).toHaveCount(1);
      await desk.close();

      const page=await login(site,0);
      await page.getByRole("link",{name:/Начисления тренерам/}).click();
      await page.getByLabel("День занятий").fill(date);
      await page.getByRole("button",{name:"Показать",exact:true}).click();
      await expect(page.locator("[data-coach-pay] article").first()).toContainText(time);
      await page.getByRole("button",{name:"Ведомость за период"}).click();
      await page.getByLabel("Начало периода").fill(date);
      await page.getByLabel("Конец периода").fill(date);
      await page.getByLabel("Выбрать тренера").selectOption("5");
      await page.getByRole("button",{name:"Сформировать"}).click();
      const table=page.getByRole("table",{name:"Занятия и начисления"});
      await expect(table).toContainText(time);
      tabs.push({page,table,time,date});
    }
    assert.equal(tabs[0].date,tabs[1].date);
    for(const [tab,other] of [[tabs[0],tabs[1]],[tabs[1],tabs[0]]]) {
      const {page,table,time,date}=tab;
      await page.bringToFront();
      await expect(table).not.toContainText(other.time);
      const event=page.waitForEvent("download");
      await page.getByRole("button",{name:"Скачать CSV"}).press("Enter");
      const file=await event;
      const lines=fs.readFileSync(await file.path(),"utf8").trimEnd().split("\r\n");
      assert.equal(lines.length,2);
      assert.deepEqual(lines[1].split(";").slice(0,3),[date,time,"5"]);
      assert(!lines[1].includes(other.time));
      await file.delete();
      const back=page.getByRole("button",{name:"К начислениям за день"});
      await expect(back).toBeEnabled();
      const [response]=await Promise.all([
        page.waitForResponse(r=>r.url().endsWith("/club/coach-pay/data") && r.request().postDataJSON().action==="read"),
        back.press("Enter"),
      ]);
      assert.equal(response.status(),200);
      assert.equal(response.request().postDataJSON().day,date);
      await expect(page.getByRole("heading",{level:1})).toHaveText("Начисления тренерам");
      await expect(page.getByRole("status")).toContainText("Данные обновлены.");
      await expect(page.getByLabel("День занятий")).toHaveValue(date);
      const lessons=page.locator("[data-coach-pay] article");
      await expect(lessons).toHaveCount(1);
      await expect(lessons).toContainText(time);
      await expect(lessons).not.toContainText(other.time);
    }
    console.log("Coach CSV: two clubs in one profile, same date and trainer, distinct hours, exports and day after return OK",engine.name());
  } finally {await browser.close();}
}
(async()=>{await scenario(chromium,2);await scenario(webkit,5);})()
  .catch(error=>{console.error(error.message.slice(0,320));process.exitCode=1;});
