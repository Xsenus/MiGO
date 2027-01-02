// Local Playwright + axe scenario. Each report, employee and club date is synthetic.
import assert from "node:assert/strict";

export const requiredStates = ["repair","missing-week","loading","missing-day","resold","changing","empty","wrong-period"];
const cases = new WeakMap();
const days = ["2028-02-27","2028-02-28","2028-02-29","2028-03-01","2028-03-02","2028-03-03","2028-03-04"];
const repair = days[1], resold = days[2], empty = days[3];

function fixture(date) {
  const rows = (date ? [date] : days).flatMap(day => [1,2,3].map(court => {
    const closed = day === repair || (day === resold && court === 2);
    const sold = day === resold && court === 1;
    return {date:day,court,booked:sold ? 1 : 0,attended:sold ? 1 : 0,
      maintenance:closed ? 12 : 0,cancelled:sold ? 14 : closed ? 1 : 0,capacity:closed ? 0 : 12};
  }));
  const total = {booked:0,attended:0,maintenance:0,cancelled:0,capacity:0};
  for (const row of rows) for (const field of Object.keys(total)) total[field] += row[field];
  const csv = "Дата игры;Корт;Часы брони;Посещения;Часы ремонта;Отмены;Часы без ремонта\r\n" +
    rows.map(row=>Object.values(row).join(";")+"\r\n").join("");
  return {actor:"owner",days,date,rows,total,csv};
}

export async function prepare(page) {
  const state = {reads:[],missing:false,badPeriod:false,gate:null,files:[]};
  cases.set(page,state);
  page.on("download",file=>state.files.push(file.suggestedFilename()));
  await page.route("**/club/staff/data",route=>route.fulfill({json:state.badPeriod
    ? {actor:"owner",name:"Владелец второго клуба",view:"b".repeat(32)}
    : {actor:"owner",name:"Александра Константинова-Разумовская",view:"a".repeat(32)}
  }));
  await page.route("**/club/reports/data",async route=>{
    const query = route.request().postDataJSON();
    state.reads.push(query);
    const data = fixture(query.date);
    if (state.missing) data.rows = data.rows.filter(row=>row.court!==1 || row.date!==resold);
    if (state.badPeriod) data.days = days.with(0,days[1]);
    if (state.gate) await state.gate.promise;
    await route.fulfill({json:data});
  });
}

