// Loopback only. The stand repeats the grouped selection with a real D2 profile.
import assert from "node:assert/strict";
import { paintedFocus } from "./stand/painted-focus.mjs";

export const requiredStates=["history","date","unavailable","review","changed","retry","saved","readonly"];
const sessions=new WeakMap();
const actor="owner",run="20000000-0000-0000-0000-000000000033",today="2027-01-03";
const author="Александра Константинова-Разумовская";
const id="10000000-0000-0000-0000-000000000001";
const original={from:"2027-01-04",through:"2027-01-12",court:3,start:18,end:20,days:[1,2],price:50000000,coach:49999999};
const previous={...original,court:2,start:17,end:19,days:[1,2,3],price:99999999,coach:0};
const other={id:"10000000-0000-0000-0000-000000000002",band:{...previous,start:19,end:21}};
const stamp={actor,author,at:today+"T10:00:00+07:00"};
const change={...stamp,id,action:"reprice",previous,band:original,revision:3};
const add={...stamp,id:other.id,action:"add",band:other.band,revision:2,added:[other,{id,band:previous}]};

export async function prepare(page) {
  const state={checks:[],writes:[],plan:{actor,run,today,revision:3,last:"2028-01-03",tariffPartition:"a0000000-0000-0000-0000-000000000001",canEdit:true,
    policy:{sameDay:false,adminEdit:false},defaults:{day:120000,evening:180000,coach:80000},
    rules:[other,{id,band:original}],history:[change,add]}};
  sessions.set(page,state);
  await page.route("**/club/staff/data",route=>route.fulfill({json:{actor,name:author,view:"a".repeat(32)}}));
  await page.route("**/club/tariffs/data",async route=>{
    const body=route.request().postDataJSON();
    const plan=state.plan;
    if (body.action==="read") return route.fulfill({json:plan});
    if (body.action==="preview") {
      const n=state.checks.push(body);
      if (n===1) return route.fulfill({status:503,json:{error:"unavailable"}});
      const retained={...body.original,through:"2027-01-04"};
      return route.fulfill({json:{...body,today,retained,conflict:null}});
    }
    const n=state.writes.push(body);
    if (n===1) {
      const band={...original,start:17,price:150000};
      plan.rules=[other,{id,band}];
      plan.history.unshift({...change,revision:++plan.revision,previous:original,band});
      return route.fulfill({status:409,json:{error:"stale"}});
    }
    if (n===2) {
      plan.rules=[other,{id:"split",band:{...body.original,through:"2027-01-04"}},{id,band:body.band}];
      plan.history.unshift({...change,revision:++plan.revision,previous:body.original,band:body.band});
      return route.fulfill({status:503,json:{error:"unavailable"}});
    }
    return route.fulfill({json:{...plan,saved:5}});
  });
}

export async function inspectStates(page,capture) {
  const state=sessions.get(page);
  assert.equal(page.url(),new URL("/club/tariffs",page.url()).href);
  const main=page.locator("main#rates");
  assert.equal(await main.locator("[data-rates-ready]:visible").count(),1);
  const form=main.getByRole("form",{name:"Цены из истории"});
  const date=form.locator("[name=from]");
  const button=name=>main.getByRole("button",{name,exact:true});
  const press=name=>button(name).press("Enter");
  const focus=async target=>{
    await target.waitFor();
    await page.waitForFunction(node=>node===document.activeElement,await target.elementHandle());
    await paintedFocus(target);
  };
  const draft=main.locator("form [name=amount]");
  await draft.fill("9999,99");
  const history=main.locator("details ol");
  await main.getByText("История изменений",{exact:true}).press("Enter");
  const group=history.locator("summary");
  await group.press("Enter");
  const fromGroup="Взять цены из записи № 2, интервал 2";
  const fromChange="Взять прежние цены из записи № 3";
  const confirm="Подтвердить изменение",check="Проверить условия";
  const heading=form.getByRole("heading",{name:"Проверьте изменения"});
  const status=main.locator('[role="status"]').first();
  assert.equal(await history.getByRole("button").count(),2);
  await press(fromGroup);
  await focus(date);
  assert.equal(await date.inputValue(),original.from);
  assert.equal(await form.locator("input").count(),1);
  assert.ok(await button(fromChange).isDisabled());
  await press("К истории");
  await focus(button(fromGroup));
  await capture("history");
  await press(fromChange);
  await focus(date);
  assert.equal(state.checks.length,0);
  await date.fill("2027-01-05");
  await capture("date");
  await press(check);
  await focus(form.getByRole("alert"));
  assert.equal(await button(confirm).count(),0);
  await capture("unavailable");
  await press(check);
  await focus(heading);
  const proposed={...original,price:previous.price,coach:0,from:"2027-01-05"};
  assert.deepEqual(state.checks,[1,2].map(()=>({actor,run,revision:3,id,original,band:proposed,action:"preview"})));
  const text=(await form.innerText()).replace(/\s+/g," ");
  assert.match(text,/Сейчас.*Корт 3 · 18:00–20:00.*по 4 янв.*записи № 3.*Корт 3 · 18:00–20:00/);
  assert.equal(text.match(/С тренером за час · 999 999,99 ₽/g)?.length,2);
  assert.equal(state.writes.length,0);
  await capture("review");
  await page.keyboard.press("Escape");
  await focus(date);
  assert.equal(await date.inputValue(),proposed.from);
  await press(check);
  await focus(heading);
  await press(confirm);
  await focus(status.filter({hasText:"Список изменился"}));
  await press("Обновить тарифы");
  await focus(status.filter({hasText:"Выберите цены в истории заново"}));
  assert.equal(await form.count(),0);
  await capture("changed");
  await press(fromChange);
  await focus(date);
  await date.fill(proposed.from);
  await press(check);
  await focus(heading);
  assert.deepEqual(state.checks.at(-1),{actor,run,revision:4,id,action:"preview",
    original:state.plan.rules[1].band,band:{...proposed,start:17}});
  await press(confirm);
  await focus(status.filter({hasText:"Ответ не получен"}));
  await capture("retry");
  await press("Повторить");
  await focus(status.filter({hasText:"Условия тарифа изменены · версия 5"}));
  assert.equal(state.writes.length,3);
  assert.deepEqual(state.writes[1],state.writes[2]);
  const {key,...write}=state.writes[2];
  assert.ok(key && key!==state.writes[0].key);
  assert.deepEqual(write,{...state.checks.at(-1),action:"reprice"});
  assert.equal(await draft.inputValue(),"9999,99");
  assert.equal(await button(fromChange).count(),0);
  await capture("saved");
  state.plan.canEdit=false;
  await press("Обновить");
  await focus(status.filter({hasText:"Право на изменение тарифов отозвано"}));
  assert.equal(await history.getByRole("button").count(),0);
  await capture("readonly");
}
