// Fresh disposable LocalClub. A write to another game must not reset the creation form.
const {chromium,expect}=require("@playwright/test");
const assert=require("node:assert/strict");
const port=process.env.CLUB_TEST_PORT || "3137";
assert.match(port,/^[1-9]\d{0,4}$/);
const origin="http://127.0.0.1:"+port;
(async()=>{
  const browser=await chromium.launch({channel:"chrome"});
  try {
    const page=await browser.newPage({viewport:{width:320,height:780},locale:"ru-RU"});
    await page.addInitScript(()=>Object.defineProperty(window,"sessionStorage",{
      get(){throw new DOMException("Test","SecurityError");}
    }));
    await page.goto(origin+"/club/play");
    const role=page.locator("select[name=role]");
    await expect(role).toBeEnabled();
    await role.selectOption("admin");
    const field=name=>page.locator('form [name="'+name+'"]');
    await field("cutoff").selectOption("0");
    const sent=page.waitForResponse(r=>r.url()===origin+"/club/play/data");
    await page.getByRole("button",{name:"Создать игру"}).click();
    const result=await (await sent).json();
    const game=result.board.find(g=>g.id===result.changed);
    await field("capacity").fill("7");
    await field("rubles").fill("725");
    await field("order").selectOption("manual");
    const remaining=Date.parse(game.deadline)-Date.now();
    assert(remaining>0 && remaining<=61000);
    await new Promise(resolve=>setTimeout(resolve,remaining+6000));
    await page.getByRole("button",{name:"Обновить",exact:true}).click();
    const hold=page.getByRole("button",{name:"Провести игру",exact:true});
    await expect(hold).toBeEnabled();
    await hold.focus();
    await expect(hold).toBeFocused();
    await page.route("**/club/play/data",async route=>{
      const response=await route.fetch();
      await new Promise(resolve=>setTimeout(resolve,250));
      await route.fulfill({response});
    },{times:1});
    await page.keyboard.press("Enter");
    await expect(page.getByText("Игра состоится",{exact:true})).toBeVisible();
    await expect(page.getByRole("status")).toBeFocused();
    assert.deepEqual(await Promise.all(["capacity","rubles","order"].map(k=>field(k).inputValue())),["7","725","manual"]);
    console.log("Volatile game draft retained after another game was confirmed");
  } finally {await browser.close();}
})().catch(err=>{console.error(err);process.exitCode=1;});
