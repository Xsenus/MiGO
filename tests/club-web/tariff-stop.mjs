// Loopback tariff page. The disposable D2 stand repeats the write with real storage.
import assert from "node:assert/strict";
import { paintedFocus } from "./stand/painted-focus.mjs";

export const requiredStates=["quick","date","invalid","unavailable","review","stale","retry","saved","readonly"];
const sessions=new WeakMap();
const actor="owner",run="20000000-0000-0000-0000-000000000033",today="2027-01-03";
const author="Александра Константинова-Разумовская";
const id="10000000-0000-0000-0000-000000000001";
const original={from:"2027-01-04",through:"2027-01-10",court:0,start:15,end:20,days:[1,3,5],price:200000,coach:0};
const record={actor,author,at:today+"T10:00:00+07:00"};
const stopFrom="2027-01-05",effective="2027-01-06";
const retained={...original,through:"2027-01-04"};
const current={court:200000,coach:0,total:200000};
const prices=[
  {row:1,start:15,end:17,current,proposed:{court:120000,coach:80000,total:200000}},
  {row:1,start:17,end:20,current,proposed:{court:180000,coach:80000,total:260000}}
];

export async function prepare(page) {
  const state={checks:[],writes:[],plan:{actor,run,today,revision:2,last:"2028-01-03",tariffPartition:"a0000000-0000-0000-0000-000000000001",canEdit:true,
    policy:{sameDay:false,adminEdit:false},defaults:{day:120000,evening:180000,coach:80000},
    rules:[{id,band:original}],history:[{...record,action:"add",revision:2,id,band:original}]}};
  sessions.set(page,state);
  await page.route("**/club/staff/data",route=>route.fulfill({json:{actor,name:author,view:"a".repeat(32)}}));
  await page.route("**/club/tariffs/data",async route=>{
    const body=route.request().postDataJSON();
    const plan=state.plan;
    if (body.action==="read") return route.fulfill({json:plan});
    if (body.action==="preview") {
      const n=state.checks.push(body);
      if (n===1) return route.fulfill({status:400,json:{error:"invalid"}});
      if (n===2) return route.fulfill({status:503,json:{error:"unavailable"}});
      return route.fulfill({json:{...body,today,effective,retained,prices}});
    }
    const n=state.writes.push(body);
    if (n===1) {
      plan.history.unshift({...record,action:"policy",revision:++plan.revision,sameDay:false,adminEdit:true});
      plan.policy.adminEdit=true;
      return route.fulfill({status:409,json:{error:"stale"}});
    }
    if (n===2) {
      plan.rules=[{id,band:retained}];
      plan.history.unshift({...record,action:"stop",revision:++plan.revision,id,band:original,retainedThrough:retained.through});
      return route.fulfill({status:503,json:{error:"unavailable"}});
    }
    return route.fulfill({json:{...plan,saved:4}});
  });
}

export async function inspectStates(page,capture) {
  const state=sessions.get(page);
  assert.equal(page.url(),new URL("/club/tariffs",page.url()).href);
  const main=page.locator("main#rates");
  assert.equal(await main.locator("[data-rates-ready]:visible").count(),1);
  const button=name=>main.getByRole("button",{name,exact:true});
  const press=name=>button(name).press("Enter");
  const focus=async target=>{
    await target.waitFor();
    await page.waitForFunction(node=>node===document.activeElement,await target.elementHandle());
    await paintedFocus(target);
  };
  const form=main.getByRole("form",{name:"Завершение тарифа"});
  const date=form.locator("[name=stopFrom]");
  const heading=form.getByRole("heading",{name:"Возврат к базовым ценам"});
  const status=main.locator('[role="status"]').first();
  const confirm="Подтвердить завершение",choose="Выбрать дату и проверить цены",check="Проверить цены";
  const draft=main.locator("form [name=amount]");
  await draft.fill("999999,99");
  await press("Завершить");
  await button(confirm).waitFor();
  await capture("quick");
  await press(choose);
  await focus(date);
  assert.equal(await date.inputValue(),original.from);
  assert.equal(await date.getAttribute("max"),original.through);
  assert.equal(await button(confirm).count(),0);
  await page.keyboard.press("Escape");
  await focus(button("Завершить"));
  assert.equal(state.writes.length+state.checks.length,0);
  await press("Завершить");
  await press(choose);
  await focus(date);
  await date.fill(original.through);
  await capture("date");
  await press(check);
  await focus(form.getByRole("alert").filter({hasText:"нет подходящих дней"}));
  await capture("invalid");
  await date.fill(stopFrom);
  await press(check);
  await focus(form.getByRole("alert").filter({hasText:"Не удалось проверить"}));
  await capture("unavailable");
  await press(check);
  await focus(heading);
  const text=(await form.innerText()).replace(/\s+/g," ");
  assert.match(text,/Все корты.*по 4 янв.*6 янв.*15:00–17:00.*17:00–20:00/);
  const amounts=(await form.locator("dd").allInnerTexts()).map(v=>v.replace(/[^0-9]/g,""));
  assert.deepEqual(amounts,["2000","1200","0","800","2000","2000","2000","1800","0","800","2000","2600"]);
  assert.equal(state.writes.length,0);
  await capture("review");
  await page.keyboard.press("Escape");
  await focus(date);
  assert.equal(await date.inputValue(),stopFrom);
  await press(check);
  await focus(heading);
  await press(confirm);
  await focus(status.filter({hasText:"Список изменился"}));
  assert.ok(await button(confirm).isDisabled());
  await capture("stale");
  await press("Обновить тарифы");
  await main.getByText(/Время клуба · Версия 3/).waitFor();
  assert.equal(await form.count(),0);
  await press("Завершить");
  await press(choose);
  await focus(date);
  await date.fill(stopFrom);
  await press(check);
  await focus(heading);
  const request={actor,run,revision:3,id,original,stopFrom,action:"preview"};
  assert.deepEqual(state.checks.at(-1),request);
  await press(confirm);
  await focus(status.filter({hasText:"Ответ не получен"}));
  await capture("retry");
  await press("Повторить");
  await focus(status.filter({hasText:"Завершение тарифа сохранено · версия 4"}));
  assert.equal(state.writes.length,3);
  assert.deepEqual(state.writes[1],state.writes[2]);
  const {key,...write}=state.writes[2];
  assert.ok(key && key!==state.writes[0].key);
  assert.deepEqual(write,{...request,action:"stop"});
  assert.equal(await draft.inputValue(),"999999,99");
  await main.getByText("История изменений",{exact:true}).press("Enter");
  const entry=main.locator("details ol li").first();
  assert.match(await entry.innerText(),/Срок тарифа сокращён по 4 янв[\s\S]*Прежние условия[\s\S]*10 янв/);
  await capture("saved");
  state.plan.canEdit=false;
  await press("Обновить");
  await focus(status.filter({hasText:"Право на изменение тарифов отозвано"}));
  assert.equal(await button("Завершить").count(),0);
  await capture("readonly");
}
