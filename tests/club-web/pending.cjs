// Fresh local fixture. No persistent browser profile. Block tab storage before hydration.
const { chromium, expect } = require("@playwright/test");
const { AxeBuilder } = require("@axe-core/playwright");
const assert = require("node:assert/strict");
const path = require("node:path");
const port = process.env.CLUB_TEST_PORT || "3137";
assert.match(port,/^[1-9]\d{0,4}$/);
const origin = "http://127.0.0.1:" + port;
const url = origin + "/club";
const button = (page, name) => page.getByRole("button", {name,exact:true});

(async () => {
  const browser = await chromium.launch({channel:"chrome"});
  try {
    const context = await browser.newContext({locale:"ru-RU",viewport:{width:320,height:780},reducedMotion:"reduce"});
    const page = await context.newPage();
    const errors = [];
    page.on("pageerror", e => errors.push(e.message));
    await page.addInitScript(() => {
      Object.defineProperty(window, "sessionStorage", { get() { throw new DOMException("Test", "SecurityError"); } });
    });
    async function send(actor,run,command) {
      const response = await context.request.post(url+"/gateway", {headers:{Origin:origin},data:{actor,run,command}});
      assert.equal(response.status(),200);
      return response.json();
    }
    const {calendar,run} = await send("player");
    const date = calendar.days[6];
    const original = {key:crypto.randomUUID(),action:"book",date,start:"11:00",court:1,coach:false,price:120000};
    const {result} = await send("player",run,original);
    await page.goto(url);
    const row = page.locator("article").filter({hasText:result.number});
    await button(row,"Оплатить").click();
    await page.route("**/club/gateway",r=>r.abort("failed"),{times:1});
    await button(page,"Подтвердить тестовую оплату").click();
    await expect(button(page,"Проверить результат")).toBeVisible();
    await expect(page.locator("a[href^='/club']")).toHaveCount(0);
    const protectedTab = () => page.evaluate(() => !window.dispatchEvent(new Event("beforeunload",{cancelable:true})));
    assert(await protectedTab());
    // Another client moves the booking before the read-only check.
    const moved = await send("admin",run,{...original,action:"move",id:result.id,version:result.version,
      key:crypto.randomUUID(),court:3,start:"19:00",price:180000});
    await button(page,"Проверить результат").focus();
    await page.keyboard.press("Enter");
    const status = page.getByRole("status").filter({hasText:"исходная версия записи изменилась"});
    await expect(status).toBeFocused();
    await expect(status).not.toContainText(/19:00|Корт 3|1\s?800/);
    await expect(row).toContainText("19:00");
    await expect(row).toContainText("Корт 3");
    await expect(page.locator("a[href^='/club']")).toHaveCount(0);
    if (process.env.CLUB_SCREENSHOTS)
      await page.screenshot({path:path.join(process.env.CLUB_SCREENSHOTS,"pending-volatile.png")});
    const {violations} = await new AxeBuilder({page}).analyze();
    assert.deepEqual(violations.map(v=>v.id),[]);
    assert.equal(await page.evaluate(()=>document.documentElement.scrollWidth>innerWidth),false);
    await button(page,"Повторить запрос").click();
    await expect(page.getByRole("status").filter({hasText:"Данные изменились"})).toBeFocused();
    await expect(row).toContainText("Без оплаты");
    await expect(page.getByRole("link",{name:"Отчёты"})).toBeVisible();
    assert.equal(await protectedTab(),false);
    assert.deepEqual(errors,[]);
    await send("admin",run,{key:crypto.randomUUID(),id:result.id,version:moved.result.version,action:"cancel"});
    console.log("Blocked storage, stale quote, unavailable navigation and restored links OK");
  } finally { await browser.close(); }
})().catch(err=>{console.error(err);process.exitCode=1;});
