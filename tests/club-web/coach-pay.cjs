// Run on a fresh synthetic staff club with two people per role.
const {AxeBuilder}=require("@axe-core/playwright");
const {chromium,webkit,expect}=require("@playwright/test");
const fs=require("node:fs"),path=require("node:path"),assert=require("node:assert/strict");
const port=process.env.CLUB_TEST_PORT;
assert.match(port,/^[1-9]\d{0,4}$/);
const base="http://127.0.0.1:"+port+"/club";
const source=fs.readFileSync(process.env.CLUB_TEST_CODES,"utf8").replaceAll("\r\n","\n");
assert(source.startsWith("MiGO · "+base+"/staff\n"));
const codes=source.match(/^[a-f0-9]{24}$/gm);
assert.equal(codes.length,8);

async function login(page,i) {
  page.setDefaultTimeout(7500);
  await page.goto(base+"/staff");
  await page.getByLabel("Личный код").fill(codes[i]);
  await page.getByLabel("Личный код").press("Enter");
  await page.locator("#staff-sections").waitFor();
}
const buttons=page=>name=>page.getByRole("button",{name,exact:true});

async function cancelledLesson(browser,index) {
  const page=await browser.newPage({locale:"ru-RU"});
  const button=buttons(page);
  await login(page,2);
  await expect(page.getByRole("link",{name:/Начисления тренерам/})).toHaveCount(0);
  await page.getByRole("link",{name:/Расписание/}).click();
  const day=page.locator("input[name=date]").nth(index);
  await day.check();
  const date=await day.getAttribute("value");
  await page.locator("select[name=coach]").selectOption("5");
  await page.locator('input[name=slot][value="11:00-1"]').press("Space");
  await button("К проверке").press("Enter");
  await button("Забронировать корт").press("Enter");
  const rows=page.getByRole("region",{name:"Записи на день"}).getByRole("article");
  await expect(rows).toHaveCount(1);
  const number=(await rows.innerText()).match(/MG-\d+/)[0];
  await rows.getByRole("button",{name:"Отменить"}).click();
  await button("Отменить бронь").click();
  await expect(rows.filter({hasText:number})).toContainText("Отменена");
  await page.close();
  return {date,number};
}

