// The harness never prints synthetic sign-in codes or session credentials.
const { chromium, webkit, expect } = require("@playwright/test");
const { AxeBuilder } = require("@axe-core/playwright");
const { readFileSync } = require("node:fs");
const path = require("node:path");
const assert = require("node:assert/strict");
const port = process.env.CLUB_TEST_PORT || "3137";
assert.match(port,/^[1-9]\d{0,4}$/);
const base = "http://127.0.0.1:" + port + "/club";
const source = readFileSync(process.env.CLUB_TEST_CODES, "utf8").replaceAll("\r\n","\n");
assert(source.startsWith("MiGO · " + base + "/staff\n"));
const codes = source.match(/^[a-f0-9]{24}$/gm);
const linked = process.argv.includes("--linked");
assert.equal(codes?.length, linked ? 9 : 8);

// The selected lesson and login come from the disposable club. Only the dates in
// successful coach reads are projected across New Year. Never replay a command.
async function checkCoachDay(page, week, index, audit) {
  const lesson = page.getByRole("article");
  const original = await lesson.innerText();
  const number = original.match(/MG-\d+/)[0];
  await page.reload();
  await expect(week.nth(index)).toHaveAttribute("aria-pressed","true");
  await expect(lesson).toHaveText(original, { useInnerText:true });

  const other = await page.context().newPage();
  await other.goto(base);
  await expect(other.getByRole("region",{name:"Мои смены"}).getByRole("button").first())
    .toHaveAttribute("aria-pressed","true");
  await other.close();
  await page.bringToFront();

  const refresh = page.getByRole("button",{name:"Обновить",exact:true});
  const selected = page.getByRole("region",{name:"Мои смены"}).getByRole("button",{pressed:true});
  const status = page.getByRole("status");
  const url = base+"/gateway";
  let offset = 0, fail = false, writes = 0;
  const project = async route => {
    const request = route.request().postDataJSON();
    if (request.actor !== "coach" || request.command || request.lookup) {
      writes++;
      return route.abort();
    }
    if (fail) return route.fulfill({status:503});
    const response = await route.fetch();
    assert.equal(response.status(),200);
    const json = await response.json();
    const c = json.calendar;
    assert.equal(c.days.length,7);
    const target = c.bookings.find(b => b.number === number);
    assert.equal(target?.date,c.days[index]);
    c.days = c.days.map((_,i) => new Date(Date.UTC(2026,11,26+offset+i)).toISOString().slice(0,10));
    assert.deepEqual(c.slots,[]);
    c.coaches[0].hours = Array(7).fill([10,14]).flat();
    target.date = "2027-01-01";
    c.bookings = c.days.includes(target.date) ? [target] : [];
    await route.fulfill({response,json});
  };
  await page.route(url,project);
  try {
    await refresh.press("Enter");
    await expect(week.last()).toContainText("Занятий · 1");
    await expect(week.last()).toContainText("1 января");
    await week.last().press("Enter");
    await expect(lesson).toContainText("1 января · 11:00–12:00");
    offset = 1;
    await refresh.press("Enter");
    await expect(week.nth(5)).toHaveAttribute("aria-pressed","true");
    await expect(refresh).toBeFocused();
    await expect(selected).toContainText("1 января");
    await expect(lesson).toContainText("1 января · 11:00–12:00");
    fail = true;
    await refresh.press("Enter");
    await expect(status).toContainText("Не удалось обновить");
    await expect(status).toBeFocused();
    await expect(selected).toContainText("1 января");
    await expect(lesson).toHaveCount(1);
    fail = false;
    offset = 6;
    await page.keyboard.press("Tab");
    await expect(page.getByRole("button",{name:"Обновить расписание"})).toBeFocused();
    await page.keyboard.press("Enter");
    await expect(week.first()).toHaveAttribute("aria-pressed","true");
    await expect(selected).toBeFocused();
    await expect(selected).toContainText("1 января");
    await expect(lesson).toContainText("1 января · 11:00–12:00");
    await expect(lesson).toContainText(number);
    if (page.viewportSize().width === 320) {
      await page.addStyleTag({content:"html { font-size: 125% !important; }"});
    }
    await audit(page,"january");
    offset = 7;
    await refresh.press("Enter");
    await expect(status).toContainText("2 января");
    await expect(status).toBeFocused();
    await expect(selected).toContainText("2 января");
    await expect(selected).toContainText("Занятий · 0");
    await expect(lesson).toHaveCount(0);
    await expect(page.getByText("На этот день записей нет.")).toBeVisible();
    await audit(page,"new-week");
    await page.keyboard.press("Tab");
    await expect(selected).toBeFocused();
    await page.keyboard.press("Tab");
    await expect(week.nth(1)).toBeFocused();
    await page.keyboard.press("Enter");
    await expect(week.nth(1)).toBeFocused();
    await expect(selected).toContainText("3 января");
    await expect(status).toHaveCount(0);
    assert.equal(writes,0);
  } finally { await page.unroute(url,project); }
  await page.reload();
  await week.nth(index).press("Enter");
  await expect(lesson).toHaveText(original, { useInnerText:true });
}

