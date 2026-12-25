// Separate fresh instance using recovery-roster.json. Only synthetic employees.
const { chromium, webkit, expect, request } = require("@playwright/test");
const assert = require("node:assert/strict");
const port = process.env.CLUB_TEST_PORT;
assert.match(port, /^[1-9]\d{0,4}$/);
const base = "http://127.0.0.1:" + port + "/club/staff";
const source = require("node:fs").readFileSync(process.env.CLUB_TEST_CODES,"utf8").replaceAll("\r\n","\n");
assert(source.startsWith("MiGO · " + base + "\n"));
const codes = source.match(/^[0-9a-f]{24}$/gm);
assert.equal(codes?.length, 2);
const name = require("./recovery-roster.json").people[0].name;
const endpoint = "**/club/staff/data";
const button = (page, name) => page.getByRole("button",{name,exact:true});
const refresh = page => page.evaluate(() => { document.dispatchEvent(new Event("visibilitychange")); });

async function login(page, id) {
  await page.goto(base);
  await page.getByLabel("Личный код").fill(codes[id]);
  await button(page,"Войти").click();
  if (id === 1) {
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
    const context = await browser.newContext({viewport:{width:engine === webkit ? 320 : 1440,height:850}});
    context.setDefaultTimeout(7500);
    const page = await context.newPage();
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
    async function setAdmin(enabled) {
      await button(owner,(enabled ? "Восстановить" : "Приостановить")+" доступ · "+name+" · Администратор").click();
      await button(owner,enabled ? "Вернуть доступ" : "Завершить сеансы").click();
      await button(owner,(enabled ? "Приостановить" : "Восстановить")+" доступ · "+name+" · Администратор").waitFor();
    }
    await login(owner,0);
    await setAdmin(false);
    await login(other,1);
    await login(page,1);
    await change.click();
    await setEnabled(false);
    await code.fill(codes[1]);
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
    const modal = page.getByRole("dialog");
    const reload = button(page,"Обновить кабинет");
    const nextRole = page.getByLabel("Новая роль");
    // Change the list from three to two options while editing. Discard the old draft.
    await setAdmin(true);
    await page.reload();
    await change.press("Enter");
    await nextRole.selectOption("admin");
    await setAdmin(false);
    await refresh(page);
    await expect(modal).toHaveCount(0);
    await expect(change).toBeFocused();
    await setAdmin(true);
    for (const delivered of [true,false]) {
      await page.reload();
      await change.waitFor();
      const sibling = await context.newPage();
      await sibling.goto(base);
      await sibling.getByRole("link",{name:delivered ? "Мои тренировки" : "Сверка платежей"}).waitFor();
      await page.bringToFront();
      await change.press("Enter");
      await nextRole.selectOption(delivered ? "finance" : "coach");
      await code.fill(codes[1]);
      await setAdmin(false);
      // Capture a genuine two-role response before switch, deliver only after the
      // switch has committed. Delay either the acknowledgement or the read.
      const captured = Promise.withResolvers();
      const releaseRead = Promise.withResolvers();
      const switched = Promise.withResolvers();
      const releaseSwitch = Promise.withResolvers();
      let switches = 0;
      if (!delivered) isolated = await request.newContext({storageState:await context.storageState()});
      await page.route(endpoint, async route => {
        const req = route.request();
        const action = req.postDataJSON().action;
        if (action === "current") {
          const response = await route.fetch();
          captured.resolve((await response.json()).roles);
          await releaseRead.promise;
          return route.fulfill({response, headers:{...response.headers(),"x-test-order":"held"}});
        }
        if (action !== "switch") return route.continue();
        switches++;
        const res = delivered ? await route.fetch() : await isolated.post(base+"/data", {
          data:req.postData(), headers:{"content-type":"application/json", origin:new URL(base).origin,
            "x-club-view":await req.headerValue("x-club-view")}, maxRedirects:0
        });
        const data = await res.json();
        switched.resolve([res.status(),data.signedIn,data.actor]);
        await releaseSwitch.promise;
        await route.fulfill({...(delivered ? {response:res} : {}), status:503, json:{error:"unavailable"}});
      });
      try {
        await refresh(page);
        assert.deepEqual(await captured.promise, ["coach","finance"]);
        await button(page,"Подтвердить смену").press("Enter");
        assert.deepEqual(await switched.promise,[200,true,delivered ? "finance" : "coach"]);
        if (!delivered) {
          releaseSwitch.resolve();
          await reload.waitFor();
        }
        const held = page.waitForResponse(r => r.headers()["x-test-order"] === "held");
        releaseRead.resolve();
        await (await held).finished();
        await page.evaluate(() => new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(resolve))));
        await expect(modal).toBeVisible();
        await page.keyboard.press("Escape");
        await expect(modal).toBeVisible();
        await expect(nextRole).toBeDisabled();
        await expect(button(page,"Подтвердить смену")).toHaveCount(0);
        releaseSwitch.resolve();
        await expect(reload).toBeFocused();
        await reload.press("Enter");
        await (delivered ? finance : button(page,"Войти")).waitFor();
        assert.equal(switches,1);
      } finally {
        releaseRead.resolve();
        releaseSwitch.resolve();
        await page.unroute(endpoint);
      }
      await sibling.bringToFront();
      await refresh(sibling);
      await (delivered ? sibling.getByRole("link",{name:"Сверка платежей"}) : button(sibling,"Войти")).waitFor();
      await expect(sibling.getByRole("link",{name:"Мои тренировки"})).toHaveCount(0);
      await sibling.close();
      await other.reload();
      await other.getByRole("link",{name:"Мои тренировки"}).waitFor();
      await setAdmin(true);
    }
    console.log("Linked role recovery OK",engine.name());
  } finally { await isolated?.dispose(); await browser.close(); }
}

(async()=>{
  await scenario(chromium);
  await scenario(webkit);
})().catch(error=>{console.error(error.message.slice(0,320));process.exitCode=1;});
