// Fresh disposable club with staff sign-in. Exercise both public profiles without a staff session.
const { chromium, webkit, expect } = require("@playwright/test");
const { AxeBuilder } = require("@axe-core/playwright");
const assert = require("node:assert/strict");
const path = require("node:path");
const port = process.env.CLUB_TEST_PORT;
assert(process.argv.includes("--disposable") && /^[1-9]\d{0,4}$/.test(port) && process.env.CLUB_TEST_CODES);
const base = "http://127.0.0.1:" + port + "/club";
const button = (p,name) => p.getByRole("button",{name,exact:true});
const link = (p,name) => p.getByRole("link",{name,exact:true});

async function visit(engine,width) {
  const browser = await engine.launch(engine===chromium ? {channel:"chrome"} : {});
  try {
    const context = await browser.newContext({locale:"ru-RU",viewport:{width,height:900},
      reducedMotion:width===320 ? "reduce" : "no-preference"});
    const p = await context.newPage();
    const errors = [], requests = [];
    p.on("pageerror", e=>errors.push(e.name));
    p.on("request", r=>{
      if ([base+"/play/data",base+"/wait/data"].includes(r.url()) && r.method()==="POST")
        requests.push(r.postDataJSON().actor);
    });
    const role = p.getByRole("combobox",{name:"Сменить роль"});
    async function empty(section,actor) {
      await expect(p.locator("[data-"+section+"-ready]")).toBeEnabled();
      await expect(role).toBeEnabled();
      await expect(role).toHaveValue(actor);
      assert.deepEqual(await role.locator("option").evaluateAll(items=>items.map(i=>i.value)),["player","guest"]);
      await expect(p.getByRole("heading",{name: section==="play" ? "Пока нет открытых игр" : "Очередей пока нет"})).toBeVisible();
      assert.equal(await button(p,"Перейти к созданию игры").count(),0,"Visitor offered game creation");
      assert.equal(await button(p,"Настроить очередь").count(),0,"Visitor offered queue setup");
      assert.equal(requests.at(-1),actor);
    }
    async function capture(label) {
      assert(await p.evaluate(()=>document.documentElement.scrollWidth<=innerWidth),label);
      if (process.env.CLUB_SCREENSHOTS)
        await p.screenshot({path:path.join(process.env.CLUB_SCREENSHOTS,label+"-"+width+".png"),fullPage:true});
      const {violations} = await new AxeBuilder({page:p}).analyze();
      assert.deepEqual(violations.map(v=>[v.id,v.nodes.map(n=>n.target)]),[],label);
    }
    await p.goto(base);
    await expect(role).toBeEnabled();
    await role.selectOption("guest");
    await expect(role).toBeEnabled();
    await link(p,"Открытые игры").press("Enter");
    await empty("play","guest");
    await capture("play-empty");
    await link(p,"Очередь на корт").press("Enter");
    await empty("wait","guest");
    await capture("wait-empty");
    await p.route(base+"/wait/data", r=>r.fulfill({status:503,body:"{}"}),{times:1});
    await button(p,"Обновить").press("Enter");
    const status = p.getByRole("status");
    await expect(status).toContainText("Не удалось получить список");
    await expect(status).toBeVisible();
    await expect(status).toBeFocused();
    await p.keyboard.press("Tab");
    await expect(button(p,"Обновить список")).toBeFocused();
    await p.keyboard.press("Enter");
    await empty("wait","guest");
    await expect(status).toHaveCount(0);
    await expect(button(p,"Обновить")).toBeFocused();
    await expect(button(p,"Обновить")).toBeVisible();
    await expect(button(p,"Обновить")).toBeEnabled();
    await role.selectOption("player");
    await empty("wait","player");
    await link(p,"Открытые игры").press("Enter");
    await empty("play","player");
    await role.selectOption("guest");
    await empty("play","guest");
    await p.reload();
    await empty("play","guest");
    await link(p,"Расписание").press("Enter");
    await expect(role).toBeEnabled();
    await expect(role).toHaveValue("guest");
    await link(p,"Очередь на корт").press("Enter");
    await empty("wait","guest");
    assert(requests.every(a=>a==="player" || a==="guest"));
    assert.deepEqual(errors,[]);
    console.log(engine.name(),width,"D2 public roles, empty games and queues, retry, focus, reload and axe OK");
  } finally { await browser.close(); }
}

(async()=>{
  await visit(chromium,1440);
  await visit(webkit,320);
})().catch(error=>{console.error(error);process.exitCode=1;});