async function scenario(engine, width) {
  const browser = await engine.launch(engine === chromium ? {channel:"chrome"} : {});
  try {
    const context = await browser.newContext({locale:"ru-RU", viewport:{width,height:900},
      reducedMotion:width===320 ? "reduce" : "no-preference"});
    context.setDefaultTimeout(7500);
    const page = await context.newPage();
    const errors = [];
    page.on("pageerror", e => errors.push(e.name));
    const button = (page, name) => page.getByRole("button",{name,exact:true});
    const editor = page.getByRole("dialog");
    const dayIndex = width === 320 ? 3 : 1;
    const weekdays = ["Воскресенье","Понедельник","Вторник","Среда","Четверг","Пятница","Суббота"];
    const trainer = linked ? require("./linked-roster.json").people[0].name : source.split("\n").filter(l=>l.startsWith("Тренер · "))[0].slice(9);
    async function other() {
      const c = await browser.newContext({locale:"ru-RU", viewport:{width,height:900},
        reducedMotion:width===320 ? "reduce" : "no-preference"});
      c.setDefaultTimeout(7500);
      const p = await c.newPage();
      p.on("pageerror", e => errors.push(e.name));
      return p;
    }
    async function login(p, index) {
      await p.goto(base+"/staff");
      const input = p.getByLabel("Личный код");
      await input.fill(codes[index]);
      await input.press("Enter");
      if (linked && index === 8) {
        await p.getByLabel("Роль в клубе").selectOption("coach");
        await button(p,"Войти").press("Enter");
      }
      await button(p,"Выйти").waitFor();
    }
    async function audit(page,label) {
      await page.evaluate(() => document.fonts.ready);
      assert(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth &&
        [...document.querySelectorAll("dialog[open]")].every(d => d.scrollWidth<=d.clientWidth)),label);
      await page.evaluate(() => Promise.all(document.getAnimations().filter(a => a.playState === "running" &&
        a.effect.getTiming().iterations === 1).map(a => a.finished.catch(()=>{}))));
      if (process.env.CLUB_SCREENSHOTS)
        await page.screenshot({path:path.join(process.env.CLUB_SCREENSHOTS,"coach-"+label+"-"+width+".png"),
          fullPage:!(await page.locator("dialog[open]").count())});
      const {violations} = await new AxeBuilder({page}).analyze();
      assert.deepEqual(violations.map(v => [v.id,v.nodes.map(n => n.target)]),[],label);
    }
    const player = await other();
    await player.goto(base);
    const date = player.locator('input[name=date]').nth(dayIndex);
    const dateValue = await date.inputValue();
    const day = weekdays[new Date(dateValue).getUTCDay()];
    const nextDay = weekdays[(new Date(dateValue).getUTCDay()+1)%7];
    const edit = button(page,"Рабочий график · " + trainer);
    await login(page,0);
    await edit.press("Enter");
    await expect(button(page,"Закрыть")).toBeFocused();
    const start = editor.getByLabel(day + " · Начало");
    await start.selectOption("10");
    await editor.getByLabel(day + " · Конец").selectOption("14");
    await editor.getByLabel(nextDay + " · Начало").selectOption("14");
    await editor.getByLabel(nextDay + " · Конец").selectOption("18");
    await audit(page,"editor");
    const save = button(page,"Сохранить график");
    await page.route("**/club/staff/data",async route=>{
      if (route.request().postDataJSON().action!=="hours") return route.continue();
      await route.fulfill({status:503, json:{error:"unavailable"}});
    });
    await save.press("Enter");
    await expect(editor.getByRole("alert")).toBeFocused();
    await expect(start).toHaveValue("10");
    await page.unroute("**/club/staff/data");
    await save.press("Enter");
    await expect(page.getByRole("status")).toContainText("График сохранён");
    await expect(page.getByRole("status")).toBeFocused();

    // Set one exact quote on the owner's screen. The next date has a different shift.
    const rates = linked ? await page.context().newPage() : null;
    if (rates) {
      await rates.goto(base+"/staff");
      await rates.getByRole("link",{name:"Тарифы кортов"}).click();
      await rates.locator("[data-rates-ready]").waitFor();
      await rates.locator("[name=court]").selectOption("1");
      await rates.locator("[name=from]").fill(dateValue);
      await rates.locator("[name=through]").fill(dateValue);
      await rates.locator("[name=start]").selectOption("11");
      await rates.locator("[name=end]").selectOption("12");
      await rates.locator("[name=amount]").fill("1575");
      await rates.locator("[name=coach]").fill("625");
      await button(rates,"Добавить тариф").press("Enter");
      await expect(rates.getByRole("status")).toContainText("Тариф добавлен");
    }
    await player.reload();
    await date.check();
    await player.locator('select[name=coach]').selectOption({label:trainer});
    await expect(player.getByText(trainer+" · 10:00–14:00",{exact:true})).toBeVisible();
    assert.equal(await player.locator('input[name=slot][value="14:00-1"]').count(),0);
    const hour = player.locator('input[name=slot][value="11:00-1"]');
    await hour.press("Space");
    await expect(hour).toBeChecked();
    await audit(player,"selection");
    await player.getByRole("button",{name:/К проверке/}).click();
    await expect(player.getByRole("dialog")).toContainText(trainer);
    // The other browser may already have the same player, time and coach
    // on a different day. Wait for this write and use its own receipt.
    const [booked] = await Promise.all([
      player.waitForResponse(r => r.url()===base+"/gateway" && r.request().postDataJSON()?.command?.action==="book"),
      button(player,"Забронировать корт").click(),
    ]);
    assert.equal(booked.status(),200);
    const {number} = (await booked.json()).result;
    assert.match(number,/^MG-\d+$/);
    const record = player.getByRole("article").filter({hasText:number});
    await expect(record).toHaveCount(1);
    await expect(record).toContainText(trainer);
    await expect(record).toContainText("11:00–12:00");
    const price = /2\s?200\s?₽/;
    const payments = [];
    let receipt;
    if (rates) {
      await expect(record).toContainText(price);
      player.on("request", r => {
        if (r.url()===base+"/gateway" && r.method()==="POST" && r.postDataJSON().command?.action==="pay")
          payments.push(r.postDataJSON());
      });
      await button(record,"Оплатить").click();
      const [paid] = await Promise.all([
        player.waitForResponse(r => r.url()===base+"/gateway" && r.request().postDataJSON()?.command?.action==="pay"),
        button(player,"Подтвердить тестовую оплату").click(),
      ]);
      assert.equal(paid.status(),200);
      receipt = (await paid.json()).result;
      assert.equal(receipt.number,number);
      await expect(record).toContainText("Оплачено");
      await button(rates,"Завершить").click();
      await button(rates,"Подтвердить завершение").click();
      await expect(rates.getByRole("status")).toContainText("Тариф завершён");
      await rates.close();
    }
    await edit.press("Enter");
    await start.selectOption("0");
    await save.press("Enter");
    await expect(editor.getByRole("alert")).toContainText("уже есть запись");
    await expect(editor.getByRole("alert")).toBeFocused();
    await audit(page,"conflict");
    await page.keyboard.press("Escape");
    await expect(edit).toBeFocused();

    const coach = await other();
    await login(coach,linked ? 8 : 4);
    await coach.getByRole("link",{name:/Мои тренировки/}).click();
    const week = coach.getByRole("region",{name:"Мои смены"}).getByRole("button");
    await week.nth(dayIndex).press("Enter");
    await expect(week.nth(dayIndex)).toHaveAttribute("aria-pressed","true");
    await expect(week.nth(dayIndex)).toContainText("10:00–14:00");
    const lesson = coach.getByRole("article");
    await expect(lesson).toHaveCount(1);
    await expect(lesson).toContainText(number);
    await expect(lesson).toContainText("11:00–12:00");
    const original = await lesson.innerText();
    async function checkReturn() {
      const current = week.nth(dayIndex), next = week.nth(dayIndex+1);
      await next.press("Enter");
      await expect(next).toBeFocused();
      await expect(next).toHaveAttribute("aria-pressed","true");
      await expect(next).toContainText("14:00–18:00");
      await expect(next).toContainText("Занятий · 0");
      await expect(current).toHaveAttribute("aria-pressed","false");
      await expect(lesson).toHaveCount(0);
      await expect(coach.getByText("На этот день записей нет.")).toBeVisible();
      await current.press("Enter");
      await expect(current).toBeFocused();
      await expect(current).toHaveAttribute("aria-pressed","true");
      await expect(current).toContainText("10:00–14:00");
      await expect(current).toContainText("Занятий · 1");
      await expect(lesson).toHaveCount(1);
      assert.equal(await lesson.innerText(),original);
    }
    await checkReturn();
    await audit(coach,"week");
    await checkCoachDay(coach,week,dayIndex,audit);
    if (linked) {
      // Switch in one tab while the other is showing the personal schedule,
      // then return with the financial report open in the second tab.
      const dashboard = await coach.context().newPage();
      await dashboard.goto(base+"/staff");
      await button(dashboard,"Выйти").waitFor();
      async function change(to) {
        await dashboard.bringToFront();
        await button(dashboard,"Сменить роль").press("Enter");
        await expect(dashboard.getByLabel("Новая роль")).toHaveValue(to);
        await dashboard.getByLabel("Личный код").fill(codes[8]);
        await button(dashboard,"Подтвердить смену").press("Enter");
        const name = to === "finance" ? "Сверка платежей" : "Мои тренировки";
        await dashboard.getByRole("link",{name}).waitFor();
        await coach.bringToFront();
        await coach.getByRole("link",{name}).waitFor();
      }
      await change("finance");
      await expect(coach.getByRole("region",{name:"Мои смены"})).toHaveCount(0);
      await coach.getByRole("link",{name:"Сверка платежей"}).click();
      await expect(button(coach,"Скачать CSV")).toBeEnabled();
      await change("coach");
      await expect(button(coach,"Скачать CSV")).toHaveCount(0);
      await expect(coach.locator("[data-club-report]")).toHaveCount(0);
      await coach.getByRole("link",{name:/Мои тренировки/}).click();
      await week.nth(dayIndex).press("Enter");
      await expect(week.nth(dayIndex)).toContainText("10:00–14:00");
      await expect(coach.getByRole("article")).toContainText("11:00–12:00");
      await checkReturn();
      await audit(coach,"restored");
      await dashboard.close();
    }
    // Re-read the same day. An empty grid must not count as a busy trainer.
    await player.reload();
    await date.check();
    await player.locator('select[name=coach]').selectOption({label:trainer});
    await expect(player.getByText(trainer+" · 10:00–14:00",{exact:true})).toBeVisible();
    await expect(player.locator('input[name=slot][value="12:00-1"]')).toBeEnabled();
    await expect(player.locator('input[name=slot][value^="11:00-"]')).toHaveCount(0);
    await expect(record).toContainText(number);
    if (linked) {
      await expect(record).toContainText(price);
      await expect(record).toContainText("Оплачено");
      await expect(button(record,"Оплатить")).toHaveCount(0);
      assert.equal(payments.length,1);
      const {actor,run,command} = payments[0];
      const check = await player.request.post(base+"/gateway",{
        headers:{Origin:new URL(base).origin},data:{actor,run,lookup:command},
      });
      assert.equal(check.status(),200);
      const result = await check.json();
      assert.deepEqual(result.result,receipt);
      const paid = result.calendar.bookings.find(b => b.number===number);
      assert.deepEqual([paid.date,paid.start,paid.court,paid.price,paid.payment],[dateValue,"11:00",1,220000,"paid"]);
      await audit(player,"paid");
    }
    const peer = await other();
    await login(peer,5);
    await peer.getByRole("link",{name:/Мои тренировки/}).click();
    await peer.getByRole("region",{name:"Мои смены"}).getByRole("button").nth(dayIndex).click();
    await expect(peer.getByText("На этот день записей нет.")).toBeVisible();
    assert.equal(await peer.getByRole("article").count(),0);
    const admin = await other();
    await login(admin,2);
    await admin.getByRole("link",{name:/Расписание/}).click();
    await admin.locator("input[name=date]").nth(dayIndex).check();
    const filter = admin.locator("select[name=record-coach]");
    await filter.selectOption("6");
    await expect(admin.getByText("Нет записей по выбранным условиям.")).toBeVisible();
    await filter.selectOption(linked ? {label:trainer} : "5");
    await admin.locator("select[name=record-status]").selectOption("confirmed");
    await expect(admin.getByRole("article")).toContainText(trainer);
    await audit(admin,"filters");
    await button(admin,"Сбросить фильтры").click();
    await expect(filter).toHaveValue("");
    assert.deepEqual(errors,[]);
    console.log(linked ? "Coach / finance / coach Web OK" : "Coach Web OK",engine.name(),width);
  } finally { await browser.close(); }
}

(async()=>{
  await scenario(chromium,1366);
  await scenario(webkit,320);
})().catch(error=>{console.error(error);process.exitCode=1;});
