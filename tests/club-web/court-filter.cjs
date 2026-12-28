// Start a fresh disposable club with --staff-codes. Never print codes or browser storage.
const {expect}=require("@playwright/test");
const {launch,selectedBrowser}=require("./calendar-browser.cjs");
const { AxeBuilder } = require("@axe-core/playwright");
const { readFileSync } = require("node:fs");
const path = require("node:path");
const assert = require("node:assert/strict");

const port = process.env.CLUB_TEST_PORT || "3137";
assert.match(port, /^[1-9]\d{0,4}$/);
const base = "http://127.0.0.1:" + port + "/club";
const source = readFileSync(process.env.CLUB_TEST_CODES, "utf8").replaceAll("\r\n","\n");
assert(source.startsWith("MiGO · " + base + "/staff\n"));
const codes = source.match(/^[a-f0-9]{24}$/gm);
assert.equal(codes?.length, 8);

async function scenario(engine, width, index) {
  const browser = await launch(engine);
  try {
    const context = await browser.newContext({locale:"ru-RU", viewport:{width,height:900},
      reducedMotion:width === 320 ? "reduce" : "no-preference"});
    const page = await context.newPage();
    const errors = [];
    let writes = 0;
    page.on("pageerror", e => errors.push(e.name));
    page.on("request", r => {
      if (r.url() === base+"/gateway" && r.method() === "POST" && r.postDataJSON().command) writes++;
    });
    const button = name => page.getByRole("button",{name,exact:true});
    const region = page.getByRole("region",{name:"Записи на день"});
    const filters = region.getByRole("group",{name:"Фильтры записей"});
    const court = filters.getByRole("combobox",{name:"Корт",exact:true});
    const status = filters.getByRole("combobox",{name:"Статус",exact:true});
    const coach = filters.getByRole("combobox",{name:"Тренер",exact:true});
    const rows = region.getByRole("article");
    const dates = page.locator("input[name=date]");
    const choose = page.locator("select[name=coach]");
    const dialog = page.getByRole("dialog");
    const slot = time => page.locator('input[name=slot][value="'+time+'"]');
    const card = (hour,number) => rows.filter({hasText:"· "+hour+"–"}).filter({hasText:"Корт "+number});
    async function audit(name) {
      await page.evaluate(() => document.fonts.ready);
      assert(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth));
      await region.getByRole("heading",{level:2}).scrollIntoViewIfNeeded();
      if (process.env.CLUB_SCREENSHOTS) {
        const file = path.join(process.env.CLUB_SCREENSHOTS,"admin-"+name+"-"+width+".png");
        await page.screenshot({path:file});
      }
      const {violations} = await new AxeBuilder({page}).analyze();
      assert.deepEqual(violations.map(v => [v.id,v.nodes.map(n => n.target)]),[],name);
    }
    async function create(time,repair) {
      if (repair) await button("Ремонт").press("Enter");
      else await choose.selectOption("5");
      await slot(time).press("Space");
      await page.getByRole("button",{name:/К проверке/}).press("Enter");
      await dialog.getByRole("button",{name:repair?"Закрыть на ремонт":"Забронировать корт"}).press("Enter");
      await expect(card(time.slice(0,5),time.at(-1))).toHaveCount(1);
    }
    async function selections(a,b,c) {
      await expect(court).toHaveValue(a);
      await expect(status).toHaveValue(b);
      await expect(coach).toHaveValue(c);
    }

    async function signIn(admin, person) {
      await admin.goto(base+"/staff");
      await admin.getByLabel("Личный код").fill(codes[person]);
      await admin.getByLabel("Личный код").press("Enter");
      await admin.getByRole("link",{name:/Расписание/}).click();
      await admin.locator("input[name=date]").nth(index).check();
    }

    await signIn(page,2);
    await create("11:00-1",false);
    await create("12:00-2",false);
    await create("13:00-2",true);
    await expect(rows).toHaveCount(3);
    const trainer = await coach.locator('option[value="5"]').innerText();
    await button("Ручная бронь").press("Enter");
    await slot("14:00-3").press("Space");
    await expect(court.locator("option")).toHaveText(["Все корты","Корт 1","Корт 2","Корт 3"]);
    await court.focus();
    await page.keyboard.press("ArrowDown");
    await expect(court).toHaveValue("1");
    await page.keyboard.press("Tab");
    await expect(status).toBeFocused();
    await page.keyboard.press("Tab");
    await expect(coach).toBeFocused();
    await page.keyboard.press("Shift+Tab");
    await expect(status).toBeFocused();
    await status.selectOption("confirmed");
    await coach.selectOption("5");
    await selections("1","confirmed","5");
    await expect(rows).toHaveCount(1);
    await expect(rows).toContainText("11:00–12:00");
    await expect(region.getByRole("status")).toContainText("Найдено 1 из 3");
    await expect(region.getByRole("status")).toContainText(trainer);
    await expect(slot("14:00-3")).toBeChecked();
    await expect(choose).toHaveValue("none");
    await audit("filtered");
    if (width === 820) {
      assert(await coach.evaluate(e => e.clientWidth >= e.scrollWidth && e.offsetWidth > 500));
      for (const w of [390,640,641,768,927,928,929,1024,820]) {
        await page.setViewportSize({width:w,height:900});
        await selections("1","confirmed","5");
        assert(await filters.evaluate(group => document.documentElement.scrollWidth <= innerWidth &&
          [...group.querySelectorAll("select")].every(e => e.offsetHeight >= 44 && e.offsetWidth >= 44)), "width "+w);
      }
    }

    await court.selectOption("3");
    await expect(rows).toHaveCount(0);
    await expect(region.getByText("Нет записей по выбранным условиям.")).toBeVisible();
    await dates.nth(6).check();
    await expect(region.getByText("На этот день записей нет.")).toBeVisible();
    await dates.nth(index).check();
    await selections("3","confirmed","5");
    const link = page.locator('[data-club-calendar] a[href^="#booking-"]').filter({hasText:"12:00"});
    await link.press("Enter");
    await selections("","confirmed","5");
    await expect(rows).toHaveCount(2);
    await expect(card("12:00",2)).toBeFocused();
    await court.selectOption("2");
    await link.press("Enter");
    await selections("2","confirmed","5");
    await expect(rows).toHaveCount(1);
    await expect(rows).toBeFocused();
    const dismissDraft = rows.getByRole("button",{name:"Отменить",exact:true});
    const move = rows.getByRole("button",{name:"Перенести",exact:true});
    await move.focus();
    await expect(move).toBeFocused();
    await page.keyboard.press("Tab");
    await expect(dismissDraft).toBeFocused();
    await page.keyboard.press("Enter");
    await expect(dialog).toBeVisible();
    await page.keyboard.press("Escape");
    await expect(dialog).toBeHidden();
    await expect(dismissDraft).toBeFocused();
    await selections("2","confirmed","5");
    await expect(rows).toHaveCount(1);
    await expect(card("12:00",2)).toBeVisible();

    await page.route(base+"/gateway", route => route.fulfill({status:503}), {times:1});
    await button("Обновить").press("Enter");
    await expect(page.getByRole("status").filter({hasText:"Не удалось обновить"})).toBeFocused();
    await selections("2","confirmed","5");
    await button("Обновить расписание").press("Enter");
    await expect(dates.nth(index)).toBeFocused();
    await selections("2","confirmed","5");
    assert.equal(writes,3);

    await rows.getByRole("button",{name:"Отменить",exact:true}).press("Enter");
    await dialog.getByRole("button",{name:"Отменить бронь"}).press("Enter");
    const result = page.getByRole("status").filter({hasText:"Запись отменена"});
    await expect(result).toBeFocused();
    await selections("2","confirmed","5");
    await expect(rows).toHaveCount(0);
    await result.getByRole("link").press("Enter");
    await selections("2","","5");
    await expect(rows).toHaveCount(1);
    await expect(rows).toContainText("Отменена");
    await expect(rows).toBeFocused();
    await page.locator('[data-club-calendar] a[href^="#booking-"]').filter({hasText:"13:00"}).press("Enter");
    await selections("2","","");
    await expect(card("13:00",2)).toBeFocused();
    await status.selectOption("maintenance");
    await expect(rows).toHaveCount(1);
    await expect(rows).toContainText("Ремонт");
    await button("Сбросить фильтры").press("Enter");
    await expect(court).toBeFocused();
    await selections("","","");
    await expect(rows).toHaveCount(3);
    if (width === 320) await page.addStyleTag({content:"html {font-size:125% !important}"});
    await audit("reset");
    assert.equal(writes,4);

    // Two administrators see the same version. The first one's stale command must
    // preserve their search and display the other administrator's actual result.
    await court.selectOption("1");
    await coach.selectOption("5");
    await status.selectOption("confirmed");
    const number = (await rows.innerText()).match(/MG-\d+/)[0];
    assert.match(number,/^MG-0\d{3}$/, "Expected a number with a leading zero in the fresh fixture");
    const record = await rows.getAttribute("id");
    await rows.getByRole("button",{name:"Отменить",exact:true}).press("Enter");
    await expect(dialog).toContainText(number);
    const peer = await browser.newPage({locale:"ru-RU", viewport:{width,height:900}});
    await signIn(peer,3);
    const same = peer.getByRole("article").filter({hasText:number});
    await same.getByRole("button",{name:"Отменить",exact:true}).press("Enter");
    await peer.getByRole("dialog").getByRole("button",{name:"Отменить бронь"}).press("Enter");
    await expect(same).toContainText("Отменена");
    await peer.close();
    await page.bringToFront();
    const conflict = page.waitForResponse(r => r.url() === base+"/gateway" &&
      r.request().postDataJSON().command?.action === "cancel");
    await dialog.getByRole("button",{name:"Отменить бронь"}).press("Enter");
    assert.equal((await conflict).status(),409);
    const warning = page.getByRole("status").filter({hasText:"Данные изменились"});
    await expect(warning).toBeFocused();
    await selections("1","confirmed","5");
    await expect(rows).toHaveCount(0);
    const week = region.locator("[data-record-week]");
    await expect(week.locator("summary")).toHaveText("Записи за неделю · 0");
    await expect(warning).toContainText("Эту запись уже отменили.");
    await expect(warning).toContainText(number);
    await expect(warning).toContainText("Отменена");
    await expect(warning).toContainText("11:00–12:00 · Корт 1");
    const current = warning.getByRole("link",{name:/К записи/});
    await expect(current).toHaveAttribute("href","#"+record);
    await expect(button("Обновить расписание")).toBeEnabled();
    await page.keyboard.press("Tab");
    await expect(current).toBeFocused();
    assert(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth));
    if (process.env.CLUB_SCREENSHOTS)
      await page.screenshot({path:path.join(process.env.CLUB_SCREENSHOTS,"admin-stale-"+width+".png")});
    await page.keyboard.press("Enter");
    await expect(rows).toHaveAttribute("id",record);
    await expect(rows).toBeFocused();
    await selections("1","","5");
    await status.selectOption("cancelled");
    await expect(rows).toHaveCount(1);
    await expect(rows).toContainText(number);
    await expect(rows).toContainText("Отменена");
    await audit("conflict");
    assert.equal(writes,5);

    // Search the current week while the cancelled booking is hidden on another day.
    const lookup=region.locator("details").filter({hasText:"Найти по номеру"});
    const toggle=lookup.locator("summary");
    const query=lookup.getByRole("searchbox",{name:"Номер записи"});
    const found=lookup.getByRole("link",{name:/К записи/});
    await dates.nth(6).check();
    await status.selectOption("confirmed");
    await slot("15:00-3").press("Space");
    let requests=0;
    page.on("request",r=>{if(r.url()===base+"/gateway") requests++});
    await expect(toggle).toBeVisible();
    await toggle.press("Enter");
    await page.keyboard.press("Tab");
    await expect(query).toBeFocused();
    for (const bad of ["",number.slice(0,-1),number+"x","9".repeat(90)]) {
      await query.fill(bad);
      await query.press("Enter");
      await expect(lookup).toContainText("Введите полный номер");
      await expect(found).toHaveCount(0);
    }
    await query.fill("MG-999999");
    await query.press("Enter");
    await expect(lookup).toContainText("В текущем расписании такой записи нет");
    await expect(found).toHaveCount(0);
    await query.fill(" № "+number.toLowerCase()+" ");
    await query.press("Enter");
    await expect(lookup).toContainText(number+" · Отменена");
    await expect(lookup).toContainText("11:00–12:00 · Корт 1");
    await expect(lookup).toContainText("Понадобится заново выбрать время");
    await expect(found).toHaveAttribute("href","#"+record);
    await expect(slot("15:00-3")).toBeChecked();
    await expect(dates.nth(6)).toBeChecked();
    await selections("1","confirmed","5");
    await expect(rows).toHaveCount(0);
    await query.fill(number.slice(3));
    await expect(found).toHaveCount(0);
    await page.keyboard.press("Tab");
    await expect(lookup.getByRole("button",{name:"Найти"})).toBeFocused();
    await page.keyboard.press("Enter");
    await page.keyboard.press("Tab");
    await expect(found).toBeFocused();
    await audit("number");
    await page.keyboard.press("Enter");
    await expect(dates.nth(index)).toBeChecked();
    await expect(rows).toHaveAttribute("id",record);
    await expect(rows).toBeFocused();
    await selections("1","","5");
    await expect(page.locator("input[name=slot]:checked")).toHaveCount(0);
    await expect(lookup).not.toContainText("Понадобится заново выбрать время");
    const selectionSummary = page.getByRole("group",{name:"Выбор",exact:true});
    await expect(selectionSummary).toBeVisible();
    await dates.nth(6).check();
    await expect(page.locator("input[name=slot]:checked")).toHaveCount(0);
    await expect(selectionSummary).toContainText("Выберите время");
    await expect(found).toHaveAttribute("href","#"+record);
    await expect(lookup).not.toContainText("Понадобится заново выбрать время");
    await found.press("Enter");
    await expect(dates.nth(index)).toBeChecked();
    await expect(rows).toHaveAttribute("id",record);
    await expect(page.locator("input[name=slot]:checked")).toHaveCount(0);
    await expect(selectionSummary).toContainText("Выберите время");
    await toggle.press("Enter");
    await expect(query).toHaveCount(0);
    await toggle.press("Enter");
    await expect(query).toHaveValue("");
    await expect(found).toHaveCount(0);
    // Opening a booking on the selected day leaves the draft slot selected.
    await slot("15:00-3").press("Space");
    await status.selectOption("confirmed");
    await selections("1","confirmed","5");
    await expect(rows.filter({hasText:number})).toHaveCount(0);
    await expect(slot("15:00-3")).toBeChecked();
    await expect(selectionSummary).toContainText("15:00–16:00");
    await expect(selectionSummary).toContainText("Корт 3");
    await query.fill(number);
    await query.press("Enter");
    await expect(found).toHaveAttribute("href","#"+record);
    await expect(lookup).not.toContainText("Понадобится заново выбрать время");
    await found.press("Enter");
    await expect(rows).toBeFocused();
    await expect(slot("15:00-3")).toBeChecked();
    await selections("1","","5");
    await expect(dates.nth(index)).toBeChecked();
    await expect(rows).toHaveAttribute("id",record);
    await expect(selectionSummary).toContainText("15:00–16:00");
    await expect(selectionSummary).toContainText("Корт 3");

    // The 409 replaced our stale snapshot. From an empty date the weekly
    // filter must now find the cancellation and return to that exact card.
    await dates.nth(6).check();
    await status.selectOption("cancelled");
    await week.locator("summary").press("Enter");
    const item = week.getByRole("listitem").nth(index);
    const first = item.getByRole("link");
    await expect(item).toContainText("Записей · 1");
    await expect(first).toHaveAttribute("href","#"+record);
    await expect(first).toHaveText("11:00 · Корт 1");
    await first.press("Enter");
    await expect(dates.nth(index)).toBeChecked();
    await selections("1","cancelled","5");
    await expect(rows).toHaveAttribute("id",record);
    await expect(rows).toBeFocused();
    await audit("record-week");
    assert.equal(requests,0);
    assert.equal(writes,5);
    assert.deepEqual(errors,[]);
    console.log("Admin court, coach, status, draft, grid, retry, cancellation, 409, weekly number search, focus and axe OK",engine,width);
  } finally { await browser.close(); }
}

(async()=>{
  const browser=selectedBrowser();
  if (browser) {
    await scenario(browser,390,1);
    await scenario(browser,1440,2);
  } else {
    await scenario("chrome",1440,1);
    await scenario("webkit",320,2);
    await scenario("chrome",820,3);
  }
})().catch(error=>{
  console.error(error.stack.replace(/[a-f0-9]{24,}/gi,"[redacted]"));
  process.exitCode=1;
});
