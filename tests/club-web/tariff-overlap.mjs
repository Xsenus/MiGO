// Isolate read failures and a concurrent edit. The stand repeats the overlap against D2.
import assert from "node:assert/strict";
import { comparisons } from "./tariff-prices.mjs";

export const requiredStates=["conflict","offline","malformed","stale","compare","review","saved"];
const sessions=new WeakMap();
const actor="owner";
const run="30000000-0000-0000-0000-000000000001";
const author="Александра Константинова-Разумовская";
const today="2027-01-03", from="2027-01-04", through="2027-01-08", at=today+"T12:00:00+07:00";
const current={id:"10000000-0000-0000-0000-000000000001",
  band:{from,through,days:[2],court:0,start:18,end:20,price:160000,coach:40000}};
const conflict={row:2,date:"2027-01-05",court:0,start:18,end:19,ruleStart:18,ruleEnd:20};
const scope={from,through,days:[1,2,3,4,5],court:2};
const first={...scope,start:16,end:18,price:123456,coach:0};
const second={...scope,start:18,end:19,price:100000000,coach:65432};
const corrected=[first,{...second,start:20,end:21}];

export async function prepare(page) {
  const state={checks:[],writes:[],plan:{actor,run,today,revision:2,last:"2028-01-03",tariffPartition:"a0000000-0000-0000-0000-000000000001",canEdit:true,
    policy:{sameDay:false,adminEdit:false},defaults:{day:120000,evening:180000,coach:80000},
    rules:[current],history:[{action:"add",actor,author,at,revision:2,...current}]}};
  sessions.set(page,state);
  await page.route("**/club/staff/data",route=>route.fulfill({json:{actor,name:author,view:"a".repeat(32)}}));
  await page.route("**/club/tariffs/data",async route=>{
    const incoming=route.request().postDataJSON();
    if (incoming.action==="read") return route.fulfill({json:state.plan});
    if (incoming.action==="preview") {
      const n=state.checks.push(incoming);
      const reply={actor,run,today,revision:state.plan.revision,conflict:null};
      if (n===1) return route.fulfill({json:{...reply,conflict}});
      if (n===2) return route.fulfill({status:503,json:{error:"unavailable"}});
      if (n===3) return route.fulfill({json:{...reply,conflict:{...conflict,row:13}}});
      if (n===4) {
        state.plan.revision=3;
        state.plan.policy.adminEdit=true;
        state.plan.history.unshift({actor,author,at,revision:3,action:"policy",...state.plan.policy});
        return route.fulfill({status:409,json:{error:"stale"}});
      }
      return route.fulfill({json:{...reply,prices:comparisons(incoming)}});
    }
    state.writes.push(incoming);
    const added=corrected.map((band,i)=>({band,id:"40000000-0000-0000-0000-00000000000"+i}));
    return route.fulfill({json:{...state.plan,revision:4,saved:4,rules:[current,...added],
      history:[{actor,author,at,revision:4,action:"add",added,...added[0]},...state.plan.history]}});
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
  const check="Проверить тарифы", save="Сохранить тарифы";
  await field("court").selectOption("2");
  await field("through").fill(through);
  await field("day",5).press("Space");
  await field("day",6).press("Space");
  await field("start").selectOption("16");
  await field("end").selectOption("18");
  await field("amount").fill("1234,56");
  await field("coach").fill("0");
  await press("Добавить интервал");
  await focus(field("start",1));
  await field("end",1).selectOption("19");
  await field("amount",1).fill("1000000");
  await field("coach",1).fill("654,32");
  await press(check);
  const alert=add.getByRole("alert");
  await focus(alert);
  assert.match(await alert.innerText(),/Интервал 2.*18:00–19:00.*5 янв.*2027.*Все корты.*18:00.*20:00/);
  assert.equal(await field("start").getAttribute("aria-invalid"),null);
  assert.equal(await field("start",1).getAttribute("aria-describedby"),"rate-overlap");
  assert.equal(await button(save).count(),0);
  assert.deepEqual(state.checks,[{actor,run,revision:2,action:"preview",compare:true,bands:[first,second]}]);
  await capture("conflict");
  await press("К интервалу 2");
  await focus(field("start",1));
  await field("start",1).selectOption("20");
  assert.equal(await alert.count(),0);
  for (const phase of ["offline","malformed"]) {
    await press(check);
    await focus(alert.filter({hasText:"Не удалось проверить интервалы"}));
    assert.equal(await button(save).count(),0);
    assert.equal(await button("Повторить").count(),0);
    assert.equal(await field("amount",1).inputValue(),"1000000");
    assert.equal(await field("coach",1).inputValue(),"654,32");
    assert.deepEqual(state.checks.at(-1),{actor,run,revision:2,action:"preview",compare:true,bands:corrected});
    await capture(phase);
    await page.keyboard.press("Tab");
    await focus(button(check));
  }
  await press(check);
  await status("Тарифы изменились");
  assert.equal(await button(save).count(),0);
  await capture("stale");
  await press("Сравнить с текущей версией");
  await focus(add.getByRole("heading",{name:"Сравните тарифы"}));
  assert.match(await add.innerText(),/Сейчас · версия 3/);
  assert.match(await add.innerText(),/Ваш черновик · версия 2/);
  assert.equal(await button(save).count(),0);
  await capture("compare");
  await press("Вернуться к правке");
  await focus(field("start"));
  await press(check);
  await focus(add.getByRole("heading",{name:"Проверьте интервалы"}));
  assert.match(await add.innerText(),/Пересечений нет. Изменения ещё не сохранены/);
  assert.deepEqual(state.checks.at(-1),{actor,run,revision:3,action:"preview",compare:true,bands:corrected});
  assert.equal(state.checks.length,5);
  assert.equal(state.writes.length,0);
  await capture("review");
  await press(save);
  await status("Тарифы добавлены · версия 4");
  assert.equal(state.writes.length,1);
  const {key,...body}=state.writes[0];
  assert.ok(key);
  assert.deepEqual(body,{actor,run,revision:3,action:"add",bands:corrected});
  assert.equal(await main.locator("section ul li").count(),3);
  await capture("saved");
}
