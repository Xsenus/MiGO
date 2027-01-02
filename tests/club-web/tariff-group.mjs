// Isolated browser exercise. The D2 stand repeats the publication against the real club.
import assert from "node:assert/strict";
import { comparisons } from "./tariff-prices.mjs";

export const requiredStates = ["intervals","overlap","review","stale","compare","renewed","retry","saved"];
const sessions = new WeakMap();
const actor = "owner";
const run = "10000000-0000-0000-0000-000000000001";
const date = "2044-02-01";
const scope = {court:2,from:date,through:date,days:[1,2,3,4,5,6,7]};
const bands = [{...scope,start:9,end:17,price:123456,coach:0},
  {...scope,start:17,end:21,price:100000000,coach:65432}];
const author = "Александра Константинова-Разумовская";
const at = date+"T09:30:00+07:00";

export async function prepare(page) {
  const state = {writes:[],reads:0,plan:{actor,run,revision:1,tariffPartition:"a0000000-0000-0000-0000-000000000001",canEdit:true,today:"2044-01-31",last:"2045-01-30",
    policy:{sameDay:false,adminEdit:false},defaults:{day:120000,evening:180000,coach:80000},rules:[],history:[]}};
  sessions.set(page,state);
  await page.route("**/club/staff/data",route=>route.fulfill({json:{actor,name:author,view:"a".repeat(32)}}));
  await page.route("**/club/tariffs/data",async route=>{
    const incoming = route.request().postDataJSON();
    if (incoming.action==="read") {
      state.reads++;
      return route.fulfill({json:state.plan});
    }
    if (incoming.action==="preview") return route.fulfill({
      json:{run,actor,revision:state.plan.revision,today:state.plan.today,conflict:null,prices:comparisons(incoming)}
    });
    state.writes.push(incoming);
    if (state.writes.length===1) {
      state.plan.revision=2;
      state.plan.policy.adminEdit=true;
      state.plan.history=[{actor,at,author,action:"policy",revision:2,...state.plan.policy}];
      return route.fulfill({status:409,json:{error:"stale"}});
    }
    if (state.writes.length===2) {
      const added=bands.map((band,i)=>({band,id:"20000000-0000-0000-0000-00000000000"+i}));
      state.plan.rules=added;
      state.plan.revision=3;
      state.plan.history.unshift({actor,at,author,action:"add",revision:3,added,...added[0]});
      return route.fulfill({status:503,json:{error:"unavailable"}});
    }
    return route.fulfill({json:{...state.plan,saved:3}});
  });
}

export async function inspectStates(page,capture) {
  assert.equal(page.url(),new URL("/club/tariffs",page.url()).href);
  const state=sessions.get(page);
  const main=page.locator("main#rates");
  assert.equal(await main.locator("[data-rates-ready]:visible").count(),1);
  const add=main.locator("form").filter({has:page.getByRole("heading",{name:"Новый тариф"})});
  const field=(name,i=0)=>add.locator("[name="+name+"]").nth(i);
  const button=name=>main.getByRole("button",{name,exact:true});
  const press=name=>button(name).press("Enter");
  const focus=async locator=>{
    await locator.waitFor();
    await page.waitForFunction(node=>document.activeElement===node,await locator.elementHandle());
  };
  const status=text=>focus(main.getByRole("status").filter({hasText:text}));
  const preview=()=>focus(add.getByRole("heading",{name:"Проверьте интервалы"}));
  const check="Проверить тарифы", save="Сохранить тарифы";
  await field("court").selectOption("2");
  await field("amount").fill("1234,56");
  await field("coach").fill("0");
  await press("Добавить интервал");
  await focus(field("start",1));
  assert.equal(await field("start",1).inputValue(),"17");
  assert.equal(await field("amount",1).inputValue(),"1800");
  await field("amount",1).fill("1000000");
  await field("coach",1).fill("654,32");
  await field("end",1).selectOption("19");
  await press("Добавить интервал");
  await focus(field("start",2));
  await press("Убрать интервал 3");
  await focus(field("start",1));
  await field("end",1).selectOption("21");
  await capture("intervals");
  await field("start",1).selectOption("16");
  await press(check);
  const warning=main.getByRole("alert").filter({hasText:/Интервал 2 .*16:00–21:00.*интервалом 1 .*09:00–17:00/});
  await focus(warning);
  assert.equal(await field("start",1).getAttribute("aria-invalid"),"true");
  await capture("overlap");
  await press("К интервалу 2");
  await focus(field("start",1));
  await field("start",1).selectOption("17");
  await press(check);
  await preview();
  assert.match(await add.innerText(),/1\s?000\s?000\s?₽/);
  assert.match(await add.innerText(),/654,32/);
  await capture("review");
  await page.keyboard.press("Escape");
  await focus(button(check));
  assert.equal(await field("amount",1).inputValue(),"1000000");
  await press(check);
  await preview();
  assert.equal(state.writes.length,0);
  await press(save);
  await status("Тарифы изменились");
  assert.ok(await button(save).isDisabled());
  await capture("stale");
  await press("Сравнить с текущей версией");
  await focus(add.getByRole("heading",{name:"Сравните тарифы"}));
  assert.match(await add.innerText(),/Сейчас · версия 2/);
  assert.match(await add.innerText(),/Ваш черновик · версия 1/);
  assert.equal(await button(save).count(),0);
  await capture("compare");
  await press("Вернуться к правке");
  await focus(field("start"));
  assert.equal(await field("amount").inputValue(),"1234,56");
  assert.equal(await field("coach",1).inputValue(),"654,32");
  await press(check);
  await preview();
  assert.equal(state.writes.length,1);
  await capture("renewed");
  await press(save);
  await status("Ответ не получен");
  assert.ok(await button(save).isDisabled());
  await capture("retry");
  await press("Повторить");
  await status("Тарифы добавлены · версия 3");
  assert.equal(state.reads,2);
  assert.equal(state.writes.length,3);
  assert.deepEqual(state.writes[2],state.writes[1]);
  assert.notEqual(state.writes[0].key,state.writes[1].key);
  for (const [i,{key,...cmd}] of state.writes.slice(0,2).entries()) {
    assert.ok(key);
    assert.deepEqual(cmd,{actor,run,revision:i+1,action:"add",bands});
  }
  assert.equal(await field("amount").inputValue(),"1200");
  await main.getByText("История изменений",{exact:true}).press("Enter");
  const entry=main.locator("details li").first();
  const snapshot=entry.locator("summary");
  assert.equal(await snapshot.innerText(),"Версия 3 · 2 интервала");
  await snapshot.press("Enter");
  await focus(snapshot);
  assert.match(await entry.innerText(),/Условия на момент сохранения/);
  assert.match(await entry.innerText(),/09:00–17:00/);
  assert.match(await entry.innerText(),/17:00–21:00/);
  assert.equal(await main.locator("section ul li").count(),2);
  await capture("saved");
}
