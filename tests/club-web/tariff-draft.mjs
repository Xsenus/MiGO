// Isolated LocalClub browser test. All data requests and both writes are intercepted.
import assert from "node:assert/strict";

export const requiredStates = ["draft","waiting","refreshed","failed","conflict","reviewed","saved",
  "added","read-only","restored","restart","rollover","old-date","corrected"];
const sessions = new WeakMap();
const runA = "10000000-0000-0000-0000-000000000001";
const runB = "10000000-0000-0000-0000-000000000002";
const rate = {id:"20000000-0000-0000-0000-000000000001",
  band:{court:1,from:"2044-02-01",through:"2044-02-07",days:[1,2,3,4,5,6,7],start:16,end:18,
    price:160000,coach:50000}};
const neighbor = {...rate,id:"20000000-0000-0000-0000-000000000002",band:{...rate.band,court:3}};
const read = {action:"read",actor:"admin"};

export async function prepare(page, failureStatus=200) {
  const state = {reads:[],writes:[],hold:null,fail:false,plan:{
    actor:"admin",run:runA,revision:2,tariffPartition:"a0000000-0000-0000-0000-000000000001",canEdit:true,policy:{sameDay:false,adminEdit:true},
    defaults:{day:120000,evening:180000,coach:60000},today:"2044-01-31",last:"2045-01-30",
    rules:[rate],history:[]
  }};
  sessions.set(page,state);
  await page.route("**/club/staff/data",route=>route.fulfill({json:{
    actor:"admin",name:"Александра Константинова-Разумовская",view:"a".repeat(32)
  }}));
  await page.route("**/club/tariffs/data",async route=>{
    const incoming=route.request().postDataJSON();
    if (incoming.action==="read") {
      state.reads.push(incoming);
      if (state.hold) await state.hold.promise;
      if (state.fail) return route.fulfill({status:failureStatus,json:{error:"unavailable"}});
      return route.fulfill({json:state.plan});
    }
    state.writes.push(incoming);
    if (!state.accept) return route.fulfill({status:409,json:{error:"stale"}});
    return route.fulfill({json:{...state.plan,saved:state.plan.revision}});
  });
}

