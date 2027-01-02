import assert from "node:assert/strict";
import { paintedFocus } from "./stand/painted-focus.mjs";

export const requiredStates=["lost","peer","readonly","mismatch","confirmed","missing","late","closed"];
const sessions=new WeakMap();
const actor="owner";
const partition="80000000-0000-0000-0000-000000000001";
const peer="80000000-0000-0000-0000-000000000002";
const slot="migo.tariffs.pending.owner."+partition;
const ready="main#rates [data-rates-ready]";

export async function prepare(page) {
  const state={writes:[],checks:[],plan:{actor,tariffPartition:partition,revision:10,canEdit:true,
    run:"90000000-0000-0000-0000-000000000001",today:"2044-02-01",last:"2045-01-31",
    policy:{adminEdit:false,sameDay:false},defaults:{day:120000,evening:180000,coach:80000},rules:[],history:[]}};
  sessions.set(page,state);
  await page.route("**/club/staff/data",route=>route.fulfill({json:{actor,
    name:"Александра Константинова-Разумовская",view:"a".repeat(32)}}));
  await page.route("**/club/tariffs/data",async route=>{
    const incoming=route.request().postDataJSON();
    if (incoming.action==="read") return route.fulfill({json:state.plan});
    if (incoming.action==="lookup") {
      state.checks.push(incoming);
      return route.fulfill({json:{actor,run:state.plan.run,tariffPartition:state.wrong ? peer : partition,
        lookup:incoming.lookup,key:incoming.key,saved:state.saved,revision:state.plan.revision}});
    }
    state.writes.push(incoming);
    return route.fulfill({status:503,json:{error:"unavailable"}});
  });
}

export async function inspectStates(page,capture) {
  assert.equal(page.url(),new URL("/club/tariffs",page.url()).href);
  const state=sessions.get(page);
  const main=page.locator("main#rates");
  const button=name=>main.getByRole("button",{name,exact:true});
  const status=main.getByRole("status");
  const message=async text=>{
    await status.filter({hasText:text}).waitFor();
    await page.waitForFunction(node=>document.activeElement===node,await status.elementHandle());
    await paintedFocus(status);
  };
  const reload=async()=>{ await page.reload(); await page.locator(ready).waitFor(); };
  const pending=()=>page.evaluate(k=>JSON.parse(sessionStorage.getItem(k)),slot);
  const save=async()=>{
    await main.locator("[name=admin]").press("Space");
    await button("Сохранить настройки").press("Enter");
    await message("Ответ не получен");
    const {action,key,revision}=state.writes.at(-1);
    assert.deepEqual(await pending(),{action,key,revision});
    return {action:"lookup",actor,key,revision,lookup:action};
  };
  const query=await save();
  await capture("lost");
  Object.assign(state.plan,{run:"90000000-0000-0000-0000-000000000002",revision:26,tariffPartition:peer});
  await reload();
  assert.equal(state.checks.length,0);
  assert.ok(await pending());
  await capture("peer");
  Object.assign(state.plan,{tariffPartition:partition,canEdit:false});
  await reload();
  await main.getByText(/Доступен только просмотр/).waitFor();
  assert.equal(state.checks.length,0);
  await capture("readonly");
  state.plan.canEdit=true;
  state.saved=11;
  state.wrong=true;
  await reload();
  await message("Не удалось сверить");
  assert.ok(await pending());
  assert.equal(await button("Сохранить настройки").isEnabled(),false);
  await capture("mismatch");
  state.wrong=false;
  await button("Обновить тарифы").press("Enter");
  await message(/сохранено в версии 11.*Текущая версия.*26/);
  assert.equal(await pending(),null);
  assert.deepEqual(state.checks,Array(2).fill({...query,run:state.plan.run}));
  assert.equal(state.writes.length,1);
  await capture("confirmed");
  await reload();
  assert.equal(state.checks.length,2);
  const second=await save();
  state.saved=null;
  await reload();
  await message("В журнале пока нет");
  assert.ok(await pending());
  assert.equal(await button("Сохранить настройки").isEnabled(),false);
  await capture("missing");
  state.saved=27;
  state.plan.revision=27;
  await button("Завершить сверку").press("Enter");
  await message(/сохранено в версии 27/);
  assert.equal(await pending(),null);
  assert.deepEqual(state.checks.slice(-2),Array(2).fill({...second,run:state.plan.run}));
  await capture("late");
  await save();
  state.saved=null;
  await reload();
  await message("В журнале пока нет");
  await button("Завершить сверку").press("Enter");
  await message("Сверка завершена");
  assert.equal(await pending(),null);
  assert.equal(state.writes.length,3);
  assert.equal(state.checks.length,6);
  assert.ok(await button("Сохранить настройки").isEnabled());
  await capture("closed");
}
