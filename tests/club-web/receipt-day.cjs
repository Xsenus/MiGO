// Run on a fresh disposable staff club. A lost response must never replay a transfer.
const {AxeBuilder}=require("@axe-core/playwright");
const {expect}=require("@playwright/test");
const {launch,selectedBrowser}=require("./calendar-browser.cjs");
const fs=require("node:fs"),path=require("node:path"),assert=require("node:assert/strict");
const port=process.env.CLUB_TEST_PORT;
assert.match(port,/^[1-9]\d{0,4}$/);
const base="http://127.0.0.1:"+port+"/club";
const source=fs.readFileSync(process.env.CLUB_TEST_CODES,"utf8").replaceAll("\r\n","\n");
assert(source.startsWith("MiGO · "+base+"/staff\n"));
const codes=source.match(/^[a-f0-9]{24}$/gm);
assert.equal(codes.length,8);

async function check(engine, width, index) {
  const b=await launch(engine);
  try {
    const context=await b.newContext({locale:"ru-RU", viewport:{width,height:820},
      reducedMotion:width===320?"reduce":"no-preference"});
    const p=await context.newPage();
    p.setDefaultTimeout(7500);
    const button=name=>p.getByRole("button",{name,exact:true});
    const day=i=>p.locator("input[name=date]").nth(i);
    const slot=id=>p.locator('input[name=slot][value="'+id+'"]');
    const filter=name=>p.locator('select[name=record-'+name+']');
    const rows=p.getByRole("region",{name:"Записи на день"}).getByRole("article");
    await p.goto(base+"/staff");
    await p.getByLabel("Личный код").fill(codes[2]);
    await p.getByLabel("Личный код").press("Enter");
    await p.getByRole("link",{name:/Расписание/}).click();
    await day(index).check();
    await p.locator("select[name=coach]").selectOption("5");
    await slot("11:00-1").press("Space");
    await button("К проверке").press("Enter");
    await button("Забронировать корт").press("Enter");
    await expect(rows).toHaveCount(1);
    const number=(await rows.innerText()).match(/MG-\d+/)[0];
    await filter("court").selectOption("1");
    await filter("status").selectOption("confirmed");
    await filter("coach").selectOption("5");
    await button("Перенести").press("Enter");
    await day(index+1).check();
    await slot("12:00-3").press("Space");
    await button("К проверке").press("Enter");
    const calls=[];
    await p.route(base+"/gateway",async route=>{
      const body=route.request().postDataJSON();
      if(body.command?.action==="move") {
        calls.push(body.command);
        const result=await route.fetch();
        assert.equal(result.status(),200);
        return route.abort("failed");
      }
      if(body.lookup)calls.push(body.lookup);
      return route.continue();
    });
    await button("Подтвердить перенос").press("Enter");
    await expect(button("Проверить результат")).toBeVisible();
    // B moves the same lesson before A checks the receipt of the first command.
    const peer=await b.newPage({locale:"ru-RU"});
    peer.setDefaultTimeout(7500);
    await peer.goto(base+"/staff");
    await peer.getByLabel("Личный код").fill(codes[3]);
    await peer.getByLabel("Личный код").press("Enter");
    await peer.getByRole("link",{name:/Расписание/}).click();
    const peerDate=i=>peer.locator("input[name=date]").nth(i);
    const peerButton=name=>peer.getByRole("button",{name,exact:true});
    await peerDate(index+1).check();
    await peer.getByRole("article").filter({hasText:number}).getByRole("button",{name:"Перенести"}).click();
    await peerDate(index+2).check();
    await peer.locator('input[name=slot][value="13:00-2"]').press("Space");
    await peerButton("К проверке").click();
    await peerButton("Подтвердить перенос").click();
    await expect(peer.getByRole("status").filter({hasText:"Бронь перенесена"})).toContainText(number);
    await p.bringToFront();
    await button("Проверить результат").press("Enter");
    const receipt=p.getByRole("status").filter({hasText:number});
    await expect(receipt).toBeFocused();
    // Another move changes the version, even though the status remains confirmed.
    await expect(receipt).not.toContainText("Статус записи изменился");
    await expect(receipt).toContainText("После этого запись изменили.");
    await expect(receipt).toContainText("Стоимость по исходной квитанции");
    await expect(receipt).toContainText(/Аренда корта\s*1\s?200\s?₽/);
    await expect(receipt).toContainText(/Тренер\s*800\s?₽/);
    await expect(receipt).toContainText("Сейчас · Подтверждена");
    const currentDate = new Intl.DateTimeFormat("ru-RU", {day:"numeric",month:"long",timeZone:"UTC"})
      .format(new Date(await day(index+2).inputValue()));
    await expect(receipt).toContainText(currentDate+" · 13:00–14:00 · Корт 2");
    await expect(receipt).not.toContainText(/12:00|Корт 3/);
    if(process.env.CLUB_SCREENSHOTS)
      await p.screenshot({path:path.join(process.env.CLUB_SCREENSHOTS,"late-receipt-"+width+".png")});
    assert.equal(calls.length,2);
    assert.deepEqual(calls[0],calls[1]);
    await expect(day(index+1)).toBeChecked();
    await expect(filter("court")).toHaveValue("1");
    await expect(rows).toHaveCount(0);
    await receipt.getByRole("link").press("Enter");
    await expect(day(index+2)).toBeChecked();
    await expect(rows).toHaveAttribute("id","booking-"+calls[0].id);
    await expect(rows).toBeFocused();
    await expect(filter("court")).toHaveValue("");
    await expect(filter("coach")).toHaveValue("5");
    await expect(filter("status")).toHaveValue("confirmed");
    await expect(rows).toContainText(number);
    await expect(rows).toContainText("Корт 2");
    await expect(rows).toContainText("13:00–14:00");
    // A later day choice must not turn a receipt into a link to the current list.
    await day(index).check();
    await slot("11:00-1").press("Space");
    await filter("court").selectOption("2");
    await receipt.getByRole("link").press("Enter");
    await expect(day(index+2)).toBeChecked();
    await expect(rows).toBeFocused();
    await expect(filter("court")).toHaveValue("2");
    await expect(p.locator("input[name=slot]:checked")).toHaveCount(0);
    assert.equal(calls.length,2);
    assert.deepEqual((await new AxeBuilder({page:p}).analyze()).violations.map(v=>v.id),[]);
    assert(await p.evaluate(()=>document.documentElement.scrollWidth<=innerWidth));
    await rows.scrollIntoViewIfNeeded();
    if(process.env.CLUB_SCREENSHOTS)
      await p.screenshot({path:path.join(process.env.CLUB_SCREENSHOTS,"move-"+width+".png")});
    await day(index).check();
    await expect(rows).toHaveCount(0);
    await expect(slot("11:00-1")).toHaveCount(1);
    await day(index+1).check();
    await expect(rows).toHaveCount(0);
    await expect(slot("12:00-3")).toHaveCount(1);
    // A prepares another move. B edits the same record before A submits or refreshes.
    await day(index+2).check();
    await p.unroute(base+"/gateway");
    const writes=[];
    p.on("request",r=>{
      if(r.url()===base+"/gateway" && r.method()==="POST" && r.postDataJSON().command)
        writes.push(r.postDataJSON().command.action);
    });
    async function peerMove(next,time) {
      await peer.bringToFront();
      const card=peer.getByRole("article").filter({hasText:number});
      await card.getByRole("button",{name:"Перенести"}).press("Enter");
      await peerDate(next).check();
      await peer.locator('input[name=slot][value="'+time+'"]').press("Space");
      await peerButton("К проверке").press("Enter");
      await peerButton("Подтвердить перенос").press("Enter");
      await expect(card).toContainText(time.slice(0,5)+"–");
      await p.bringToFront();
    }
    const original="booking-"+calls[0].id;
    async function follow(text,next,time) {
      const warning=p.getByRole("status").filter({hasText:text});
      await expect(warning).toBeFocused();
      await expect(warning).toContainText(number);
      await expect(warning).toContainText(time);
      await expect(day(index+1)).toBeChecked();
      await expect(rows).toHaveCount(0);
      await expect(button("Оставить как есть")).toHaveCount(0);
      await expect(p.locator("input[name=slot]:checked")).toHaveCount(0);
      const target=warning.getByRole("link",{name:/К записи/});
      await expect(target).toHaveAttribute("href","#"+original);
      if (process.env.CLUB_SCREENSHOTS)
        await p.screenshot({path:path.join(process.env.CLUB_SCREENSHOTS,"conflict-"+next+"-"+width+".png")});
      assert.deepEqual((await new AxeBuilder({page:p}).analyze()).violations.map(v=>v.id),[]);
      assert(await p.evaluate(()=>document.documentElement.scrollWidth<=innerWidth));
      await target.press("Enter");
      await expect(day(next)).toBeChecked();
      await expect(rows).toBeFocused();
      await expect(rows).toHaveAttribute("id",original);
      await expect(rows).toContainText(number);
      await expect(filter("coach")).toHaveValue("5");
      await expect(filter("status")).toHaveValue("confirmed");
      await expect(filter("court")).toHaveValue("");
      assert.deepEqual(writes,["move"]);
    }
    await button("Перенести").press("Enter");
    await day(index+1).check();
    await slot("15:00-1").press("Space");
    await button("К проверке").press("Enter");
    await peerMove(index,"14:00-3");
    await expect(filter("court")).toHaveValue("2");
    const stale=p.waitForResponse(r=>r.url()===base+"/gateway" && r.request().postDataJSON().command?.action==="move");
    await button("Подтвердить перенос").press("Enter");
    assert.equal((await stale).status(),409);
    await follow("Перенос не выполнен",index,"14:00–15:00 · Корт 3");

    await filter("court").selectOption("3");
    await button("Перенести").press("Enter");
    await day(index+1).check();
    await slot("15:00-1").press("Space");
    await peerMove(index+2,"13:00-2");
    await peer.close();
    await button("Обновить").press("Enter");
    await follow("Исходная запись изменилась",index+2,"13:00–14:00 · Корт 2");

    // A stale quote can have the same booking version. The other profile can also see
    // a response where the original record has left the returned week. Neither is
    // evidence of an updated booking. Read only, without sending the proposed move.
    await button("Перенести").press("Enter");
    await day(index+1).check();
    await slot("15:00-1").press("Space");
    await button("К проверке").press("Enter");
    await p.route(base+"/gateway",async route=>{
      const {command}=route.request().postDataJSON();
      const response=await route.fetch({postData:{actor:"admin"}});
      const json=await response.json();
      const row=json.calendar.bookings.find(item=>item.id===command.id);
      assert.equal(row.version,command.version);
      if (width===320) json.calendar.bookings=json.calendar.bookings.filter(item=>item.id!==command.id);
      await route.fulfill({response,status:409,json:{...json,error:"stale",key:command.key}});
    },{times:1});
    await button("Подтвердить перенос").press("Enter");
    const quote=p.getByRole("status").filter({hasText:"Проверьте расписание и сумму"});
    await expect(quote).toBeFocused();
    await expect(quote.getByRole("link")).toHaveCount(0);
    await expect(quote).not.toContainText(number);
    await button("Обновить расписание").press("Enter");
    await expect(day(index+1)).toBeFocused();
    if (width!==320) await button("Оставить как есть").press("Enter");
    await day(index+2).check();
    await expect(rows).toHaveAttribute("id",original);
    assert.deepEqual(writes,["move","move"]);

    // Simulate a receipt whose booking has left the returned window.
    await rows.getByRole("button",{name:"Отменить",exact:true}).click();
    await p.route(base+"/gateway",async route=>{
      const response=await route.fetch();
      const json=await response.json();
      assert.equal(json.result.id,calls[0].id);
      json.calendar.bookings=json.calendar.bookings.filter(row=>row.id!==json.result.id);
      await route.fulfill({response,json});
    },{times:1});
    await button("Отменить бронь").press("Enter");
    const gone=p.getByRole("status").filter({hasText:"Запись недоступна в текущем расписании."});
    await expect(gone).toBeFocused();
    await expect(gone).toContainText(number);
    await expect(gone).toContainText("Запрос выполнен");
    await expect(gone).not.toContainText(/Статус записи изменился|После этого запись изменили|Сейчас ·|Корт [123]/);
    await expect(gone.getByRole("link")).toHaveCount(0);
    assert.deepEqual(writes,["move","move","cancel"]);
    console.log("Two admins, lost response, stale move, draft refresh, latest day, filters, focus and absent target OK",engine,width);
  } finally {await b.close()}
}
(async()=>{
  const engine=selectedBrowser();
  await check(engine || "chrome",1440,1);
  await check(engine || "webkit",320,4);
})()
  .catch(e=>{console.error(e.stack.replace(/[a-f0-9]{24,}/gi,"[redacted]"));process.exitCode=1;});
