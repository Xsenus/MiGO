// Separate fresh instance using linked-roster.json. Only synthetic employees.
const { chromium, webkit, expect, request } = require("@playwright/test");
const assert = require("node:assert/strict");
const port = process.env.CLUB_TEST_PORT;
assert.match(port, /^[1-9]\d{0,4}$/);
const base = "http://127.0.0.1:" + port + "/club/staff";
const source = require("node:fs").readFileSync(process.env.CLUB_TEST_CODES,"utf8").replaceAll("\r\n","\n");
assert(source.startsWith("MiGO · " + base + "\n"));
const codes = source.match(/^[0-9a-f]{24}$/gm);
assert.equal(codes?.length, 9);
const name = require("./linked-roster.json").people[0].name;
const endpoint = "**/club/staff/data";
const button = (page, name) => page.getByRole("button",{name,exact:true});
const refresh = page => page.evaluate(() => { document.dispatchEvent(new Event("visibilitychange")); });

async function login(page, id) {
  await page.goto(base);
  await page.getByLabel("Личный код").fill(codes[id]);
  await button(page,"Войти").click();
  if (id === 8) {
    await page.getByLabel("Роль в клубе").selectOption("coach");
    await button(page,"Войти").click();
  }
  await button(page,"Выйти").waitFor();
}

async function scenario(engine) {
  const browser = await engine.launch(engine === chromium ? {channel:"chrome"} : {});
  let isolated;
  try {
    const owner = await browser.newPage();
    const page = await browser.newPage();
    const other = await browser.newPage();
    for (const tab of [owner,page,other]) tab.setDefaultTimeout(7500);
    const change = button(page,"Сменить роль");
    const pause = button(owner,"Приостановить доступ · "+name+" · Финансы");
    const restore = button(owner,"Восстановить доступ · "+name+" · Финансы");
    const coach = page.getByRole("link",{name:"Мои тренировки"});
    const finance = page.getByRole("link",{name:"Сверка платежей"});
    const code = page.getByLabel("Личный код");

    async function setEnabled(enabled) {
      await (enabled ? restore : pause).click();
      await button(owner,enabled ? "Вернуть доступ" : "Завершить сеансы").click();
      await (enabled ? pause : restore).waitFor();
    }
    await login(owner,0);
    await login(other,8);
    await login(page,8);
    await change.click();
    await setEnabled(false);
    await code.fill(codes[8]);
    await button(page,"Подтвердить смену").click();
    await expect(page.locator("#change-note")).toContainText("Роль недоступна");
    await page.keyboard.press("Escape");
    await page.reload();
    await coach.waitFor();
    await expect(change).toHaveCount(0);

    // The device sees only coach. A transient grant is read, then revoked before
    // the older response reaches the browser. The newer reply matches the page.
    await setEnabled(true);
    await page.bringToFront();
    const captured = Promise.withResolvers();
    const release = Promise.withResolvers();
    let reads = 0;
    await page.route(endpoint, async route => {
      if (route.request().postDataJSON().action !== "current") return route.continue();
      const seq = ++reads;
      const response = await route.fetch();
      const body = await response.json();
      if (seq === 1) {
        captured.resolve(body.roles);
        await release.promise;
      }
      await route.fulfill({response, headers:{...response.headers(),"x-test-order":String(seq)}});
    });
    try {
      await refresh(page);
      assert.deepEqual(await captured.promise, ["coach","finance"]);
      await setEnabled(false);
      const waiting = n => page.waitForResponse(r => r.headers()["x-test-order"] === String(n));
      const newer = waiting(2);
      await refresh(page);
      assert.equal((await (await newer).json()).roles,undefined);
      const older = waiting(1);
      release.resolve();
      await (await older).finished();
      await page.evaluate(() => new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(resolve))));
      await expect(change).toHaveCount(0);
    } finally { release.resolve(); await page.unroute(endpoint); }

    await setEnabled(true);
    await page.reload();
    // The server commits both switches. With Set-Cookie the fresh session wins.
    // Without it the browser has only a revoked handle and must sign in again.
    for (const delivered of [true,false]) {
      let switches = 0;
      let committed = false;
      let upstream = 0;
      if (!delivered) isolated = await request.newContext({storageState:await page.context().storageState()});
      await page.route(endpoint, async route => {
        const req = route.request();
        if (req.postDataJSON().action !== "switch") return route.continue();
        switches++;
        const res = delivered ? await route.fetch() : await isolated.post(base+"/data", {
          data:req.postData(), headers:{"content-type":"application/json", origin:new URL(base).origin,
            "x-club-view":await req.headerValue("x-club-view")}, maxRedirects:0
        });
        upstream = res.status();
        const data = await res.json();
        committed = data.signedIn && data.actor === (delivered ? "finance" : "coach");
        await route.fulfill({...(delivered ? {response:res} : {}), status:503, json:{error:"unavailable"}});
      });
      await change.click();
      await code.fill(codes[8]);
      await button(page,"Подтвердить смену").click();
      await button(page,"Обновить кабинет").click();
      await (delivered ? finance : button(page,"Войти")).waitFor();
      assert.equal(upstream,200,engine.name()+" after switch, delivered="+delivered);
      assert.equal(committed,true);
      assert.equal(switches,1);
      await page.unroute(endpoint);
      await other.reload();
      await other.getByRole("link",{name:"Мои тренировки"}).waitFor();
    }
    console.log("Linked role recovery OK",engine.name());
  } finally { await isolated?.dispose(); await browser.close(); }
}

(async()=>{
  await scenario(chromium);
  await scenario(webkit);
})().catch(error=>{console.error(error.message.slice(0,320));process.exitCode=1;});
