// A disposable demo club with no real profiles. The 101st game used to commit and then return 503.
const assert = require("node:assert/strict");
const { randomUUID } = require("node:crypto");
const { chromium, webkit, expect } = require("@playwright/test");
const { AxeBuilder } = require("@axe-core/playwright");
const path = require("node:path");
const port = process.env.CLUB_TEST_PORT;
assert(process.argv.includes("--disposable") && /^[1-9]\d{0,4}$/.test(port));
const origin = "http://127.0.0.1:" + port;
const base = origin + "/club";
const data = base + "/play/data";
const button = (p,name) => p.getByRole("button",{ name, exact:true });
const nav = p => p.getByRole("navigation",{name:"Страницы открытых игр",exact:true});
async function ready(p) {
  await expect(p.locator("[data-play-ready]")).toBeEnabled();
  await expect(button(p,"Обновить")).toBeEnabled();
}

async function seed() {
  async function send(url,body) {
    const response = await fetch(url,{method:"POST",headers:{ Origin:origin, "Content-Type":"application/json" },
      body:JSON.stringify(body),redirect:"error",signal:AbortSignal.timeout(7000)});
    assert.equal(response.status,200);
    return response.json();
  }
  const actor = "admin";
  const {run,calendar} = await send(base+"/gateway",{actor});
  assert.equal(calendar.bookings.length,0,"Start a new disposable club");
  const terms = {minimum:2,capacity:4,cutoffMinutes:60,fee:0,seats:{order:"fifo",minutes:15,rejoin:true}};
  for (let n=0;n<100;n++) {
    const command = {action:"create",key:randomUUID(),terms,court:n%3+1,coach:false,
      date:calendar.days[1+Math.floor(n/36)],start:String(9+Math.floor(n/3)%12).padStart(2,"0")+":00"};
    const r = await send(data,{actor,run,command});
    assert.equal(r.board.length,n+1);
    assert.equal(r.next,null);
  }
  return calendar.days[6];
}

async function capture(p,name) {
  assert(await p.evaluate(() => document.documentElement.scrollWidth <= innerWidth),"Overflow "+name);
  if (process.env.CLUB_SCREENSHOTS)
    await p.screenshot({path:path.join(process.env.CLUB_SCREENSHOTS,name+".png")});
  const {violations} = await new AxeBuilder({page:p}).analyze();
  assert.deepEqual(violations.map(v=>[v.id,v.nodes.map(n=>n.target)]),[],name);
}

async function check(engine,width,date) {
  const browser = await engine.launch(engine===chromium ? {channel:"chrome"} : {});
  try {
    const errors = [];
    const context = await browser.newContext({locale:"ru-RU",viewport:{width,height:900},
      reducedMotion:width===320 ? "reduce" : "no-preference"});
    const p = await context.newPage();
    p.on("pageerror",error=>errors.push(error.name));
    await p.goto(base+"/play");
    await ready(p);
    const cards = p.getByRole("article");
    const status = p.getByRole("status");
    if (engine===chromium) {
      await p.locator("select[name=role]").selectOption("admin");
      await ready(p);
      await expect(cards).toHaveCount(100);
      await expect(nav(p)).toHaveCount(0);
      await p.locator("select[name=date]").selectOption(date);
      await p.locator("select[name=start]").selectOption("18:00");
      await p.locator("input[name=rubles]").fill("0");
      await button(p,"Создать игру").press("Enter");
      await expect(cards).toHaveCount(1);
      await expect(status).toContainText("Изменения сохранены");
      await expect(status).toBeFocused();
    } else {
      await expect(cards).toHaveCount(100);
      await p.evaluate(()=>{ document.documentElement.style.fontSize="125%"; });
      await capture(p,"games-first-"+width);
      await p.route(data,route=>route.fulfill({status:503,body:"{}"}),{times:1});
      await button(nav(p),"Следующие игры").press("Enter");
      await expect(status).toContainText("Не удалось открыть");
      await expect(status).toBeFocused();
      await expect(cards).toHaveCount(100);
      await capture(p,"games-retry-"+width);
      await p.keyboard.press("Tab");
      await expect(button(p,"Повторить переход")).toBeFocused();
      await p.keyboard.press("Enter");
      await expect(cards).toHaveCount(1);
      await expect(status).toBeFocused();
      await button(p,"Записаться бесплатно").press("Enter");
      await expect(cards).toContainText("Вы в игре");
    }
    await ready(p);
    await expect(cards).toContainText("18:00");
    await capture(p,"games-last-"+width);
    const refreshed = p.waitForResponse(r=>r.url()===data && r.request().method()==="POST");
    await button(p,"Обновить").press("Enter");
    await refreshed;
    await ready(p);
    await expect(status).toHaveCount(0);
    await expect(cards).toHaveCount(1);
    await button(nav(p),"Предыдущие игры").focus();
    await expect(button(nav(p),"Предыдущие игры")).toBeFocused();
    await p.keyboard.press("Enter");
    await expect(cards).toHaveCount(100);
    await expect(status).toBeFocused();
    if (width===1440) await capture(p,"games-first-"+width);
    await button(p.getByRole("navigation",{name:"Страницы после списка игр"}),"Следующие игры").press("Enter");
    await expect(cards).toHaveCount(1);
    await expect(status).toBeFocused();
    if (width===320) await expect(cards).toContainText("Вы в игре");
    assert.deepEqual(errors,[]);
    console.log(engine.name(),width,"Open Play pages, 101 games, navigation both ways, refresh, focus and axe OK");
  } finally { await browser.close(); }
}

(async()=>{
  const date = await seed();
  await check(chromium,1440,date);
  await check(webkit,320,date);
})().catch(error=>{console.error(error);process.exitCode=1;});
