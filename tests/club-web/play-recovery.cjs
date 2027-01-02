// D2 only. A second player's write must not erase the first player's unconfirmed request.
const { chromium, webkit, expect } = require("@playwright/test");
const { AxeBuilder } = require("@axe-core/playwright");
const assert = require("node:assert/strict");
const fs = require("node:fs");
const path = require("node:path");
const port = process.env.CLUB_TEST_PORT;
assert(process.argv.includes("--disposable") && /^[1-9]\d{0,4}$/.test(port));
const base = "http://127.0.0.1:" + port + "/club";
const source = fs.readFileSync(process.env.CLUB_TEST_CODES,"utf8").replaceAll("\r\n","\n");
assert(source.startsWith("MiGO · " + base + "/staff\n"));
const codes = source.match(/^[a-f0-9]{24}$/gm);
assert.equal(codes?.length,8);
const button = (p,name) => p.getByRole("button",{name,exact:true});
const link = (p,name) => p.getByRole("link",{name,exact:true});
const role = p => p.getByRole("combobox",{name:"Сменить роль"});
const status = p => p.getByRole("status");

async function scenario(engine,width,hour) {
  const browser = await engine.launch(engine===chromium ? {channel:"chrome"} : {});
  try {
    async function page() {
      const context = await browser.newContext({locale:"ru-RU",viewport:{width,height:900},
        reducedMotion:width===320 ? "reduce" : "no-preference"});
      return context.newPage();
    }
    const admin = await page();
    await admin.goto(base+"/staff");
    await admin.locator("#staff-code").fill(codes[2]);
    await button(admin,"Войти").press("Enter");
    await link(admin,"Открытые игры").press("Enter");
    await expect(admin.locator("[data-play-ready]")).toBeEnabled();
    const date = await admin.locator("select[name=date] option").nth(3).getAttribute("value");
    const start = hour+":00";
    await admin.locator("select[name=date]").selectOption(date);
    await admin.locator("select[name=start]").selectOption(start);
    await admin.locator("input[name=rubles]").fill("470");
    await button(admin,"Создать игру").press("Enter");
    await expect(status(admin)).toContainText("Изменения сохранены");
    await admin.goto(base+"/wait");
    await expect(admin.locator("[data-wait-ready]")).toBeEnabled();
    await admin.locator("select[name=target]").selectOption([date,start,1,false].join("/"));
    await button(admin,"Открыть очередь").press("Enter");
    await expect(status(admin)).toContainText("Изменения сохранены");

    for (const [section,title,action,confirmed] of [
      ["play","Открытые игры",/^Записаться за 470/,"Вы в игре"],
      ["wait","Очередь на корт","Встать в очередь","Вы в очереди"],
    ]) {
      const p = await page();
      const data = base+"/"+section+"/data";
      const errors = [], writes = [];
      const card = p.getByRole("article").filter({has:p.getByRole("heading",{name:new RegExp(start+"–")})});
      const ready = async actor => {
        await expect(p.locator("[data-"+section+"-ready]")).toBeEnabled();
        await expect(role(p)).toHaveValue(actor);
      };
      p.on("pageerror", e=>errors.push(e.name));
      p.on("request", r=>{
        if (r.url()===data && r.method()==="POST" && r.postDataJSON().command) writes.push(r.postDataJSON());
      });
      await p.goto(base+"/"+section);
      await ready("player");
      await role(p).selectOption("guest");
      await ready("guest");
      // The server accepted this write. Only the response is lost.
      await p.route(data,async r=>{
        const reply = await r.fetch();
        assert.equal(reply.status(),200);
        await r.fulfill({status:503,body:"{}"});
      },{times:1});
      const send = () => card.getByRole("button",{name:action,exact:true}).press("Enter");
      const legacy = engine===webkit && section==="wait";
      async function summary(restored = false) {
        const feedback = status(p);
        await expect(feedback).toContainText(section==="play" ? "Запись на игру" : "Заявка на корт");
        if (legacy && restored) {
          await expect(feedback).not.toContainText(selectedDay);
          await expect(feedback).not.toContainText(start+"–");
          await expect(feedback).not.toContainText("Корт 1");
        } else {
          await expect(feedback.getByText(selectedTitle+" · Корт 1",{exact:true})).toBeVisible();
        }
        await expect(feedback).toContainText("Женя");
        if (section==="play") await expect(feedback).toContainText(/470\s*₽ за место/);
        else await expect(feedback).not.toContainText("₽");
        assert(await p.evaluate(()=>document.documentElement.scrollWidth<=innerWidth));
      }
      const selectedDay = new Intl.DateTimeFormat("ru-RU",{day:"numeric",month:"long",timeZone:"UTC"}).format(new Date(date));
      const selectedEnd = String(Number(start.slice(0,2))+1).padStart(2,"0")+":00";
      const selectedTitle = selectedDay+" · "+start+"–"+selectedEnd;
      const slotHeading = card.getByRole("heading",{level:2,name:selectedTitle,exact:true});
      const slotLabel = section==="play"
        ? card.getByText(/^Корт 1 · 470\s*₽ за место$/)
        : card.getByText(/^Корт 1 без тренера ·/);
      await expect(slotHeading).toBeVisible();
      await expect(slotLabel).toBeVisible();
      await send();
      await expect(status(p)).toContainText("Ответ не получен");
      await summary();
      await expect(status(p)).toBeFocused();
      if (legacy) {
        // Simulate updating an older tab with a single saved command for the whole section.
        await p.evaluate(section=>{
          const name="migo."+section+".pending";
          const pending=sessionStorage.getItem(name+".guest");
          if (!pending) throw new Error("Missing guest request");
          const {actor,run,command}=JSON.parse(pending);
          sessionStorage.setItem(name,JSON.stringify({actor,run,command}));
          sessionStorage.removeItem(name+".guest");
        },section);
      }
      // Take the first keyboard action as soon as the restored prompt is in the DOM.
      // A late focus effect must not take Enter away from the schedule link.
      await p.addInitScript(pagePath=>{
        if (location.pathname!==pagePath) return;
        const observer=new MutationObserver(()=>{
          // A later normal navigation opens the other player's board.
          if (document.querySelector("[data-play-ready],[data-wait-ready]")) {
            observer.disconnect();
            return;
          }
          const prompt=document.querySelector('[role=status] button');
          const schedule=document.querySelector('nav a[href="/club"]');
          if (prompt?.textContent!=="Повторить запрос" || !schedule) return;
          observer.disconnect();
          const focused=prompt.closest('[role=status]')===document.activeElement;
          schedule.focus();
          schedule.dataset.firstFocus=focused ? "notice" : "other";
        });
        observer.observe(document,{subtree:true,childList:true});
      },"/club/"+section);
      await p.reload();
      await expect(button(p,"Повторить запрос")).toBeVisible();
      await expect(role(p)).toHaveValue("guest");
      assert.equal(writes.length,1);
      const schedule=link(p,"Расписание");
      await expect(schedule).toHaveAttribute("data-first-focus","notice");
      await expect(schedule).toBeFocused();
      await p.keyboard.press("Enter");
      await expect(p.locator("[data-club-calendar]")).toBeVisible();
      await expect(role(p)).toBeEnabled();
      await role(p).selectOption("player");
      await expect(role(p)).toBeEnabled();
      await link(p,title).press("Enter");
      await ready("player");
      await expect(button(p,"Повторить запрос")).toHaveCount(0);
      await send();
      await expect(card).toContainText(confirmed);
      await ready("player");
      assert.deepEqual(writes.map(r=>r.actor),["guest","player"]);
      await role(p).selectOption("guest");
      await expect(button(p,"Повторить запрос")).toBeVisible();
      await expect(status(p)).toBeFocused();
      await expect(role(p)).toBeDisabled();
      await summary(true);
      await expect(p.getByRole("article")).toHaveCount(0);
      assert.equal(writes.length,2);
      if (process.env.CLUB_SCREENSHOTS)
        await p.screenshot({path:path.join(process.env.CLUB_SCREENSHOTS,section+"-pending-"+width+".png"),fullPage:true});
      const {violations} = await new AxeBuilder({page:p}).analyze();
      assert.deepEqual(violations.map(v=>v.id),[]);
      await p.keyboard.press("Tab");
      await expect(button(p,"Повторить запрос")).toBeFocused();
      await p.keyboard.press("Enter");
      await expect(card).toContainText(confirmed);
      await expect(slotHeading).toBeVisible();
      await expect(slotLabel).toBeVisible();
      assert.equal(writes.length,3);
      assert.deepEqual(writes[2],writes[0]);
      assert.deepEqual(Object.keys(writes[2]).sort(),["actor","command","requirePublic","run"]);
      assert.equal(writes[2].requirePublic,true);
      if (section==="play") assert.equal(writes[2].command.fee,47000);
      assert.notEqual(writes[2].command.key,writes[1].command.key);
      await expect(card).toContainText(section==="play" ? "2 из 4" : "В очереди 2");
      await p.reload();
      await ready("guest");
      await expect(button(p,"Повторить запрос")).toHaveCount(0);
      await expect(card).toContainText(confirmed);
      await expect(slotHeading).toBeVisible();
      await expect(slotLabel).toBeVisible();
      assert.equal(writes.length,3);
      assert.deepEqual(errors,[]);
      console.log(engine.name(),width,section,"lost acknowledgement, two profiles, one replay, reload and axe OK");
      await p.close();
    }
  } finally { await browser.close(); }
}

(async()=>{
  await scenario(chromium,1440,13);
  await scenario(webkit,320,14);
})().catch(error=>{console.error(error);process.exitCode=1;});