export async function inspectStates(page,capture) {
  assert.equal(page.url(),new URL("/club/tariffs",page.url()).href);
  const state=sessions.get(page);
  const main=page.locator("main#rates");
  const button=name=>main.getByRole("button",{name,exact:true});
  const refresh=button("Обновить"), status=main.getByRole("status");
  const add=main.locator("form").filter({has:page.getByRole("heading",{name:"Новый тариф"})});
  const edit=main.getByRole("form",{name:"Изменить цену"});
  const row=main.getByRole("listitem").filter({hasText:"Корт 1 ·"});
  const field=(root,name)=>root.locator("[name="+name+"]");
  const open=()=>row.getByRole("button",{name:"Изменить цену",exact:true}).press("Enter");
  const fill=async (form,values)=>{
    for (const [name,value] of Object.entries(values)) {
      if (["court","start","end"].includes(name)) await field(form,name).selectOption(value);
      else await field(form,name).fill(value);
    }
  };
  const draft={court:"2",from:"2044-02-02",through:"2044-02-05",start:"16",end:"18",amount:"1234,56",coach:"789,00"};
  const change={since:"2044-02-03",amount:"1876,54",coach:"432,10"};
  const check=async (form,values)=>{
    assert.equal(await form.count(),1,"draft form lost");
    for (const [name,value] of Object.entries(values))
      assert.equal(await field(form,name).inputValue(),value,name);
  };
  const checkDraft=async ()=>{
    await check(add,draft);
    assert.deepEqual(await add.locator("[name=day]:checked").evaluateAll(nodes=>nodes.map(n=>n.value)),
      ["1","2","4","5","6","7"]);
    await check(edit,change);
  };
  const load=async update=>{
    Object.assign(state.plan,update);
    await refresh.press("Enter");
    await main.getByText(new RegExp("Время клуба · Версия "+state.plan.revision+"$")).waitFor();
    await main.locator("[role=status] > div").waitFor();
  };
  await fill(add,draft);
  await add.locator('[name=day][value="3"]').press("Space");
  await open();
  await fill(edit,change);
  await checkDraft();
  await capture("draft");
  state.hold=Promise.withResolvers();
  Object.assign(state.plan,{revision:3,rules:[neighbor,rate],defaults:{...state.plan.defaults,day:130000}});
  try {
    await refresh.press("Enter");
    await status.getByText("Проверяем тарифы…").waitFor();
    assert.ok(await status.evaluate(node=>document.activeElement===node));
    assert.ok(await field(edit,"amount").isDisabled());
    await capture("waiting");
  } finally { state.hold.resolve(); state.hold=null; }
  await main.locator("dl dd").filter({hasText:/1\s?300/}).waitFor();
  await main.getByText(/Версия 3$/).waitFor();
  await capture("refreshed");
  await checkDraft();
  assert.deepEqual(state.reads,[read,read]);
  assert.deepEqual(state.writes,[]);

  state.fail=true;
  await refresh.press("Enter");
  const retry=button("Повторить");
  await retry.waitFor();
  await checkDraft();
  await capture("failed");
  state.fail=false;
  // A new effective date and prices, but still the same rule ID.
  const newer={...rate,band:{...rate.band,from:"2044-02-02",price:170000,coach:40000}};
  Object.assign(state.plan,{revision:4,rules:[neighbor,newer]});
  await retry.press("Enter");
  await row.locator("strong").filter({hasText:/1\s?700\s?₽\/ч/}).waitFor();
  assert.match(await edit.innerText(),/Тариф с 2\s+фев.*2044.*1\s?700\s?₽\/ч.*400\s?₽/);
  await checkDraft();
  assert.ok(await field(edit,"amount").isDisabled());
  assert.equal(await button("Сохранить цену").count(),0);
  assert.match(await status.innerText(),/изменил/);
  await button("К черновику").press("Enter");
  await main.locator("#review-rate:focus").waitFor();
  await capture("conflict");
  await page.keyboard.press("Enter");
  await edit.locator("[name=since]:focus").waitFor();
  await checkDraft();
  assert.ok(await field(edit,"since").evaluate(node=>document.activeElement===node));
  assert.deepEqual(state.reads,[read,read,read,read]);
  assert.deepEqual(state.writes,[]);
  await capture("reviewed");
  const savedBand={...newer.band,from:change.since,price:187654,coach:43210};
  state.accept=true;
  Object.assign(state.plan,{revision:5,rules:[neighbor,{...rate,band:savedBand}]});
  await button("Сохранить цену").press("Enter");
  await status.getByText("Цена изменена · версия 5").waitFor();
  state.accept=false;
  assert.equal(state.writes.length,1);
  const {key,...command}=state.writes[0];
  assert.ok(key);
  assert.deepEqual(command,{action:"reprice",actor:"admin",id:rate.id,run:runA,revision:4,band:savedBand});
  assert.equal(await edit.count(),0);
  await check(add,draft);
  await capture("saved");

  await open();
  await field(edit,"amount").fill("8888");
  const addedBand={...rate.band,court:2,from:draft.from,through:draft.through,days:[1,2,4,5,6,7],
    price:123456,coach:78900};
  const added={id:"20000000-0000-0000-0000-000000000003",band:addedBand};
  state.accept=true;
  Object.assign(state.plan,{revision:6,rules:[...state.plan.rules,added]});
  await button("Добавить тариф").press("Enter");
  await status.getByText("Тариф добавлен · версия 6").waitFor();
  state.accept=false;
  assert.equal(state.writes.length,2);
  const {key:addKey,...addCommand}=state.writes[1];
  assert.ok(addKey && addKey!==key);
  assert.deepEqual(addCommand,{action:"add",actor:"admin",run:runA,revision:5,band:addedBand});
  await check(edit,{since:change.since,amount:"8888",coach:"432.1"});
  await check(add,{court:"0",amount:"1300",coach:"600"});
  await capture("added");

  await load({canEdit:false});
  await main.getByText(/Доступен только просмотр/).waitFor();
  assert.match(await status.innerText(),/Право на изменение тарифов отозвано/);
  assert.equal(await main.locator("form").count(),0);
  assert.equal(await button("Завершить").count(),0);
  await capture("read-only");
  await load({canEdit:true});
  await add.waitFor();
  assert.equal(await edit.count(),0);
  assert.equal(await field(add,"amount").inputValue(),"1300");
  await capture("restored");

  await field(add,"amount").fill("9999");
  await row.getByRole("button",{name:"Завершить",exact:true}).press("Enter");
  await button("Подтвердить завершение").waitFor();
  await load({run:runB,defaults:{day:140000,evening:180000,coach:60000}});
  await main.locator("dl dd").filter({hasText:/1\s?400/}).waitFor();
  assert.equal(await button("Подтвердить завершение").count(),0);
  assert.equal(await field(add,"amount").inputValue(),"1400");
  assert.deepEqual(state.reads,Array(7).fill(read));
  assert.equal(state.writes.length,2);
  await capture("restart");

  // The club clock, not the browser clock, sets the first allowed date. Only
  // a pristine form follows the new defaults without an explicit decision.
  await check(add,{from:"2044-02-01",through:"2044-02-01"});
  await load({today:"2044-02-01",revision:7,defaults:{day:150000,evening:180000,coach:65000}});
  await check(add,{from:"2044-02-02",through:"2044-02-02",amount:"1500",coach:"650"});
  await capture("rollover");
  await field(add,"court").selectOption("3");
  await load({today:"2044-02-02",revision:8,defaults:{day:160000,evening:180000,coach:70000}});
  await check(add,{court:"3",from:"2044-02-02",through:"2044-02-02",amount:"1500",coach:"650"});
  const warning=add.getByText(/Дата начала в черновике/);
  assert.match(await warning.innerText(),/3\s+фев.*2044/);
  assert.equal(await field(add,"from").getAttribute("aria-invalid"),"true");
  await button("Добавить тариф").press("Enter");
  await add.locator("[name=from]:focus").waitFor();
  await capture("old-date");
  await field(add,"from").fill("2044-02-03");
  await check(add,{court:"3",from:"2044-02-03",through:"2044-02-03",amount:"1500",coach:"650"});
  assert.equal(await warning.count(),0);
  assert.equal(await add.evaluate(node=>node.checkValidity()),true);
  assert.deepEqual(state.reads,Array(9).fill(read));
  assert.equal(state.writes.length,2);
  await capture("corrected");
}