export async function inspectStates(page,capture) {
  assert.equal(new URL(page.url()).pathname,"/club/reports");
  const state = cases.get(page);
  const main = page.locator("main#report");
  await main.getByRole("heading",{name:"Загрузка кортов",exact:true}).waitFor();
  const date = main.locator("select[name=date]");
  const button = name=>main.getByRole("button",{name,exact:true});
  const save = button("Скачать CSV");
  const table = main.getByRole("table",{name:"Загрузка по дням и кортам"});
  const rows = table.locator("tbody tr");
  const totals = main.locator("dl dd");
  const status = main.getByRole("status");
  const note = {ready:"main#report [role=status] p"};
  const hidden = async () => {
    assert.equal(await table.count(),0);
    assert.equal(await totals.count(),0);
    assert.ok(await save.isDisabled());
  };
  const focus = async control => {
    assert.ok(await control.evaluate(el=>{
      const rect = el.getBoundingClientRect();
      return document.activeElement===el && rect.bottom>0 && rect.top<innerHeight;
    }),"Expected visible keyboard focus on "+control);
  };
  const choose = async day=>{
    await date.focus();
    await date.selectOption(day);
  };

  assert.equal(await rows.count(),21);
  await choose(repair);
  await table.locator('time[datetime="'+repair+'"]').first().waitFor();
  const repaired = await totals.allTextContents();
  assert.equal(await table.locator("meter").count(),0);
  assert.ok(await save.isEnabled());
  await capture("repair");
  assert.equal(await main.locator("dl dt").first().evaluate(element=>{
    const text = document.createRange();
    text.selectNodeContents(element);
    return text.getClientRects().length;
  }),1,"The availability label should fit on a single line");
  state.missing=true;
  await page.reload();
  await status.getByText(/неполны/).waitFor();
  await hidden();
  await capture("missing-week",note);
  const options = await date.locator("option").evaluateAll(items=>items.map(item=>item.value));
  assert.deepEqual({repaired,options},{repaired:["Все корты на ремонте","0","36 ч","3"],options:["",...days]});
  assert.match(await status.innerText(),/Выберите.*день/);
  // The missing court also makes this day invalid. Even an internally
  // plausible CSV must not escape while a new read is outstanding.
  state.gate=Promise.withResolvers();
  await choose(resold);
  await status.getByText(/Загружаем/).waitFor();
  await focus(date);
  await hidden();
  await capture("loading",note);
  state.gate.resolve();
  state.gate=null;
  await status.getByText(/неполны/).waitFor();
  assert.equal(await date.inputValue(),resold);
  await hidden();
  await focus(date);
  await page.keyboard.press("Tab");
  await focus(button("Повторить"));
  await capture("missing-day",note);

  state.missing=false;
  await page.keyboard.press("Enter");
  await table.locator('time[datetime="'+resold+'"]').first().waitFor();
  await focus(button("Обновить"));
  assert.deepEqual(await totals.allTextContents(),["1 из 24","1","12 ч","15"]);
  assert.equal(await rows.count(),3);
  assert.match(await rows.nth(0).innerText(),/1 из 12/);
  assert.match(await rows.nth(1).innerText(),/На ремонте весь день/);
  assert.match(await rows.nth(2).innerText(),/0 из 12/);
  assert.equal(await table.locator("meter").count(),2);
  await capture("resold");

  // Revalidation before export is a new D2 read. Do not silently save
  // the previous table or download after a successful manual retry.
  state.missing=true;
  await save.press("Enter");
  await status.getByText(/неполны/).waitFor();
  await focus(button("Повторить"));
  await hidden();
  state.missing=false;
  await page.keyboard.press("Enter");
  await table.waitFor();
  await focus(button("Обновить"));
  assert.deepEqual(state.files,[]);
  const [file] = await Promise.all([page.waitForEvent("download"),save.press("Enter")]);
  assert.deepEqual(state.files,["MiGO-owner-"+resold+".csv"]);
  const chunks = [];
  for await (const chunk of await file.createReadStream()) chunks.push(chunk);
  assert.equal(Buffer.concat(chunks).toString("utf8"),"\uFEFF"+fixture(resold).csv);

  // Finish the old export after switching days. A cancelled request normally
  // rejects in the browser, so hold it above the transport to force a late reply.
  for (const lateFailure of [false,true]) {
    if (lateFailure) {
      await choose(resold);
      await table.locator('time[datetime="'+resold+'"]').first().waitFor();
    }
    await page.evaluate(()=>{
      const original=window.fetch;
      window.fetch=(url,options)=>{
        if (url!=="/club/reports/data") return original(url,options);
        window.fetch=original;
        return new Promise(resolve=>{
          window.heldExport={query:JSON.parse(options.body),signal:options.signal,resolve};
        });
      };
    });
    await save.press("Enter");
    await status.getByText(/Проверяем доступ/).waitFor();
    await page.keyboard.press("Shift+Tab");
    await focus(button("Обновить"));
    await page.keyboard.press("Shift+Tab");
    await focus(date);
    state.gate=Promise.withResolvers();
    await date.selectOption(empty);
    await status.getByText(/Загружаем/).waitFor();
    await hidden();
    await focus(date);
    assert.deepEqual(await page.evaluate(()=>[window.heldExport.query,window.heldExport.signal.aborted]),
      [{actor:"owner",date:resold},true]);
    if (!lateFailure) await capture("changing",note);
    state.gate.resolve();
    state.gate=null;
    await table.locator('time[datetime="'+empty+'"]').first().waitFor();
    const verify = async ()=>{
      assert.equal(await date.inputValue(),empty);
      await focus(date);
      assert.equal(await rows.count(),3);
      assert.deepEqual(await table.locator("time").evaluateAll(items=>items.map(item=>item.dateTime)),[empty,empty,empty]);
      assert.deepEqual(await totals.allTextContents(),["0 из 36","0","0 ч","0"]);
      assert.equal(await table.locator("meter").count(),3);
      assert.ok(await save.isEnabled());
      assert.equal((await status.textContent()).trim(),"Отчёт обновлён.");
      assert.equal(state.files.length,1);
    };
    await verify();
    await page.evaluate(async data=>{
      window.heldExport.resolve(data ? Response.json(data) : Response.json({error:"changed"},{status:409}));
      delete window.heldExport;
      await new Promise(resolve=>requestAnimationFrame(()=>requestAnimationFrame(resolve)));
    },lateFailure ? null : fixture(resold));
    await verify();
  }
  await capture("empty");
  await choose("");
  await rows.nth(20).waitFor();
  await focus(date);
  state.badPeriod=true;
  await page.reload();
  await page.getByRole("link",{name:/Владелец второго клуба/}).waitFor();
  await status.getByText(/неполны/).waitFor();
  await hidden();
  assert.equal(await date.locator("option").count(),1);
  assert.doesNotMatch(await status.innerText(),/Выберите.*день/);
  await capture("wrong-period",note);
  const expected = [null,repair,null,resold,resold,resold,resold,resold,empty,resold,empty,null,null];
  assert.deepEqual(state.reads,expected.map(date=>({actor:"owner",date})));
  assert.equal(state.files.length,1);
}
