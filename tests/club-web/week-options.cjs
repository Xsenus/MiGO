// Disposable D2 club with two people per role. No writes in the fixed-date fixture.
const {expect}=require("@playwright/test");
const {launch,selectedBrowser}=require("./calendar-browser.cjs");
const {AxeBuilder}=require("@axe-core/playwright");
const assert=require("node:assert/strict");
const path=require("node:path");
const port=process.env.CLUB_TEST_PORT;
assert.match(port,/^[1-9]\d{0,4}$/);
const base="http://127.0.0.1:"+port+"/club";
const source=require("node:fs").readFileSync(process.env.CLUB_TEST_CODES,"utf8").replaceAll("\r\n","\n");
assert(source.startsWith("MiGO · "+base+"/staff\n"));
const codes=source.match(/^[a-f0-9]{24}$/gm);
assert.equal(codes?.length,8);

async function scenario(engine,width,index) {
  const browser=await launch(engine);
  const errors=[];
  try {
    async function open(employee) {
      const context=await browser.newContext({locale:"ru-RU",viewport:{width,height:940},
        timezoneId:width===320 ? "Pacific/Kiritimati" : "America/Los_Angeles",
        reducedMotion:width===320 ? "reduce" : "no-preference"});
      const p=await context.newPage();
      p.on("pageerror",e=>errors.push(e.name));
      if (employee!=null) {
        await p.goto(base+"/staff");
        await p.getByLabel("Личный код").fill(codes[employee]);
        await p.getByLabel("Личный код").press("Enter");
        await p.locator("#staff-sections").waitFor();
      }
      return p;
    }
    const p=await open(2);
    const writes=[];
    const requests=[];
    const calls=r=>{
      if(r.url()===base+"/gateway" && r.method()==="POST"){
        requests.push(r.method());
        if (r.postDataJSON().command) writes.push(r.postDataJSON().command.action);
      }
    };
    p.on("request",calls);
    const button=name=>p.getByRole("button",{name,exact:true});
    const week=p.locator("[data-week-options]");
    const toggle=week.locator("summary");
    const rows=week.getByRole("listitem");
    const dates=p.locator('input[name=date]');
    const slot=(time,court)=>p.locator('input[name=slot][value="'+time+"-"+court+'"]');
    const summary=p.getByRole("group",{name:"Выбор",exact:true});
    async function capture(id) {
      if (process.env.CLUB_SCREENSHOTS)
        await p.screenshot({path:path.join(process.env.CLUB_SCREENSHOTS,id+"-"+width+".png")});
    }
    async function audit(id) {
      await p.evaluate(()=>document.fonts.ready);
      assert(await p.evaluate(()=>document.documentElement.scrollWidth<=innerWidth),id);
      await toggle.scrollIntoViewIfNeeded();
      await capture(id);
      assert.deepEqual((await new AxeBuilder({page:p}).analyze()).violations.map(v=>v.id),[],id);
    }

    // Keep club dates independent of the test host and the browser's day.
    const originalCoach="Елена Александрова-Рождественская";
    let first="2026-12-29",empty=false,noPlayer=false;
    await p.route(base+"/gateway",async route=>{
      if (route.request().postDataJSON().command) return route.abort();
      const response=await route.fetch();
      const json=await response.json();
      const c=json.calendar;
      const days=c.days.map((_,i)=>new Date(Date.parse(first)+86400000*i).toISOString().slice(0,10));
      c.days=days;
      c.notices=[];
      c.coaches.find(t=>t.id===5).name=originalCoach;
      if (noPlayer) c.players=[];
      c.bookings=[{id:"d39908ad-8fc7-4aeb-a740-817a78d91606",number:"MG-0014",date:days[1],
        start:"13:00",court:1,coach:true,coachId:5,price:180000,status:"confirmed",player:"Саша",
        version:1,game:false,canChange:true,canAttend:false,payment:"paid",fullRefund:false}];
      function option(i,start,court,ids,price=180000,available=true,elapsed=false) {
        return {date:days[i],start,court,price:120000,coachedPrice:price,
          available:!empty&&available,elapsed,availableCoaches:ids,withCoach:!!ids.length};
      }
      c.slots=[
        option(0,"09:00",1,[],180000,false,true),
        option(1,"13:00",1,[],180000,false),option(1,"13:00",2,[]),
        option(2,"10:00",1,[6]),option(3,"12:00",2,[5,6]),
        option(3,"10:00",3,[5]),option(3,"10:00",1,[5],190000),
        option(3,"09:00",1,[6]),option(4,"10:00",1,[5],200000),
        option(5,"12:00",1,[],180000,false),option(6,"11:00",1,[5,6]),
      ];
      await route.fulfill({response,json});
    });
    await p.goto(base);
    await expect(dates).toHaveCount(7);
    await expect(dates.first()).toHaveAttribute("aria-current","date");
    const dateGroup=p.getByRole("radiogroup",{name:"День игры",exact:true});
    const dayCopy=[
      ["2026-12-29","29 декабря 2026","вт","29","дек"],
      ["2026-12-30","30 декабря 2026","ср","30","дек"],
      ["2026-12-31","31 декабря 2026","чт","31","дек"],
      ["2027-01-01","1 января 2027","пт","1","янв"],
      ["2027-01-02","2 января 2027","сб","2","янв"],
      ["2027-01-03","3 января 2027","вс","3","янв"],
      ["2027-01-04","4 января 2027","пн","4","янв"],
    ];
    await expect(dateGroup.locator("label")).toHaveCount(dayCopy.length);
    await expect(dateGroup.locator('input[aria-current="date"]')).toHaveCount(1);
    for (const [i,[iso,full,shortDay,number,shortMonth]] of dayCopy.entries()) {
      const radio=dates.nth(i), card=radio.locator("..");
      await expect(radio).toHaveValue(iso);
      await expect(radio).toHaveAccessibleName(new RegExp(full.replace(/ /g,"\\s+"),"i"));
      await expect(card).toBeVisible();
      for (const part of ["span","b","small"]) await expect(card.locator(":scope > "+part)).toBeVisible();
      await expect(card.locator(":scope > span")).toHaveText(new RegExp("^"+shortDay+"\\.?$","i"));
      await expect(card.locator(":scope > b")).toHaveText(number);
      await expect(card.locator(":scope > small")).toHaveText(new RegExp("^"+shortMonth+"$","i"));
    }
    {
      const viewport=p.viewportSize();
      const saved=await p.evaluate(()=>{const s=document.documentElement.style;return [s.getPropertyValue('font-size'),s.getPropertyPriority('font-size')];});
      try {
        await p.evaluate(()=>document.documentElement.style.setProperty('font-size','200%'));
        for (const w of [320,390]) {
          await p.setViewportSize({...viewport,width:w});
          await p.evaluate(async()=>{await document.fonts.ready;await new Promise(r=>requestAnimationFrame(()=>requestAnimationFrame(r)));});
          assert.equal(await p.evaluate(()=>getComputedStyle(document.documentElement).fontSize),'32px');
          const errors=await dateGroup.evaluate(g=>{
            const eps=1, out=[], cards=[...g.querySelectorAll(':scope > label')];
            const inside=(a,b)=>a.left>=b.left-eps&&a.top>=b.top-eps&&a.right<=b.right+eps&&a.bottom<=b.bottom+eps;
            const overlap=(a,b)=>Math.min(a.right,b.right)-Math.max(a.left,b.left)>eps&&Math.min(a.bottom,b.bottom)-Math.max(a.top,b.top)>eps;
            const boxes=cards.map(c=>c.getBoundingClientRect());
            if(cards.length!==7)out.push(`cards=${cards.length}`);
            for(const [i,c] of cards.entries()){
              const box=boxes[i], prev=[];
              if(!box.width||!box.height||!inside(box,g.getBoundingClientRect()))out.push(`card ${i} bounds`);
              if(boxes.slice(0,i).some(b=>overlap(box,b)))out.push(`card ${i} overlaps sibling`);
              for(const tag of ['span','b','small']){
                const part=c.querySelector(':scope > '+tag), rects=[];
                if(part&&getComputedStyle(part).visibility==='visible'){
                  const it=document.createTreeWalker(part,NodeFilter.SHOW_TEXT);
                  while(it.nextNode())if(it.currentNode.textContent.trim()){
                    const r=document.createRange();r.selectNodeContents(it.currentNode);
                    rects.push(...[...r.getClientRects()].filter(x=>x.width>0&&x.height>0));
                  }
                }
                if(!rects.length||rects.some(r=>!inside(r,box)))out.push(`${i}/${tag} empty or clipped`);
                if(rects.some(r=>prev.some(v=>overlap(r,v))))out.push(`${i}/${tag} overlaps another label`);
                prev.push(...rects);
              }
            }
            return out;
          });
          assert.deepEqual(errors,[],`Dates ${w}px, 200% root text: ${errors.join('; ')}`);
        }
      } finally {
        try {await p.setViewportSize(viewport);} finally {
          await p.evaluate(([value,priority])=>{const s=document.documentElement.style;if(value)s.setProperty('font-size',value,priority);else s.removeProperty('font-size');},saved);
        }
      }
    }
    await expect(dates.nth(3)).toHaveAccessibleName(/1 января 2027/);
    await expect(dates.nth(3).locator("..")).toContainText(/янв/i);
    const heading=p.locator("#days").locator("..");
    await expect(heading).toContainText(/декабрь 2026.*январь 2027/i);
    await dates.nth(2).check();
    await dates.nth(2).press("ArrowRight");
    await expect(dates.nth(3)).toBeChecked();
    await expect(dates.nth(3)).toBeFocused();
    await expect(heading).toContainText(/декабрь 2026.*январь 2027/i);
    await capture("dates");
    await p.locator("select[name=customer]").selectOption("guest");
    await p.locator("select[name=coach]").selectOption("5");
    await p.locator("select[name=record-court]").selectOption("2");
    await slot("12:00",2).press("Space");
    const reads=requests.length;
    await toggle.press("Enter");
    await expect(rows).toHaveCount(7);
    for (const [i,[iso,full]] of dayCopy.entries()) {
      const time=rows.nth(i).locator("time");
      await expect(time).toHaveAttribute("datetime",iso);
      await expect(time).toContainText(full.replace(/ \d{4}$/,""));
      await expect(time).toBeVisible();
    }
    await expect(rows.nth(0)).toContainText("Сегодня");
    await expect(rows.nth(1).getByRole("button")).toHaveCount(0);
    await expect(rows.nth(2).getByRole("button")).toHaveCount(0);
    await expect(rows.nth(3)).toContainText("1 января");
    await expect(rows.nth(3)).toContainText(/10:00–11:00.*Корт 1/);
    await expect(rows.nth(3)).toContainText(/1\s?900\s*₽/);
    await expect(rows.nth(3)).toContainText("Вариантов · 3");
    await expect(slot("12:00",2)).toBeChecked();
    const byCourt=week.getByRole("combobox",{name:"Корт",exact:true});
    const byHour=week.getByRole("combobox",{name:"Начало",exact:true});
    await expect(byCourt).toHaveValue("");
    await expect(byHour).toHaveValue("");
    // The 13:00 slot is occupied on court 1, regardless of coach selection.
    const occupancyReads=requests.length;
    const daily=p.getByRole("region",{name:"Записи на день"}).getByRole("article");
    await expect(daily).toHaveCount(0);
    await p.locator("select[name=coach]").selectOption("none");
    await byHour.selectOption("13:00");
    await byCourt.selectOption("1");
    await expect(week).toContainText("На этой неделе нет подходящего времени");
    await expect(rows.nth(1)).toContainText("Нет свободных часов");
    await expect(week.getByRole("button")).toHaveCount(0);
    await expect(slot("12:00",2)).toBeChecked();
    for (const filter of ["2", ""]) {
      await byCourt.selectOption(filter);
      await expect(week.getByRole("button")).toHaveCount(1);
      await expect(rows.nth(1)).toContainText("13:00–14:00 · Корт 2");
      await expect(rows.nth(1)).toContainText("Вариантов · 1");
      await expect(week).not.toContainText("13:00–14:00 · Корт 1");
      await expect(dates.nth(3)).toBeChecked();
      await expect(slot("12:00",2)).toBeChecked();
    }
    await expect(summary).toBeVisible();
    await expect(summary).toContainText("12:00–13:00");
    await expect(summary).toContainText("Корт 2");
    await expect(p.locator("select[name=record-court]")).toHaveValue("2");
    await expect(daily).toHaveCount(0);
    await byHour.selectOption("");
    await p.locator("select[name=coach]").selectOption("5");
    await expect(p.locator("select[name=coach]")).toHaveValue("5");
    // Open <details> can still lose its rendered contents after the shift note is reinserted.
    await expect(toggle).toBeVisible();
    await expect(byCourt).toBeVisible();
    await expect(byHour).toBeVisible();
    await expect(rows).toHaveCount(7);
    await toggle.scrollIntoViewIfNeeded();
    await capture("return-filter");
    await expect(byCourt).toHaveValue("");
    await expect(byHour).toHaveValue("");
    await expect(slot("12:00",2)).toBeChecked();
    assert.equal(requests.length,occupancyReads);
    assert.deepEqual(writes,[]);
    await byCourt.selectOption("2");
    await expect(rows.nth(3)).toContainText("12:00–13:00 · Корт 2");
    await expect(rows.nth(3)).toContainText("Вариантов · 1");
    await byHour.selectOption("10:00");
    await expect(week).toContainText("На этой неделе нет подходящего времени");
    await expect(week.getByRole("button")).toHaveCount(0);
    await expect(slot("12:00",2)).toBeChecked();
    await byCourt.selectOption("3");
    await expect(rows.nth(3)).toContainText("10:00–11:00 · Корт 3");
    await expect(p.locator("select[name=record-court]")).toHaveValue("2");
    await expect(slot("12:00",2)).toBeChecked();
    await byCourt.selectOption("");
    await expect(rows.nth(3)).toContainText("Вариантов · 2");
    await byHour.selectOption("");
    await expect(rows.nth(3)).toContainText("Вариантов · 3");
    await audit("week");
    if (width===1440) {
      for (const w of [365,390,640,641,768,820,927,928,929,1024,1440]) {
        await p.setViewportSize({width:w,height:940});
        assert(await p.evaluate(()=>document.documentElement.scrollWidth<=innerWidth),String(w));
      }
    }
    if (width===320) {
      await p.evaluate(()=>document.documentElement.style.fontSize="200%");
      assert.equal(await p.evaluate(()=>getComputedStyle(document.documentElement).fontSize),"32px");
      assert(await dateGroup.evaluate(el=>el.scrollWidth<=el.clientWidth));
      await toggle.evaluate(el=>el.scrollIntoView({block:"start"}));
      await capture("zoom-filters");
      await rows.nth(3).getByRole("button").evaluate(el=>el.scrollIntoView({block:"start"}));
      await capture("zoom");
      assert(await week.evaluate(el=>el.scrollWidth<=el.clientWidth));
      await expect(summary).toHaveCSS("position","static");
      await summary.evaluate(el=>el.scrollIntoView({block:"start"}));
      await capture("zoom-selection");
      assert(await summary.evaluate(el=>el.scrollWidth<=el.clientWidth));
      const confirm=summary.getByRole("button",{name:/К проверке/});
      assert(await confirm.evaluate(el=>el.clientHeight<parseFloat(getComputedStyle(el).lineHeight)*2+20));
      await p.evaluate(()=>document.documentElement.style.removeProperty("font-size"));
    }
    // The filter must not replace the independently selected 12:00 court 2 slot.
    await byCourt.selectOption("3");
    await byHour.selectOption("10:00");
    await toggle.focus();
    await p.keyboard.press("Tab");
    await expect(byCourt).toBeFocused();
    await p.keyboard.press("Tab");
    await expect(byHour).toBeFocused();
    await p.keyboard.press("Shift+Tab");
    await expect(byCourt).toBeFocused();
    await p.keyboard.press("Shift+Tab");
    await expect(toggle).toBeFocused();
    async function expectWeekSelection(open) {
      await expect(dates.nth(3)).toBeChecked();
      await expect(p.locator('input[name=date]:checked')).toHaveValue(dayCopy[3][0]);
      await expect(slot("12:00",2)).toBeChecked();
      await expect(p.locator("select[name=record-court]")).toHaveValue("2");
      if (open) {
        await expect(byCourt).toHaveValue("3");
        await expect(byHour).toHaveValue("10:00");
        await expect(rows.nth(3)).toContainText("10:00–11:00 · Корт 3");
      }
      assert.equal(requests.length,reads);
      assert.deepEqual(writes,[]);
    }
    // Exercise both native summary activation keys from the real Tab path.
    for (const [closeKey, openKey] of [["Space","Enter"], ["Enter","Space"]]) {
      await expectWeekSelection(true);
      await p.keyboard.press(closeKey);
      await expect(week).toHaveJSProperty("open",false);
      await expect(toggle).toBeFocused();
      await expect(rows).toHaveCount(0);
      await expect(byCourt).toHaveCount(0);
      await expect(byHour).toHaveCount(0);
      await expectWeekSelection(false);
      if (closeKey==="Space") await capture("folded");
      await p.keyboard.press(openKey);
      await expect(week).toHaveJSProperty("open",true);
      await expect(toggle).toBeFocused();
      await expect(rows).toHaveCount(dayCopy.length);
      for (const [i,[iso]] of dayCopy.entries()) {
        const time=rows.nth(i).locator("time");
        await expect(time).toBeVisible();
        await expect(time).toHaveAttribute("datetime",iso);
      }
      await expectWeekSelection(true);
      if (openKey==="Enter") await capture("reopened");
      await p.keyboard.press("Tab");
      await expect(byCourt).toBeFocused();
      await p.keyboard.press("Shift+Tab");
      await expect(toggle).toBeFocused();
    }
    await byCourt.selectOption("");
    await byHour.selectOption("");
    await expect(toggle).toBeFocused();
    await p.keyboard.press("Tab");
    await expect(byCourt).toBeFocused();
    await p.keyboard.press("Tab");
    await expect(byHour).toBeFocused();
    await p.keyboard.press("Tab");
    await expect(rows.nth(3).getByRole("button")).toBeFocused();
    await p.keyboard.press("Enter");
    await expect(slot("10:00",1)).toBeChecked();
    await expect(slot("10:00",1)).toBeFocused();
    await expect(rows).toHaveCount(0);
    await capture("chosen");
    assert(await slot("10:00",1).evaluate(el=>{
      const r=el.getBoundingClientRect();
      return el===document.elementFromPoint(r.x+r.width/2,r.y+r.height/2);
    }),"Selected radio should remain visible above the action bar");
    await expect(summary).toContainText(/1\s?900\s*₽/);
    await expect(p.locator("select[name=customer]")).toHaveValue("guest");
    await expect(p.locator("select[name=record-court]")).toHaveValue("2");
    assert.equal(requests.length,reads);
    await dates.nth(1).check();
    await p.locator("select[name=record-court]").selectOption("");
    await button("Перенести").press("Enter");
    const transfer=p.getByRole("group",{name:"Перенос № MG-0014",exact:true});
    const trainerChoice=p.locator("select[name=coach]");
    await expect(trainerChoice).toHaveValue("5");
    await trainerChoice.selectOption("6");
    await transfer.scrollIntoViewIfNeeded();
    await capture("transfer");
    await expect(transfer).toContainText("30 декабря · 13:00–14:00 · Корт 1");
    await expect(transfer).toContainText(originalCoach);
    await expect(transfer).not.toContainText("Павел Светлов");
    await expect(trainerChoice).toHaveValue("6");
    await trainerChoice.selectOption("5");
    await toggle.press("Enter");
    await expect(rows.nth(1)).toContainText("13:00–14:00 · Корт 2");
    await expect(rows.nth(3)).toContainText("10:00–11:00 · Корт 3");
    await expect(rows.nth(3)).toContainText("Вариантов · 2");
    await expect(rows.nth(4).getByRole("button")).toHaveCount(0);
    await audit("paid");
    await rows.nth(3).getByRole("button").press("Enter");
    await expect(slot("10:00",3)).toBeFocused();
    await expect(dates.nth(3)).toBeChecked();
    await expect(transfer).toContainText("30 декабря · 13:00–14:00 · Корт 1");
    await expect(transfer).toContainText(originalCoach);
    await p.getByRole("button",{name:/К проверке/}).press("Enter");
    const dialog=p.getByRole("dialog");
    await expect(dialog).toContainText("1 января");
    await expect(dialog).toContainText(/1\s?800\s*₽/);
    await p.keyboard.press("Escape");
    await button("Оставить как есть").press("Enter");
    await expect(dates.nth(3)).toBeFocused();
    await expect(transfer).toHaveCount(0);
    assert.deepEqual(writes,[]);
    await button("Ремонт").press("Enter");
    await toggle.press("Enter");
    await expect(week).not.toContainText("₽");
    await expect(rows.nth(3)).toContainText("09:00–10:00 · Корт 1");
    await button("Ручная бронь").press("Enter");
    await p.route(base+"/gateway",r=>r.fulfill({status:503}),{times:1});
    await button("Обновить").press("Enter");
    await expect(p.getByRole("status").filter({hasText:"Не удалось обновить"})).toBeFocused();
    first="2028-02-26";empty=true;
    await button("Обновить расписание").press("Enter");
    await expect(dates.nth(3)).toHaveAccessibleName(/29 февраля 2028/);
    await expect(heading).toContainText(/февраль.*март 2028/i);
    await expect(week.getByRole("button")).toHaveCount(0);
    await expect(week).toContainText("На этой неделе нет подходящего времени");
    await expect(week.getByRole("status")).toHaveText("На этой неделе нет подходящего времени.");
    await expect(week.getByRole("status")).toBeVisible();
    const emptyDays=["2028-02-26","2028-02-27","2028-02-28","2028-02-29","2028-03-01","2028-03-02","2028-03-03"];
    await expect(dates).toHaveCount(7);
    await expect(rows).toHaveCount(7);
    for (const [i,iso] of emptyDays.entries()) {
      await expect(dates.nth(i)).toHaveValue(iso);
      await expect(rows.nth(i).locator("time")).toHaveAttribute("datetime",iso);
      await expect(rows.nth(i).getByText("Нет свободных часов",{exact:true})).toBeVisible();
    }
    await audit("empty");
    first="2028-09-11";noPlayer=true;
    await button("Обновить").press("Enter");
    await expect(heading).toContainText("сентябрь 2028");
    await expect(week).toHaveCount(0);
    assert.deepEqual(writes,[]);
    await p.close();

    // Real commands below use the unmodified calendar, one explicit booking per browser.
    const admin=await open(3);
    admin.on("request",calls);
    await admin.goto(base);
    const options=admin.locator("[data-week-options]");
    await options.locator("summary").press("Enter");
    const choice=options.getByRole("listitem").nth(index).getByRole("button");
    const date=await admin.locator("input[name=date]").nth(index).inputValue();
    await choice.press("Enter");
    const selected=admin.locator("input[name=slot]:checked");
    await expect(selected).toBeFocused();
    const [time,court]=(await selected.inputValue()).split("-");
    // The other administrator has the same hour selected when the booking arrives.
    const other=await open(2);
    other.on("request",calls);
    await other.goto(base);
    const panel=other.locator("[data-week-options]");
    const dayChoice=panel.getByRole("listitem").nth(index).getByRole("button");
    const chosen=other.locator("input[name=slot]:checked");
    await panel.locator("summary").press("Enter");
    await dayChoice.press("Enter");
    await expect(chosen).toHaveValue(time+"-"+court);
    await panel.locator("summary").press("Enter");
    await panel.locator("select[name=week-hour]").selectOption(time);
    const exactCourt=panel.locator("select[name=week-court]");
    const row=panel.getByRole("listitem").nth(index);
    await exactCourt.selectOption(court);
    await expect(dayChoice).toContainText("Корт "+court);
    await expect(dayChoice).toContainText("Вариантов · 1");
    const beforeRefresh=requests.length;
    assert.deepEqual(writes,[]);
    await admin.getByRole("button",{name:/К проверке/}).press("Enter");
    await admin.getByRole("button",{name:"Забронировать корт"}).press("Enter");
    const card=admin.getByRole("article");
    await expect(card).toContainText(time+"–");
    await expect(card).toContainText("Корт "+court);
    const bookingId=await card.getAttribute("id");
    assert.match(bookingId,/^booking-[a-f0-9-]+$/);
    await expect(admin.locator("input[name=date]:checked")).toHaveValue(date);
    await admin.close();
    await other.getByRole("button",{name:"Обновить",exact:true}).press("Enter");
    await expect(other.getByRole("status").filter({hasText:"Это время уже заняли"})).toBeFocused();
    await expect(chosen).toHaveCount(0);
    await expect(other.getByRole("button",{name:/К проверке/})).toBeDisabled();
    await expect(panel.locator("select[name=week-hour]")).toHaveValue(time);
    await expect(exactCourt).toHaveValue(court);
    await expect(row.getByText("Нет свободных часов",{exact:true})).toBeVisible();
    await expect(dayChoice).toHaveCount(0);
    await expect(row.locator("time")).toHaveAttribute("datetime",date);
    await expect(panel.getByRole("button").first()).toBeVisible();
    if (process.env.CLUB_SCREENSHOTS)
      await other.screenshot({path:path.join(process.env.CLUB_SCREENSHOTS,"busy-"+width+".png")});
    await exactCourt.selectOption("");
    await expect(dayChoice).toContainText("Вариантов · 2");
    await expect(dayChoice).not.toContainText("Корт "+court);
    await expect(chosen).toHaveCount(0);
    await dayChoice.press("Enter");
    await expect(chosen).toBeFocused();
    const alternative=await chosen.inputValue();
    assert.equal(alternative.split("-")[0],time);
    assert.notEqual(alternative,time+"-"+court);
    assert.equal(requests.length-beforeRefresh,2);
    await other.close();
    const player=await open();
    player.on("request",calls);
    await player.goto(base);
    const publicWeek=player.locator("[data-week-options]");
    const playerSummary=player.getByRole("group",{name:"Выбор",exact:true});
    if (width===320) {
      await player.setViewportSize({width:320,height:740});
      await expect(playerSummary).toHaveCSS("position","static");
      await publicWeek.locator("summary").click();
    } else await publicWeek.locator("summary").press("Enter");
    const next=publicWeek.getByRole("listitem").nth(index).getByRole("button");
    await expect(next).not.toContainText(time+"–"+String(+time.slice(0,2)+1).padStart(2,"0")+":00 · Корт "+court);
    if (width===320) await next.click();
    else await next.press("Enter");
    if (width===320) await expect(playerSummary).toHaveCSS("position","sticky");
    await expect(player.locator("input[name=slot]:checked")).toBeFocused();
    await expect(player.locator("input[name=slot]:checked")).toHaveValue(alternative);
    // The real booking was for a court only. Trying a coach must not relabel it.
    await player.locator("#"+bookingId).getByRole("button",{name:"Перенести",exact:true}).press("Enter");
    const plain=player.getByRole("group",{name:/^Перенос № /});
    await expect(plain).toContainText("Без тренера");
    await player.locator("select[name=coach]").selectOption("6");
    await expect(plain).toContainText("Без тренера");
    await expect(plain).not.toContainText("Павел Светлов");
    await plain.getByRole("button",{name:"Оставить как есть"}).press("Enter");
    await expect(player.locator("input[name=date]:checked")).toBeFocused();
    await expect(plain).toHaveCount(0);
    assert.deepEqual(writes,["book"]);
    assert.deepEqual(errors,[]);
    console.log("Club week, year and leap day, filters, paid move, repair, retry, real admin booking, second admin refresh, player and axe OK",engine,width);
  } finally {await browser.close();}
}
(async()=>{
  const browser=selectedBrowser();
  await scenario(browser || "chrome",1440,3);
  await scenario(browser || "webkit",320,4);
})()
  .catch(e=>{console.error(e.stack.replace(/[a-f0-9]{24,}/gi,"[redacted]"));process.exitCode=1;});
