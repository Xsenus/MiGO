// Use a fresh synthetic staff club with linked-roster.json.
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
const title = "Мои сеансы";
const endpoint = base+"/devices";
const empty = "Других активных сеансов нет.";

async function scenario(engine,width) {
  const browser = await engine.launch(engine===chromium ? {channel:"chrome"} : {});
  try {
    async function signIn(index,actor) {
      const context=await browser.newContext({locale:"ru-RU",viewport:{width,height:820},
        reducedMotion:width===320 ? "reduce":"no-preference"});
      context.setDefaultTimeout(7500);
      const page=await context.newPage();
      await page.goto(base);
      await page.locator("#staff-code").fill(codes[index]);
      await button(page,"Войти").press("Enter");
      if (actor) {
        await page.locator("#login-assignment").selectOption(actor);
        await button(page,"Войти").press("Enter");
      }
      await button(page,title).waitFor();
      return page;
    }
    if (process.argv.includes("--pages")) {
      // Login in ten separate browsers. The 8th most recent then signs out
      // while the first page is open. Its cursor must still lead to 9 and 10.
      const owner=await signIn(0);
      const others=[];
      for (let i=0;i<10;i++) others.push(await signIn(0));
      const dialog=owner.getByRole("dialog");
      const ends=dialog.getByRole("button",{name:/^Завершить сеанс [A-F0-9]{8}$/});
      const names=()=>ends.evaluateAll(rows=>rows.map(row=>row.getAttribute("aria-label")));
      await owner.setViewportSize({width:375,height:720});
      await button(owner,title).press("Enter");
      await expect(ends).toHaveCount(8);
      const first=await names();
      await button(others[2],"Выйти").press("Enter");
      await others[2].locator("#staff-code").waitFor();
      await button(dialog,"Дальше").press("Enter");
      await expect(ends).toHaveCount(2);
      assert.equal(new Set([...first,...await names()]).size,10);
      await ends.last().press("Enter");
      await owner.keyboard.press("Escape");
      await expect(ends.last()).toBeFocused();
      assert(await ends.last().evaluate(b=>{
        const r=b.getBoundingClientRect();
        return r.top>=0 && r.bottom<=innerHeight;
      }));
      await button(dialog,"Назад").press("Enter");
      await expect(ends).toHaveCount(8);
      assert.deepEqual((await names()).slice(0,7),first.slice(0,7));
      await button(dialog,"Дальше").press("Enter");
      await expect(ends).toHaveCount(1);
      await ends.press("Enter");
      await dialog.locator("#end-code").fill(codes[0]);
      await button(dialog,"Завершить сеанс").press("Enter");
      await dialog.getByText(/больше не активен/).waitFor();
      await expect(ends).toHaveCount(8);
      await expect(button(dialog,"Дальше")).toHaveCount(0);
      await others[0].reload();
      await others[0].locator("#staff-code").waitFor();
      await owner.route(endpoint,route=>route.fulfill({status:403,body:""}),{times:1});
      await button(dialog,"Обновить список").press("Enter");
      await owner.getByText(/Проверьте список входов/).waitFor();
      await expect(dialog).toHaveCount(0);
      await expect(owner.getByRole("heading",{level:1})).toBeFocused();
      for (const other of [owner,...others.filter((_,i)=>i!==0 && i!==2)]) {
        await button(other,"Выйти").press("Enter");
        await other.locator("#staff-code").waitFor();
      }
      console.log("Ten other sessions, expired cursor, back, exact last target, denial and focus OK");
      return;
    }
    const p = await signIn(8,"coach");
    const second = await signIn(8,"coach");
    const finance = await signIn(8,"finance");
    const peer = await signIn(4);
    const open=button(p,title);
    const modal=p.getByRole("dialog");
    const row=modal.getByRole("button",{name:/^Завершить сеанс [A-F0-9]{8}$/});
    const code=modal.locator("#end-code");
    let ends=0,checks=0;
    const errors=[];
    p.on("pageerror",error=>errors.push(error.name));
    p.on("request",r=>{
      if (r.url()===endpoint) {
        const {action}=r.postDataJSON();
        if (action==="end") ends++;
        if (action==="check") checks++;
      }
    });
    async function audit(label) {
      await p.evaluate(()=>document.fonts.ready);
      assert(await modal.evaluate(d=>d.scrollWidth<=d.clientWidth &&
        document.documentElement.scrollWidth<=innerWidth &&
        [...d.querySelectorAll("input,button")].every(e=>e.offsetHeight>=44) &&
        d.contains(document.activeElement)));
      if (process.env.CLUB_SCREENSHOTS)
        await p.screenshot({path:path.join(process.env.CLUB_SCREENSHOTS,"sessions-"+label+"-"+width+".png")});
      const {violations}=await new AxeBuilder({page:p}).analyze();
      assert.deepEqual(violations.map(v=>v.id),[]);
    }
    for (const other of [finance,peer]) {
      await button(other,title).press("Enter");
      await other.getByText(empty).waitFor();
      await other.keyboard.press("Escape");
    }
    await p.route(endpoint,route=>route.fulfill({status:503,body:""}),{times:1});
    await open.press("Enter");
    await button(modal,"Повторить").press("Enter");
    await expect(row).toHaveCount(1);
    await expect(modal.getByRole("heading",{name:title})).toBeFocused();
    await audit("list");
    await row.press("Enter");
    await expect(code).toBeFocused();
    await audit("confirm");
    await p.keyboard.press("Escape");
    await expect(row).toBeFocused();
    await p.keyboard.press("Escape");
    await expect(open).toBeFocused();
    await p.keyboard.press("Enter");
    await row.press("Enter");
    await code.fill(codes[4]);
    await code.press("Enter");
    await modal.getByText(/Код не подошёл/).waitFor();
    await expect(code).toBeFocused();
    assert(await code.evaluate(input=>!input.value));
    await p.route(endpoint,async route=>{
      const response=await route.fetch();
      assert.equal(response.status(),200);
      await route.fulfill({status:200,body:"{"});
    },{times:1});
    await code.fill(codes[8]);
    await code.press("Enter");
    await button(modal,"Проверить сеанс").waitFor();
    assert.equal(ends,2);
    await expect(code).toHaveCount(0);
    await button(modal,"Проверить сеанс").press("Enter");
    await expect(modal.getByText(empty)).toBeVisible({timeout:7500});
    await modal.getByText(/больше не активен/).waitFor();
    assert.equal(ends,2);
    assert.equal(checks,1);
    await audit("done");
    await p.keyboard.press("Escape");
    await expect(open).toBeFocused();
    await second.reload();
    await second.locator("#staff-code").waitFor();
    for (const other of [finance,peer,p]) {
      await other.reload();
      await button(other,title).waitFor();
      await button(other,"Выйти").press("Enter");
      await other.locator("#staff-code").waitFor();
    }
    assert.deepEqual(errors,[]);
    console.log(engine.name(),width,"linked coach & finance, peer, retry, lost response, focus, axe OK");
  } finally { await browser.close(); }
}

(async()=>{
  await scenario(chromium,1440);
  if (!process.argv.includes("--pages")) await scenario(webkit,320);
})().catch(error=>{
  console.error(error.name,String(error.message).split("\n").slice(0,4).join(" ").replace(/[a-f0-9]{24,}/gi,"…"),
    error.stack?.split("\n").filter(l=>l.includes("staff-devices.cjs")).slice(-2));
  process.exitCode=1;
});
