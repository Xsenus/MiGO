// Isolated demo. Check the real worker and inbox UI without any messenger clients.
const { chromium, webkit, expect } = require("@playwright/test");
const { AxeBuilder } = require("@axe-core/playwright");
const assert = require("node:assert/strict");
const path = require("node:path");
const port = process.env.CLUB_TEST_PORT || "3137";
assert.match(port, /^[1-9]\d{0,4}$/);
const base = "http://127.0.0.1:" + port + "/club";
const button = (p,name) => p.getByRole("button", {name,exact:true});
const field = (p,name) => p.locator('[name="' + name + '"]');
const ready = p => p.locator("[data-channels-ready]").waitFor();
const status = p => p.getByRole("status");
async function capture(page, label) {
  if (process.env.CLUB_SCREENSHOTS)
    await page.screenshot({path: path.join(process.env.CLUB_SCREENSHOTS, label + ".png"), fullPage: true});
  assert.equal(await page.evaluate(() => document.documentElement.scrollWidth > innerWidth), false, label);
  const { violations } = await new AxeBuilder({ page }).analyze();
  assert.deepEqual(violations.map(v => [v.id, v.nodes.map(n => n.target)]), [], label);
}

async function scenario(engine, width, hour) {
  const browser = await engine.launch(engine === chromium ? {channel: "chrome"} : {});
  try {
    const context = await browser.newContext({locale: "ru-RU", viewport: {width, height: 900},
      reducedMotion: width === 320 ? "reduce" : "no-preference"});
    context.setDefaultTimeout(7500);
    const owner = await context.newPage(), player = await context.newPage(), stale = await context.newPage();
    const errors = [];
    for (const p of [owner,player,stale]) p.on("pageerror", e => errors.push(e.message));
    const post = async body => {
      const r = await context.request.post(base + "/gateway", {headers: { Origin: new URL(base).origin }, data:body});
      assert.equal(r.status(), 200);
      return r.json();
    };
    await owner.goto(base + "/settings");
    await owner.getByRole("link",{name:"Уведомления"}).click();
    await ready(owner);
    await expect(field(owner,"role")).toHaveValue("owner");
    await player.goto(base + "/channels");
    await ready(player);
    await expect(field(player,"telegram")).toBeDisabled();
    await field(owner,"telegram").selectOption("failed");
    await field(owner,"max").selectOption("delivered");
    await capture(owner,"channels-club-" + width);
    await button(owner,"Сохранить").click();
    await expect(status(owner)).toBeFocused();
    await button(player,"Обновить").click();
    await expect(field(player,"telegram")).toBeEnabled();
    await stale.goto(base + "/channels");
    await ready(stale);
    await field(stale,"max").check();
    await field(player,"telegram").press("Space");
    await field(player,"max").press("Space");
    await field(player,"preferred").selectOption("max");
    await expect(field(player,"role")).toBeDisabled();
    await button(player,"Отменить изменения").click();
    await expect(status(player)).toBeFocused();
    await expect(field(player,"max")).not.toBeChecked();
    await field(player,"telegram").check();
    await field(player,"max").check();
    await expect(field(player,"preferred")).toHaveValue("telegram");
    await capture(player, "channels-player-" + width);
    const writes = [];
    player.on("request", r => {
      if (r.url().endsWith("/channels/data") && r.method() === "POST") writes.push(r.postDataJSON());
    });
    await player.route("**/channels/data", async route => {
      assert.equal((await route.fetch()).status(),200);
      await route.abort();
    }, {times:1});
    await button(player,"Сохранить").click();
    await expect(status(player)).toContainText("Ответ потерян");
    await button(player,"Повторить запрос").click();
    await expect(status(player)).toContainText("Запрос обработан");
    assert.equal(writes.length,2);
    assert.deepEqual(writes[0],writes[1]);
    await button(stale,"Сохранить").click();
    await expect(status(stale)).toContainText("Не удалось сохранить");
    await button(stale,"Загрузить заново").click();
    await expect(field(stale,"telegram")).toBeChecked();
    const {calendar,run} = await post({actor:"player"});
    const date=calendar.days[3], start=hour + ":00", court=2;
    const slot = calendar.slots.find(s => s.date === date && s.start === start && s.court === court);
    const booking = await post({actor:"player",run, command: {action:"book", key:crypto.randomUUID(),
      date,start,court,price:slot.price,coach:false}});
    const notices = async () => (await post({actor:"player"})).calendar.notices
      .find(n => n.kind === "book" && n.date === date && n.start === start)?.deliveries;
    await expect.poll(notices,{timeout:12000}).toEqual([
      {channel:"telegram",outcome:"failed"},{channel:"max",outcome:"delivered"}]);
    await player.goto(base);
    await player.locator("details summary").click();
    await expect(player.locator("details")).toContainText("Telegram · отказ → MAX · доставлено");
    await capture(player,"channels-inbox-" + width);
    await player.getByRole("link",{name:"Настроить каналы уведомлений"}).click();
    await ready(player);
    await field(player,"telegram").uncheck();
    await field(player,"max").uncheck();
    await button(player,"Сохранить").click();
    await expect(status(player)).toContainText("Запрос обработан");
    await field(owner,"telegram").selectOption("off");
    await field(owner,"max").selectOption("off");
    await button(owner,"Сохранить").click();
    await expect(status(owner)).toContainText("Запрос обработан");
    await post({actor:"player",run,command: {action:"cancel",key:crypto.randomUUID(),
      id:booking.result.id,version:booking.result.version}});
    assert.deepEqual(errors,[]);
    console.log(engine.name(),width,"channel opt-in, conflict, exact replay, fallback, inbox, revoke and axe OK");
  } finally { await browser.close(); }
}

(async () => {
  await scenario(chromium,320,"14");
  await scenario(webkit,1440,"15");
})().catch(error => { console.error(error); process.exitCode = 1; });
