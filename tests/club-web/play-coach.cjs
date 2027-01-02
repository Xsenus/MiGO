// Fresh, disposable eight-person club only. No real credentials or payments.
const { chromium, webkit, expect } = require("@playwright/test");
const { AxeBuilder } = require("@axe-core/playwright");
const assert = require("node:assert/strict");
const path = require("node:path");
const fs = require("node:fs");
const port = process.env.CLUB_TEST_PORT;
assert(process.argv.includes("--disposable") && /^[1-9]\d{0,4}$/.test(port));
const base = "http://127.0.0.1:" + port + "/club";
const source = fs.readFileSync(process.env.CLUB_TEST_CODES,"utf8").replaceAll("\r\n","\n");
assert(source.startsWith("MiGO · " + base + "/staff\n"));
const codes = source.match(/^[a-f0-9]{24}$/gm);
assert.equal(codes?.length,8);
const button = (p,name) => p.getByRole("button",{ name, exact:true });
const ready = p => expect(p.locator("[data-play-ready]")).toBeEnabled();
const coach = p => p.locator("select[name=coachId]");
const start = p => p.locator("select[name=start]");
const send = p => button(p,"Создать игру").press("Enter");
const status = p => p.getByRole("status");
const data = base + "/play/data";

async function capture(p,name) {
  assert(await p.evaluate(() => document.documentElement.scrollWidth <= innerWidth),"Overflow " + name);
  if (process.env.CLUB_SCREENSHOTS)
    await p.screenshot({path:path.join(process.env.CLUB_SCREENSHOTS,name+".png"),fullPage:true});
  const { violations } = await new AxeBuilder({page:p}).analyze();
  assert.deepEqual(violations.map(v=>[v.id,v.nodes.map(n=>n.target)]),[],name);
}

