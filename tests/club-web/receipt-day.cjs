// Run on a fresh disposable staff club. A lost response must never replay a transfer.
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

async function check(engine, width, index) {
  const b=await engine.launch(engine===chromium?{channel:"chrome"}:{});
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
    await peer.close();
    await button("Проверить результат").press("Enter");
    const receipt=p.getByRole("status").filter({hasText:"Статус записи изменился"});
    await expect(receipt).toContainText(number);
    await expect(receipt).toBeFocused();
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
    // Simulate a receipt whose booking has left the returned window.
    await day(index+2).check();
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
    await expect(gone.getByRole("link")).toHaveCount(0);
    console.log("Two admins, two transfers, one original lookup, latest day, filters, focus and absent target OK",engine.name(),width);
  } finally {await b.close()}
}
(async()=>{await check(chromium,1440,1);await check(webkit,320,4)})()
  .catch(e=>{console.error(e.stack.replace(/[a-f0-9]{24,}/gi,"[redacted]"));process.exitCode=1;});