async function check(engine,width,index) {
  const b=await engine.launch(engine===chromium?{channel:"chrome"}:{});
  try {
    const {date,number}=await cancelledLesson(b,index);
    const context=await b.newContext({locale:"ru-RU", viewport:{width,height:860},
      reducedMotion:width===320?"reduce":"no-preference"});
    const p=await context.newPage();
    const errors=[];
    p.on("pageerror",error=>errors.push(error.message.slice(0,120)));
    const button=buttons(p);
    const press=async label=>{
      await expect(button(label)).toBeEnabled();
      await button(label).press("Enter");
    };
    const dialog=p.getByRole("dialog");
    const field=name=>dialog.locator('[name="'+name+'"]');
    const status=p.getByRole("status");
    const row=p.locator("[data-coach-pay] article").first();
    const api=base+"/coach-pay/data";
    const seen=[];
    const records=[];
    async function audit(id) {
      await p.evaluate(()=>document.fonts.ready);
      assert.equal(await p.evaluate(()=>[document.documentElement,...document.querySelectorAll("dialog[open]")]
        .every(el=>el.scrollWidth<=el.clientWidth+1)),true,id+" overflow");
      if(process.env.CLUB_SCREENSHOTS)await p.screenshot({
        path:path.join(process.env.CLUB_SCREENSHOTS,id+"-"+width+".png"),fullPage:true});
      const audit=await new AxeBuilder({page:p}).analyze();
      assert.deepEqual(audit.violations.map(v=>[v.id,v.nodes.map(n=>n.target)]),[],id+" axe");
    }
    await login(p,0);
    await p.getByRole("link",{name:/Начисления тренерам/}).click();
    const dateField=p.getByLabel("День занятий");
    await dateField.fill(date);
    await expect(button("Добавить правило")).toBeDisabled();
    await press("Показать");
    await expect(row).toContainText(number);
    await expect(row).toContainText("Нет правила");
    await expect(status).toBeFocused();
    await p.keyboard.press("Tab");
    await expect(button("Расчёт "+number)).toBeFocused();
    await p.keyboard.press("Tab");
    await expect(button("История")).toBeFocused();
    await p.keyboard.press("Tab");
    await expect(button("Добавить правило")).toBeFocused();
    await p.keyboard.press("Enter");
    await expect(dialog.getByRole("heading",{level:2})).toBeFocused();
    await expect(field("trigger")).toHaveValue("paid_attended");
    await expect(field("from")).toHaveValue(date);
    await p.keyboard.press("Escape");
    const add=button("Добавить правило");
    await expect(add).toBeFocused();
    await p.keyboard.press("Shift+Tab");
    await expect(button("История")).toBeFocused();
    await add.click();
    await expect(dialog.getByRole("heading",{level:2})).toBeFocused();
    await field("coach").selectOption("5");
    await field("lesson").selectOption("percent");
    await field("lessonValue").fill("100,01");
    await press("Проверить правило");
    await expect(field("lessonValue")).toBeFocused();
    await expect(dialog.getByRole("alert")).toContainText("100 %");
    await expect(field("lessonValue")).toHaveAccessibleDescription(/100 %/);
    await expect(field("lessonValue")).toHaveAttribute("aria-invalid","true");
    await expect(dialog.getByRole("alert")).toBeInViewport();
    await expect(field("lessonValue")).toBeInViewport();
    await audit("invalid");
    await p.keyboard.press("Escape");
    await expect(dialog).toHaveCount(0);
    await expect(add).toBeFocused();
    await p.keyboard.press("Enter");
    await expect(dialog.getByRole("heading",{level:2})).toBeFocused();
    await expect(dialog.getByRole("alert")).toHaveCount(0);
    await expect(field("lessonValue")).toHaveValue("");
    await expect(field("lesson")).toHaveValue("fixed");
    await expect(field("coach")).toHaveValue("");
    await expect(field("from")).toHaveValue(date);
    await field("coach").selectOption("5");
    await field("lesson").selectOption("percent");
    await field("lessonValue").fill("50");
    await field("cancellation").selectOption("fixed");
    await field("cancellationValue").fill("1000000,01");
    await press("Проверить правило");
    await expect(field("cancellationValue")).toBeFocused();
    await expect(field("cancellationValue")).toHaveAccessibleDescription(/1 000 000/);
    await expect(field("cancellationValue")).toHaveAttribute("aria-invalid","true");
    await expect(dialog.getByRole("alert")).toBeInViewport();
    await expect(field("cancellationValue")).toBeInViewport();
    await press("Проверить правило");
    await expect(field("cancellationValue")).toBeFocused();
    await expect(dialog.getByRole("alert")).toBeInViewport();
    await field("cancellationValue").fill("153");
    await field("noShow").selectOption("fixed");
    await field("noShowValue").fill("0");
    await press("Проверить правило");
    await expect(field("noShowValue")).toBeFocused();
    await expect(field("noShowValue")).toHaveAccessibleDescription(/1 000 000/);
    await expect(field("noShowValue")).toHaveAttribute("aria-invalid","true");
    await expect(field("cancellationValue")).toHaveAttribute("aria-invalid","false");
    await expect(dialog.getByRole("alert")).toBeInViewport();
    await expect(field("noShowValue")).toBeInViewport();
    await field("noShowValue").fill("37,50");
    await press("Проверить правило");
    await expect(dialog).toContainText("50 % от работы тренера");
    await p.keyboard.press("Escape");
    await expect(field("noShowValue")).toHaveValue("37,50");
    await expect(button("Проверить правило")).toBeFocused();
    await expect(button("Проверить правило")).toBeInViewport();
    await audit("form");
    await p.keyboard.press("Enter");
    await audit("review");
    await p.route(api,async route=>{
      const body=route.request().postDataJSON();
      if(body.action==="record") {
        records.push(body);
        if(records.length===1) {
          const result=await route.fetch();
          assert.equal(result.status(),200);
          return route.abort("failed");
        }
      }
      if(body.action==="set") {
        seen.push(body);
        if(seen.length===1) {
          const result=await route.fetch();
          assert.equal(result.status(),200);
          return route.abort("failed");
        }
      }
      return route.continue();
    });
    await press("Сохранить правило");
    await expect(dialog.getByRole("alert")).toBeFocused();
    await press("Повторить тот же запрос");
    await expect(status).toContainText("Правило сохранено");
    await expect(status).toBeFocused();
    assert.equal(seen.length,2);
    assert.deepEqual(seen[0],seen[1]);
    await expect(row).toContainText("153");
    await audit("day");
    await button("История").click();
    await expect(dialog.getByRole("heading",{level:2})).toBeFocused();
    await button("Закрыть").click();
    await expect(button("История")).toBeFocused();
    const edit=p.getByRole("button",{name:/^Изменить правило ·/}).first();
    await edit.click();
    await expect(dialog.getByRole("heading",{level:2})).toBeFocused();
    await p.keyboard.press("Escape");
    await expect(edit).toBeFocused();
    await button("Расчёт "+number).click();
    await expect(dialog.getByRole("heading",{level:2})).toBeFocused();
    await p.keyboard.press("Escape");
    await expect(button("Расчёт "+number)).toBeFocused();
    await press("Расчёт "+number);
    await dialog.getByRole("button",{name:/Начислить 153/}).click();
    await button("Назад").click();
    const record=dialog.getByRole("button",{name:/Начислить 153/});
    await expect(record).toBeFocused();
    await p.keyboard.press("Enter");
    await press("Подтвердить начисление");
    await expect(dialog.getByRole("alert")).toBeFocused();
    await press("Повторить тот же запрос");
    await expect(status).toContainText("Версия 1.");
    await expect(status).toBeFocused();
    assert.equal(records.length,2);
    assert.deepEqual(records[0],records[1]);
    await press("Расчёт "+number);
    await dialog.getByLabel("Новая сумма").fill("125");
    await press("Проверить исправление");
    await expect(dialog).toContainText("Было 153");
    await p.keyboard.press("Escape");
    await expect(button("Проверить исправление")).toBeFocused();
    await expect(dialog.getByLabel("Новая сумма")).toHaveValue("125");
    await p.keyboard.press("Enter");
    await expect(dialog).toContainText("Было 153");
    // Both owners reviewed sequence 1. Hold the first real response after commit.
    const other=await b.newPage({locale:"ru-RU",viewport:{width:820,height:900}});
    await login(other,1);
    await other.getByRole("link",{name:/Начисления тренерам/}).click();
    await other.getByLabel("День занятий").fill(date);
    await buttons(other)("Показать").click();
    await buttons(other)("Расчёт "+number).click();
    await other.getByLabel("Новая сумма").fill("142");
    await buttons(other)("Проверить исправление").click();
    await expect(other.getByRole("dialog")).toContainText("Было 153");
    const committed=Promise.withResolvers(),release=Promise.withResolvers();
    const corrections=[],reads=[];
    const watch=req=>{
      if(req.url()!==api) return;
      const body=req.postDataJSON();
      if(body.action==="correct") corrections.push(body);
      if(body.action==="read") reads.push(body.day);
    };
    p.on("request",watch);
    await p.route(api,async route=>{
      try {
        const response=await route.fetch();
        committed.resolve(response.status());
        await release.promise;
        return route.abort("failed");
      } catch(error) {committed.reject(error);throw error;}
    },{times:1});
    try {
      await press("Сохранить исправление");
      assert.equal(await committed.promise,200);
      await p.keyboard.press("Escape");
      await expect(dialog).toBeVisible();
      await expect(button("Назад")).toBeDisabled();
    } finally {release.resolve();}
    await expect(dialog.getByRole("alert")).toBeFocused();
    await p.keyboard.press("Escape");
    await expect(dialog).toHaveCount(0);
    const pending=p.locator("[data-coach-pay]").getByRole("alert");
    await expect(pending).toBeFocused();
    await expect(dateField).toBeDisabled();
    await expect(button("Обновить")).toBeDisabled();
    await expect(button("Добавить правило")).toBeDisabled();
    await expect(pending).toContainText(number);
    await expect(pending).toContainText("125");
    await audit("pending");
    await p.route(api,route=>route.fulfill({status:503,body:""}),{times:1});
    await press("Повторить загрузку");
    await expect(pending).toContainText("Не удалось получить данные");
    await expect(pending).toContainText(number);
    await expect(pending).toBeFocused();
    await press("Повторить загрузку");
    await expect(status).toContainText("Данные обновлены.");
    await expect(status).toContainText(number);
    await expect(status).toBeFocused();
    await expect(dateField).toBeEnabled();
    await expect(dateField).toHaveValue(date);
    await expect(row).toContainText("125");
    p.off("request",watch);
    assert.deepEqual(reads,[date,date]);
    assert.equal(corrections.length,1);
    assert.equal(corrections[0].day,date);
    const conflict=other.waitForResponse(r=>r.url()===api && r.request().postDataJSON().action==="correct");
    await buttons(other)("Сохранить исправление").click();
    assert.equal((await conflict).status(),409);
    await expect(other.locator("[data-coach-pay]").getByRole("alert")).toContainText("Данные изменились");
    await buttons(other)("Повторить загрузку").click();
    await expect(other.locator("[data-coach-pay] article").first()).toContainText("125");
    await other.close();
    await press("Расчёт "+number);
    await expect(dialog).toBeVisible();
    await expect(dialog).toContainText("Журнал начислений");
    await expect(dialog.getByRole("article")).toHaveCount(2);
    await expect(dialog.getByRole("article").first()).toContainText(/28/);
    await audit("journal");
    await dialog.getByLabel("Причина исправления").selectOption("void");
    await press("Проверить исправление");
    await press("Сохранить исправление");
    await expect(status).toContainText("Версия 3.");
    await expect(status).toBeFocused();
    await press("Расчёт "+number);
    await expect(dialog.getByRole("article")).toHaveCount(3);
    await expect(dialog.getByRole("article").first()).toContainText("Аннулирование");
    await p.keyboard.press("Escape");
    await expect(button("Расчёт "+number)).toBeFocused();
    // The owner reconciles the entire lesson history, including a zero after a void.
    await press("Ведомость за период");
    await expect(p.getByRole("heading",{level:1,name:"Ведомость тренеров"})).toBeFocused();
    const from=p.getByLabel("Начало периода");
    const through=p.getByLabel("Конец периода");
    const trainer=p.getByLabel("Выбрать тренера");
    const result=p.getByRole("table",{name:"Занятия и начисления"});
    const reportIssue=p.locator("[data-coach-pay]").getByRole("alert");
    const exportButton=button("Скачать CSV");
    await expect(from).toHaveValue(date);
    await expect(through).toHaveValue(date);
    const plus=n=>new Date(Date.parse(date)+n*86400000).toISOString().slice(0,10);
    await through.fill(plus(31));
    await press("Сформировать");
    await expect(through).toBeFocused();
    await expect(through).toHaveAccessibleDescription(/31/);
    await expect(through).toHaveAttribute("aria-invalid","true");
    await expect(through).toBeInViewport();
    await expect(exportButton).toHaveCount(0);
    await through.fill(plus(1));
    await p.route(api,route=>route.fulfill({status:413,json:{error:"limit"}}),{times:1});
    await press("Сформировать");
    await expect(reportIssue).toBeFocused();
    await expect(reportIssue).toContainText("500");
    await expect(exportButton).toHaveCount(0);
    await expect(through).toHaveAttribute("aria-invalid","false");
    await expect(reportIssue).toBeInViewport();
    await p.keyboard.press("Tab");
    await expect(button("Только первый день")).toBeFocused();
    await p.keyboard.press("Enter");
    await expect(through).toHaveValue(date);
    await expect(result).toContainText(number);
    await expect(result).toContainText("Аннулирование");
    await expect(result.getByRole("row")).toHaveCount(2);
    await expect(result).toContainText("153");
    await expect(p.getByRole("heading",{level:2}).first()).toBeFocused();
    await audit("statement");
    await trainer.selectOption("6");
    await expect(exportButton).toHaveCount(0);
    await expect(result).toHaveCount(0);
    await press("Сформировать");
    await expect(p.locator("[data-coach-pay]")).toContainText("Нет занятий");
    await expect(exportButton).toHaveCount(0);
    await expect(p.getByRole("heading",{level:2}).first()).toBeFocused();
    await expect(result).toHaveCount(0);
    await audit("statement-empty");
    await trainer.selectOption("5");
    await from.fill(plus(-1));
    await p.route(api,route=>route.fulfill({status:503,body:""}),{times:1});
    await press("Сформировать");
    await expect(reportIssue).toBeFocused();
    await expect(trainer).toHaveValue("5");
    await expect(from).toHaveValue(plus(-1));
    await expect(reportIssue).toBeInViewport();
    await p.keyboard.press("Tab");
    await expect(button("Повторить запрос")).toBeFocused();
    await p.keyboard.press("Enter");
    await expect(result).toContainText(number);
    await expect(p.getByRole("heading",{level:2}).first()).toBeFocused();
    await expect(result).toContainText("Светлана Александровна");
    await audit("statement-coach");
    if (width===1440) {
      for (const w of [390,768,930]) {
        await p.setViewportSize({width:w,height:820});
        await audit("statement-"+w);
      }
      await p.setViewportSize({width,height:860});
    }
    const clicks=[];
    const requested=req=>{
      if(req.url()===api) clicks.push(req.postDataJSON());
    };
    p.on("request",requested);
    const download=p.waitForEvent("download");
    await press("Скачать CSV");
    const file=await download;
    const raw=fs.readFileSync(await file.path(),"utf8");
    assert.equal(file.suggestedFilename(),"MiGO-coach-5-"+plus(-1)+"-"+date+".csv");
    assert.ok(raw.startsWith("\uFEFFДата занятия;"));
    const lines=raw.trimEnd().split("\r\n");
    assert.equal(lines.length,2);
    const cells=lines[1].split(";");
    assert.equal(cells.length,13);
    assert.deepEqual(cells.slice(0,4),[date,"11:00","5",number]);
    assert.deepEqual(cells.slice(-4),["3","15300","-15300","0"]);
    assert.ok(!raw.includes("Светлана"));
    await file.delete();
    p.off("request",requested);
    assert.equal(clicks.length,1);
    assert.equal(clicks[0].action,"statement");
    assert.equal(clicks[0].coachId,5);
    await expect(result).toBeVisible();
    const unexpected=[];
    p.on("download",download=>unexpected.push(download));
    if(width===1440) {
      const extra=await cancelledLesson(b,index-1);
      await press("Скачать CSV");
      await expect(reportIssue).toContainText("Ведомость изменилась");
      await expect(result).toContainText(extra.number);
      await expect(result.getByRole("row")).toHaveCount(3);
      await expect(result).toContainText("Без записи");
      await expect(reportIssue).toBeFocused();
      await expect(reportIssue).toBeInViewport();
      await p.keyboard.press("Tab");
      await expect(exportButton).toBeFocused();
      assert.equal(unexpected.length,0);
      await audit("statement-changed");
    }
    // A changed unit or a swap still leaves 13 columns and identical data.
    // Check both the initial view and the fresh read before a download.
    await p.evaluate(()=>{
      const create=URL.createObjectURL;
      window.statementFiles=0;
      URL.createObjectURL=function(blob) {
        if (blob.type.startsWith("text/csv")) window.statementFiles++;
        return create.call(URL,blob);
      };
    });
    for(const [before,after] of [
      ["Начислено (коп.)","Начислено (₽)"],
      ["Основание;Последнее действие","Последнее действие;Основание"],
    ]) {
      for(const action of ["Сформировать","Скачать CSV"]) {
        await p.route(api,async route=>{
          const response=await route.fetch();
          const json=await response.json();
          const [header,...data]=json.report.csv.split("\r\n");
          assert.ok(header.includes(before));
          const altered=header.replace(before,after);
          assert.equal(altered.split(";").length,13);
          json.report.csv=[altered,...data].join("\r\n");
          return route.fulfill({response,json});
        },{times:1});
        await press(action);
        await expect(reportIssue).toContainText("первичные");
        await expect(reportIssue).toBeFocused();
        await expect(reportIssue).toBeInViewport();
        await expect(result).toHaveCount(0);
        await expect(exportButton).toHaveCount(0);
        assert.equal(await p.evaluate(()=>window.statementFiles),0);
        assert.equal(unexpected.length,0);
        await press("Сформировать");
        await expect(result).toContainText(number);
        await expect(exportButton).toBeEnabled();
      }
    }
    console.log("Coach header: wrong unit and swapped columns refused at both reads, no CSV created",engine.name(),width);
    await p.route(api,async route=>{
      const response=await route.fetch();
      const json=await response.json();
      json.report.csv=json.report.csv.replace(";15300;-15300;0",";15300;-15300;1");
      return route.fulfill({response,json});
    },{times:1});
    await press("Скачать CSV");
    await expect(reportIssue).toContainText("первичные");
    await expect(reportIssue).toBeFocused();
    await expect(result).toHaveCount(0);
    await expect(exportButton).toHaveCount(0);
    await press("Сформировать");
    await expect(result).toBeVisible();
    await p.route(api,async route=>{
      const response=await route.fetch();
      const json=await response.json();
      json.report.total.original++;
      return route.fulfill({response,json});
    },{times:1});
    await press("Скачать CSV");
    await expect(reportIssue).toBeFocused();
    await expect(result).toHaveCount(0);
    await expect(exportButton).toHaveCount(0);
    await press("Сформировать");
    await expect(result).toBeVisible();
    await p.route(api,route=>route.fulfill({status:409,json:{error:"inconsistent"}}),{times:1});
    await press("Скачать CSV");
    await expect(reportIssue).toBeFocused();
    await expect(exportButton).toHaveCount(0);
    assert.equal(unexpected.length,0);
    await press("К начислениям за день");
    await expect(status).toBeFocused();
    await expect(dateField).toHaveValue(date);
    await expect(row).toContainText("Аннулировано");
    console.log("Coach statement: bounds, limit, recovery, empty, roster, CSV, conflicting data and axe OK",engine.name(),width);
    // Exercise both the direct return and a return after a failed statement on another date.
    for(const failedPeriod of [false,true]){
      // Return from the statement using the keyboard. While the current day is
      // being checked, do not bring back amounts from before the statement.
      await p.keyboard.press("Shift+Tab");
      await expect(button("Ведомость за период")).toBeFocused();
      await p.keyboard.press("Enter");
      await expect(p.getByRole("heading",{level:1,name:"Ведомость тренеров"})).toBeFocused();
      await p.keyboard.press("Tab");
      await expect(button("К начислениям за день")).toBeFocused();
      if(failedPeriod){
        // Change the statement period without changing the opened day, then leave a failed read.
        const otherDay=plus(-1),statementReads=[];
        assert.notEqual(otherDay,date);
        const rejectStatement=route=>{
          const {action,from,day}=route.request().postDataJSON();
          statementReads.push({action,from,day});
          return route.fulfill({status:503,body:""});
        };
        await p.route(api,rejectStatement);
        try {
          await from.fill(otherDay);
          await through.fill(otherDay);
          await press("Сформировать");
          await expect(reportIssue).toBeFocused();
          await expect(reportIssue).toContainText("Не удалось загрузить ведомость");
          await expect(from).toHaveValue(otherDay);
          await expect(through).toHaveValue(otherDay);
          await expect(result).toHaveCount(0);
          assert.deepEqual(statementReads,[{action:"statement",from:otherDay,day:otherDay}]);
          const back=button("К начислениям за день");
          // Go backwards through the form, including each browser's native date segments.
          await p.keyboard.press("Shift+Tab");
          await expect(button("Сформировать")).toBeFocused();
          await p.keyboard.press("Shift+Tab");
          await expect(p.getByLabel("Выбрать тренера")).toBeFocused();
          await p.keyboard.press("Shift+Tab");
          for(const input of [through,from]){
            await expect(input).toBeFocused();
            let steps=0;
            do {
              await p.keyboard.press("Shift+Tab");
              steps++;
            } while(steps<6 && await input.evaluate(el=>el===document.activeElement));
            console.log("Date segments",engine.name(),steps);
          }
          await expect(back).toBeFocused();
        } finally { await p.unroute(api,rejectStatement); }
      }
      const backReads=[];
      const backGate=Promise.withResolvers();
      const holdDay=async route=>{
        const {action,day}=route.request().postDataJSON();
        backReads.push({action,day});
        if(backReads.length!==1)return route.continue();
        await backGate.promise;
        return route.fulfill({status:503,body:""});
      };
      await p.route(api,holdDay);
      try {
        await p.keyboard.press("Enter");
        try {
          await expect(status).toContainText("Обновляем начисления");
          await expect(status.locator("time")).toHaveAttribute("datetime",date);
          await expect.poll(()=>backReads.length).toBe(1);
          await expect(reportIssue).toHaveCount(0);
          assert.equal(await row.count(),0,"Old lesson visible during return");
          await expect(button("Добавить правило")).toHaveCount(0);
          await expect(exportButton).toHaveCount(0);
          await expect(status).toBeFocused();
          await expect(status).toBeInViewport();
          if(process.env.CLUB_SCREENSHOTS)await p.screenshot({
            path:path.join(process.env.CLUB_SCREENSHOTS,(failedPeriod?"return-after-error-":"return-pending-")+width+".png")});
        } finally { backGate.resolve(); }
        await expect(reportIssue).toBeFocused();
        await expect(reportIssue).toContainText("Не удалось получить данные");
        await expect(reportIssue.locator("time")).toHaveAttribute("datetime",date);
        await expect(row).toHaveCount(0);
        await expect(result).toHaveCount(0);
        await p.keyboard.press("Tab");
        await expect(button("Повторить загрузку")).toBeFocused();
        await expect(button("Повторить загрузку")).toBeInViewport();
        await audit(failedPeriod?"return-double-retry":"return-retry");
        await p.keyboard.press("Enter");
        await expect(status).toContainText("Данные обновлены.");
        await expect(status).toBeFocused();
        await expect(dateField).toHaveValue(date);
        await expect(row).toContainText("Аннулировано");
        assert.deepEqual(backReads,[{action:"read",day:date},{action:"read",day:date}]);
        assert.equal(unexpected.length,0);
        console.log("Coach return: hidden previous amounts, 503, keyboard retry on original day OK",
          failedPeriod?"after statement 503":"direct",engine.name(),width);
      } finally { backGate.resolve();await p.unroute(api,holdDay); }
    }
    await p.route(api,route=>route.fulfill({status:503,body:""}),{times:1});
    await press("Обновить");
    const warning=p.locator("[data-coach-pay]").getByRole("alert");
    await expect(warning).toBeFocused();
    await expect(warning).not.toContainText("Показаны данные");
    await press("Повторить загрузку");
    await expect(status).toContainText("Данные обновлены.");
    await expect(dateField).toHaveValue(date);
    await press("История");
    await expect(dialog.getByRole("article")).toHaveCount(index===4?1:2);
    await press("Закрыть");
    await expect(button("История")).toBeFocused();
    if(width===320) {
      // Another owner adds a shared fixed rate while the first is reviewing a stop.
      await p.getByRole("button",{name:/Изменить правило/}).click();
      await expect(field("coach")).toBeDisabled();
      await press("Остановить правило");
      await p.keyboard.press("Escape");
      await expect(button("Остановить правило")).toBeFocused();
      await p.keyboard.press("Enter");
      const peer=await b.newPage({locale:"ru-RU",viewport:{width:820,height:900}});
      await login(peer,1);
      await peer.getByRole("link",{name:/Начисления тренерам/}).click();
      await buttons(peer)("Добавить правило").press("Enter");
      await peer.locator("[name=lessonValue]").fill("400");
      await peer.locator("[name=trigger]").selectOption("attended");
      await buttons(peer)("Проверить правило").click();
      await buttons(peer)("Сохранить правило").click();
      await expect(peer.getByRole("status")).toContainText("Редакция 3.");
      await peer.close();
      await press("Остановить правило");
      await expect(warning).toContainText("Данные изменились");
      await expect(warning).toBeFocused();
      await expect(button("Добавить правило")).toBeDisabled();
      await press("Повторить загрузку");
      await expect(warning).toContainText("В журнале пока нет записи");
      await expect(dateField).toBeDisabled();
      await press("Завершить сверку");
      await expect(status).toContainText("Запись не найдена");
      await expect(status).toContainText("Данные обновлены.");
      await expect(row).toContainText("Аннулировано");
      await p.getByRole("button",{name:/Изменить правило · Светлана/}).click();
      await press("Остановить правило");
      await press("Остановить правило");
      await expect(status).toContainText("Редакция 4.");
      await expect(status).toBeFocused();
      await expect(p.getByRole("region",{name:"Правила на день"})).toContainText("Только посещение");
      await expect(p.getByRole("button",{name:/Изменить правило/})).toHaveCount(1);
      await press("Расчёт "+number);
      await expect(dialog.getByRole("article")).toHaveCount(3);
      await expect(dialog.getByRole("article").last()).toContainText("50 %");
      await expect(dialog.getByRole("article").first()).toContainText("Тренер · Правило № 2");
      await expect(dialog.getByRole("article").first()).toContainText("Цена из версии брони 1");
      await press("Закрыть");
      for (const w of [390,768,930]) {
        await p.setViewportSize({width:w,height:820});
        await audit("fallback-"+w);
      }
      await p.setViewportSize({width,height:860});
      await press("Добавить правило");
      const effective=new Date(Date.parse(date)+86400000).toISOString().slice(0,10);
      await field("from").fill(effective);
      await field("lessonValue").fill("500");
      await press("Проверить правило");
      await p.route(api,route=>route.fulfill({status:503,body:""}),{times:1});
      await press("Сохранить правило");
      await expect(dialog.getByRole("alert")).toBeFocused();
      await p.keyboard.press("Escape");
      await expect(warning).toContainText("сверьте историю");
      await expect(dateField).toHaveValue(effective);
      await expect(dateField).toBeDisabled();
      await expect(button("Показать")).toBeDisabled();
      await expect(button("Добавить правило")).toBeDisabled();
      await press("Повторить загрузку");
      await expect(status).toContainText("Данные обновлены.");
      await expect(dateField).toBeEnabled();
      await expect(dateField).toHaveValue(effective);
      await expect(row).toHaveCount(0);
      await press("История");
      await expect(dialog.getByRole("article")).toHaveCount(4);
      await press("Закрыть");
      // Commit a future rule, lose the reply, then model a new server run on retry.
      // No automatic resend and no reconciliation against the previously visible day.
      const future=new Date(Date.parse(effective)+86400000).toISOString().slice(0,10);
      await press("Добавить правило");
      await field("from").fill(future);
      await field("lessonValue").fill("527");
      await press("Проверить правило");
      const writes=[],dates=[];
      const monitor=req=>{
        if(req.url()!==api) return;
        const body=req.postDataJSON();
        if(body.action==="set") writes.push(body);
        if(body.action==="read") dates.push(body.day);
      };
      p.on("request",monitor);
      await p.route(api,async route=>{
        const reply=await route.fetch();
        assert.equal(reply.status(),200);
        assert.equal((await reply.json()).saved,5);
        return route.abort("failed");
      },{times:1});
      await press("Сохранить правило");
      await expect(dialog.getByRole("alert")).toBeFocused();
      await p.route(api,route=>route.fulfill({status:409,json:{error:"reset"}}),{times:1});
      await press("Повторить тот же запрос");
      await expect(warning).toBeFocused();
      await expect(dateField).toHaveValue(future);
      await expect(dateField).toBeDisabled();
      await expect(button("Добавить правило")).toBeDisabled();
      await expect(warning).toContainText("сверьте историю");
      await expect(warning).toContainText("527");
      await audit("retry-reset");
      await p.setViewportSize({width:1440,height:860});
      await audit("retry-reset-wide");
      await p.setViewportSize({width,height:860});
      await press("Повторить загрузку");
      await expect(status).toBeFocused();
      await expect(dateField).toBeEnabled();
      await expect(dateField).toHaveValue(future);
      await expect(p.getByRole("region",{name:"Правила на день"})).toContainText("527");
      await press("История");
      await expect(dialog.getByRole("article")).toHaveCount(5);
      await press("Закрыть");
      p.off("request",monitor);
      assert.equal(writes.length,2);
      assert.deepEqual(writes[0],writes[1]);
      assert.equal(writes[0].from,future);
      assert.deepEqual(dates,[future]);
      console.log("Coach pay reset: lost save, one explicit retry, original day read once, one new rule OK.");
    }
    if (width===1440) {
      await press("Ведомость за период");
      await press("Сформировать");
      await expect(result).toBeVisible();
      await p.route(api,route=>route.fulfill({status:403,json:{error:"denied"}}),{times:1});
      await press("Скачать CSV");
      await expect(reportIssue).toContainText("Доступ изменился");
      await expect(reportIssue).toBeFocused();
      await expect(result).toHaveCount(0);
      await expect(exportButton).toHaveCount(0);
      await expect(p.locator("[data-coach-pay]")).not.toContainText(number);
      assert.equal(unexpected.length,0);
    }
    assert.deepEqual(errors,[]);
    console.log("Coach pay recovery: busy Escape, lost commit, same-day retry, competing correction and one journal OK",engine.name(),width);
    console.log("Coach pay: keyboard, rate validation, lost reply, journal, correction, void, reload and axe OK",engine.name(),width);
  } finally {await b.close();}
}

(async()=>{await check(chromium,1440,4);await check(webkit,320,1);})()
  .catch(error=>{console.error(error);process.exitCode=1;});