async function scenario(engine,width,hour) {
  const browser = await engine.launch(engine===chromium ? {channel:"chrome"} : {});
  const errors = [];
  async function login(person,link) {
    const context = await browser.newContext({locale:"ru-RU",viewport:{width,height:900},
      reducedMotion:width===320 ? "reduce" : "no-preference"});
    const p = await context.newPage();
    p.on("pageerror",error=>errors.push(error.name));
    await p.goto(base+"/staff");
    await p.locator("#staff-code").fill(codes[person-1]);
    await button(p,"Войти").press("Enter");
    await p.getByRole("link",{name:link,exact:true}).press("Enter");
    return p;
  }
  try {
    const admin = await login(3,"Открытые игры");
    const peer = await login(4,"Открытые игры");
    await Promise.all([ready(admin),ready(peer)]);
    const at = hour + ":00";
    const later = (hour+1) + ":00";
    const named = (await coach(admin).locator("option[value='6']").innerText()).trim();
    assert(named.length>0);
    for(const p of [admin,peer]) {
      await coach(p).focus();
      await coach(p).selectOption("6");
      await expect(coach(p)).toBeFocused();
      await expect(p.locator("#play-trainer")).toContainText(named);
      if (p===peer) await p.locator("select[name=court]").selectOption("2");
      await coach(p).press("Tab");
      await expect(start(p)).toBeFocused();
      await start(p).selectOption(at);
      await p.locator("input[name=rubles]").fill("750");
    }
    const widths = width===320 ? [390,320] : [768,799,800,801,820,1440];
    for(const w of widths) {
      await admin.setViewportSize({width:w,height:900});
      await start(admin).focus();
      await capture(admin,"coach-select-"+w);
    }
    if(width===320) {
      await admin.evaluate(()=>document.documentElement.style.fontSize="125%");
      await capture(admin,"coach-large-"+width);
      await admin.evaluate(()=>document.documentElement.style.fontSize="");
    }

    // A second administrator takes the same coach on a different court.
    await send(peer);
    await expect(status(peer)).toContainText("Изменения сохранены");
    await send(admin);
    await expect(status(admin)).toContainText("Корт или тренер уже заняты");
    await expect(status(admin)).toBeFocused();
    await expect(coach(admin)).toHaveValue("6");
    await expect(start(admin)).toHaveValue(at);
    await capture(admin,"coach-busy-"+width);
    await admin.route(base + "/gateway",r=>r.fulfill({status:503}),{times:1});
    await button(admin,"Обновить список").press("Enter");
    await expect(status(admin)).toContainText("Не удалось обновить свободное время");
    await expect(status(admin)).toBeFocused();
    await expect(coach(admin)).toBeDisabled();
    await expect(coach(admin)).toHaveValue("6");
    await button(admin,"Обновить список").press("Enter");
    await ready(admin);
    await expect(status(admin)).toContainText("Список обновлён");
    await expect(status(admin)).toBeFocused();
    await admin.getByRole("link",{name:"К созданию игры"}).press("Enter");
    await expect(admin.locator("#new-game")).toBeFocused();
    await admin.keyboard.press("Tab");
    await expect(admin.locator("select[name=date]")).toBeFocused();
    await expect(start(admin)).toHaveValue("");
    await expect(start(admin).locator('option[value="'+at+'"]')).toHaveCount(0);
    await expect(button(admin,"Создать игру")).toBeDisabled();
    await expect(admin.locator("input[name=rubles]")).toHaveValue("750");
    await coach(admin).selectOption("5");
    await expect(start(admin).locator('option[value="'+at+'"]')).toHaveCount(1);
    await coach(admin).selectOption("6");
    await start(admin).selectOption(later);

    // Loss after commit must only read the original creation and the exact named assignment.
    let saved, original;
    await admin.route(data,async route=>{
      original = route.request().postDataJSON().command;
      const response = await route.fetch();
      assert.equal(response.status(),200);
      saved = (await response.json()).changed;
      await route.fulfill({status:503,json:{error:"unavailable"}});
    },{times:1});
    await send(admin);
    await expect(status(admin)).toContainText("Ответ не получен");
    await expect(status(admin)).toBeFocused();
    const calls = [];
    const watch = r => { if (r.url()===data) calls.push(r.postDataJSON()); };
    admin.on("request",watch);
    const response = admin.waitForResponse(r=>r.url()===data && r.request().postDataJSON().from===saved);
    await button(admin,"Проверить заявку").press("Enter");
    await expect(status(admin)).toContainText("Клуб создал игру");
    const result = await (await response).json();
    admin.off("request",watch);
    assert(saved && result.changed===null && result.key===null);
    assert.deepEqual(calls,[{actor:"admin",run:result.run,lookup:original},{actor:"admin",run:result.run,from:saved}]);
    const rows = result.board.filter(g=>g.id===saved);
    assert.equal(rows.length,1);
    assert.deepEqual([rows[0].coachId,rows[0].start,rows[0].terms.fee],[6,later,75000]);
    // Another game's cutoff may be the exact same time. Match only the start in the heading.
    const onCourtOne = (page,time) => page.getByRole("article").filter({
      has:page.getByRole("heading",{name:new RegExp(time+"–")})
    }).filter({hasText:"Корт 1"});
    const match = onCourtOne(admin,later);
    await expect(match).toHaveCount(1);
    await expect(match).toContainText(named);
    await expect(status(admin)).toBeFocused();
    await admin.reload();
    await ready(admin);
    await expect(match).toContainText(named);
    await capture(admin,"coach-saved-"+width);
    await coach(admin).selectOption("auto");
    await expect(admin.locator("#play-trainer")).toContainText("первого свободного");
    await start(admin).selectOption(at);
    const autoResponse = admin.waitForResponse(data);
    await send(admin);
    await expect(status(admin)).toContainText("Изменения сохранены");
    const auto = await (await autoResponse).json();
    assert.equal(auto.board.find(g=>g.id===auto.changed).coachId,5);
    await expect(onCourtOne(admin,at))
      .toContainText((await coach(admin).locator("option[value='5']").innerText()).trim());
    for(const id of [5,6]) {
      const trainer = await login(id,"Мои тренировки");
      const shifts = trainer.getByRole("region",{name:"Мои смены"}).getByRole("button");
      await shifts.nth(1).press("Enter");
      await expect(shifts.nth(1)).toHaveAttribute("aria-pressed","true");
      const lessons = onCourtOne(trainer,later);
      await expect(lessons).toHaveCount(id===6?1:0);
      if(id===6) {
        await expect(lessons).toContainText("Open Play");
        await capture(trainer,"coach-shifts-"+width);
      }
    }
    assert.deepEqual(errors,[]);
    console.log(engine.name(),width,"named and automatic coach, collision, 503, lost reply, readback, personal shift, keyboard and axe OK");
  } finally {await browser.close();}
}

(async()=>{
  await scenario(chromium,1440,10);
  await scenario(webkit,320,15);
})().catch(error=>{
  // Never report a field value from the sign-in page.
  console.error(error.name,error.stack?.split("\n").filter(l=>l.includes("play-coach.cjs")));
  if(error.code==="ERR_ASSERTION" && Array.isArray(error.actual)) console.error(error.actual);
  process.exitCode=1;
});
