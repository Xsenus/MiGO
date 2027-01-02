// Fresh, disposable local runner only. Set up a repair using the ordinary same-origin test API.
const { chromium, webkit, expect } = require("@playwright/test");
const { AxeBuilder } = require("@axe-core/playwright");
const assert = require("node:assert/strict");
const path = require("node:path");
const port = process.env.CLUB_TEST_PORT || "3137";
assert.match(port, /^[1-9]\d{0,4}$/);
const origin = "http://127.0.0.1:" + port;
const base = origin + "/club";
const button = (page, name) => page.getByRole("button", { name, exact: true });
const ready = async p => {
  await expect(p.locator("[data-wait-ready]")).toBeEnabled();
  await expect(p.locator("select[name=role]")).toBeEnabled();
};
async function capture(page, name) {
  if (process.env.CLUB_SCREENSHOTS)
    await page.screenshot({path: path.join(process.env.CLUB_SCREENSHOTS, name + ".png"), fullPage: true});
  assert.equal(await page.evaluate(() => document.documentElement.scrollWidth > innerWidth), false, name);
  const { violations } = await new AxeBuilder({page}).analyze();
  assert.deepEqual(violations.map(v => [v.id,v.nodes.map(n => n.target)]), [], name);
}

(async () => {
  const desktop = await chromium.launch({channel:"chrome"});
  const mobile = await webkit.launch();
  try {
    const view = async (browser,width,height) =>
      (await browser.newContext({locale:"ru-RU",viewport:{width,height}})).newPage();
    const staff = await view(desktop,1440,960);
    const player = await view(mobile,390,860);
    const other = await view(desktop,320,780);
    const errors = [];
    async function calendar(data) {
      const result = await staff.request.post(base + "/gateway", { headers:{Origin:origin}, data:{actor:"admin", ...data} });
      assert.equal(result.status(), 200);
      return result.json();
    }
    const initial = await calendar();
    const date = initial.calendar.days[5];
    const command = async cmd => calendar({run:initial.run, command:{key:crypto.randomUUID(), ...cmd}});
    const repair = (await command({action:"repair",date,start:"14:00",court:1})).result;
    for (const page of [staff,player,other]) {
      page.setDefaultTimeout(6000);
      page.on("pageerror", e => errors.push(e.message));
      await page.goto(base);
      await page.getByRole("link",{name:"Очередь на корт"}).click();
      await ready(page);
    }
    await button(staff, "Настроить очередь").click();
    await ready(staff);
    await staff.locator("select[name=target]").selectOption([date,"14:00",1,true].join("/"));
    await staff.locator("input[name=rejoin]").uncheck();
    await capture(staff,"wait-create");
    await button(staff, "Открыть очередь").click();
    await ready(staff);
    await expect(staff.getByRole("status")).toBeFocused();
    await player.route("**/club/wait/data", r=>r.abort("failed"), {times:1});
    await button(player, "Обновить").click();
    await expect(player.getByRole("status")).toBeFocused();
    await button(player,"Обновить список").click();
    await ready(player);
    await button(player,"Встать в очередь").focus();
    await player.keyboard.press("Enter");
    await ready(player);
    await expect(player.getByRole("article")).toContainText("Вы в очереди");
    await capture(player,"wait-queued");
    await command({action:"cancel",id:repair.id,version:repair.version});
    await other.locator("select[name=role]").selectOption("guest");
    await ready(other);
    await expect(other.getByRole("article")).toContainText("Ждём ответа");
    await expect(button(other,"Принять приглашение")).toHaveCount(0);
    await capture(other,"wait-private");
    await player.emulateMedia({reducedMotion:"reduce"});
    await button(player,"Обновить").click();
    await ready(player);
    await capture(player,"wait-offer");
    await button(player,"Принять приглашение").focus();
    await player.keyboard.press("Enter");
    await expect(player.getByRole("dialog")).toBeVisible();
    await capture(player,"wait-review");
    await player.keyboard.press("Escape");
    await expect(button(player,"Принять приглашение")).toBeFocused();
    const courtOffer=player.getByRole("article").filter({has:button(player,"Принять приглашение")});
    await expect(courtOffer.getByText("Ваше приглашение",{exact:true})).toBeVisible();
    await expect(courtOffer.getByText(/^Ответьте до /)).toBeVisible();
    await expect(courtOffer.getByText(/^Ваше место до /)).toHaveCount(0);
    for (const label of ["Принять приглашение","Отказаться"]) {
      await expect(button(courtOffer,label)).toHaveAccessibleDescription(/Корт 1 с тренером .*за час .*Ответьте до /);
    }
    await player.emulateMedia({reducedMotion:"no-preference"});
    await button(player,"Принять приглашение").click();
    await expect(player.getByRole("dialog").locator("dl dd")).toHaveText([/1\s*200\s*₽/, /800\s*₽/, /2\s*000\s*₽/]);
    const calls = [];
    player.on("request", r => {
      if (r.url() === base + "/gateway") calls.push(r.postDataJSON());
    });
    await player.route("**/club/gateway", async r => {
      const result = await r.fetch();
      assert.equal(result.status(),200);
      await r.abort("failed");
    },{times:1});
    await button(player,"Подтвердить бронь").click();
    await expect(button(player,"Проверить бронь")).toBeVisible();
    await expect(button(player,"Повторить запрос")).toHaveCount(0);
    await player.reload();
    await ready(player);
    await expect(player.getByRole("status")).toContainText("Бронь подтверждена");
    await expect(player.getByRole("article")).toContainText("Ваша бронь");
    await expect(button(player,"Встать в очередь")).toHaveCount(0);
    await expect(player.getByRole("status")).toBeFocused();
    assert.equal(calls.length,2);
    assert.equal(calls[0].requirePublic,true);
    assert.equal(calls[0].command.expectedCourtPrice,120000);
    assert.equal(calls[0].command.price,200000);
    assert.deepEqual(calls[1], {actor:"player",requirePublic:true,run:calls[0].run,lookup:calls[0].command});
    const rows = (await calendar()).calendar.bookings.filter(b=>b.date===date && b.start==="14:00" && b.status==="confirmed");
    assert.equal(rows.length,1);
    assert(rows[0].coach && rows[0].payment==="unpaid" && rows[0].price===200000);
    await capture(player,"wait-booked");
    await player.getByRole("link",{name:"К моим бронированиям"}).click();
    await expect(player.locator("#records")).toContainText(rows[0].number);
    assert.deepEqual(errors,[]);
    console.log("Court wait: role isolation, retry, reduced motion, dialog focus, lost acceptance and axe OK");
  } finally { await desktop.close(); await mobile.close(); }
})().catch(err=>{console.error(err);process.exitCode=1;});
