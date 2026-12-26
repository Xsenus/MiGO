// Only for the private --recovery-client-web-check controller, never a saved installation.
// Receive just one synthetic replacement over stdin. No profile map or signed launch.
const {chromium,webkit,expect}=require("@playwright/test");
const {readFileSync}=require("node:fs");
const assert=require("node:assert/strict");

async function exercise(){
  const port=process.env.CLUB_TEST_PORT;
  assert.match(port,/^[1-9]\d{0,4}$/);
  const base="http://127.0.0.1:"+port+"/club/staff";
  const {provider,code,number,price}=JSON.parse(readFileSync(0,"utf8"));
  assert(["Max","Telegram"].includes(provider) && /^[a-f0-9]{24}$/.test(code) && /^MG-\d+$/.test(number));
  const engine=provider==="Max"?chromium:webkit;
  const width=engine===chromium?1366:320;
  const browser=await engine.launch(engine===chromium?{channel:"chrome"}:{});
  try {
    for(const role of ["coach","finance"]) {
      const context=await browser.newContext({locale:"ru-RU",viewport:{width,height:820}});
      const page=await context.newPage();
      const errors=[];
      page.on("pageerror",error=>errors.push(error.name));
      const button=name=>page.getByRole("button",{name,exact:true});
      await page.goto(base);
      await page.locator("#staff-code").fill(code);
      await button("Войти").press("Enter");
      const choose=page.locator("#login-assignment");
      await expect(choose).toBeFocused();
      await choose.selectOption(role);
      await button("Войти").press("Enter");
      const name=role==="coach"?"Мои тренировки":"Сверка платежей";
      await page.getByRole("link",{name,exact:true}).click();
      if(role==="coach") {
        const week=page.getByRole("region",{name:"Мои смены"}).getByRole("button");
        await expect(week).toHaveCount(7);
        await week.nth(1).press("Enter");
        await expect(week.nth(1)).toBeFocused();
        await expect(page.getByRole("article")).toHaveCount(1);
        await expect(page.getByRole("article")).toContainText(number);
        await expect(page.getByRole("article")).toContainText("11:00–12:00");
      } else {
        const row=page.locator("[data-club-report=finance] tbody tr").filter({
          has:page.getByRole("rowheader",{name:"№ "+number,exact:true})
        });
        await expect(row).toHaveCount(1);
        await expect(row).toContainText("Оплачено");
        await expect(row).toContainText("Совпадает");
        assert(Number.isSafeInteger(price) && price>0);
        const amount=(await row.locator("td").nth(3).innerText()).replace(/\s|Стоимость/g,"");
        const match=/^(\d+)(?:,(\d{2}))?₽$/.exec(amount);
        assert(match && Number(match[1])*100+Number(match[2]||0)===price,"Receipt total changed");
      }
      assert(!page.url().includes(code));
      await page.goto(base);
      await button("Выйти").press("Enter");
      await expect(page.locator("#staff-code")).toBeVisible();
      assert.deepEqual(errors,[]);
      await context.close();
    }
    console.log(engine.name(),width,provider,"fresh sign-in for both roles, paid lesson and matching finance row OK",price,"kopecks");
  } finally {await browser.close();}
}
exercise().catch(error=>{
  // A browser failure may include the value of an input. Only report the call site.
  console.error(error.name,error.stack?.split("\n").filter(l=>l.includes("client-recovery.cjs")).slice(-2));
  process.exitCode=1;
});
