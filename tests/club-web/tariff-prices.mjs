// Synthetic D2 replies for browser-only tests. The stand uses the API directly.
import assert from "node:assert/strict";

export function comparisons(request) {
  assert.equal(request.compare,true);
  assert.ok(!("key" in request));
  assert.notEqual("band" in request,"bands" in request);
  return (request.bands ?? [request.band]).flatMap((b,i)=>
    [[9,17,120000],[17,21,180000]].flatMap(([from,to,court])=>{
      const start=Math.max(from,b.start), end=Math.min(to,b.end);
      return start<end ? [{row:i+1,start,end,current:{court,coach:80000,total:court+80000},
        proposed:{court:b.price,coach:b.coach,total:b.price+b.coach}}] : [];
    }));
}

export const requiredStates=["blocked","unavailable","incomplete","review","wideAmounts","saved"];
const sessions=new WeakMap();
const actor="owner", run="40000000-0000-0000-0000-000000000001";
const name="Александра Константинова-Разумовская";
const today="2027-01-03", date="2027-01-04";
const previous={id:"10000000-0000-0000-0000-000000000001",
  band:{from:date,through:date,court:0,start:9,end:16,days:[1],price:130000,coach:40000}};
const entry={actor,author:name,action:"add",at:today+"T10:00:00+07:00"};

export async function prepare(page) {
  const state={checks:[],writes:[],plan:{actor,run,today,revision:2,last:"2028-01-03",tariffPartition:"a0000000-0000-0000-0000-000000000001",canEdit:true,
    policy:{sameDay:false,adminEdit:false},defaults:{day:120000,evening:180000,coach:80000},
    rules:[previous],history:[{...entry,revision:2,...previous}]}};
  sessions.set(page,state);
  await page.route("**/club/staff/data",route=>route.fulfill({json:{actor,name,view:"a".repeat(32)}}));
  await page.route("**/club/tariffs/data",async route=>{
    const body=route.request().postDataJSON();
    if (body.action==="read") return route.fulfill({json:state.plan});
    if (body.action==="preview") {
      const n=state.checks.push(body);
      const prices=comparisons(body);
      const reply={actor,run,today,revision:2,conflict:null};
      if (n===1) return route.fulfill({json:{...reply,
        conflict:{row:1,date,court:0,start:9,end:16,ruleStart:9,ruleEnd:16}}});
      if (n===2) return route.fulfill({status:503,json:{error:"unavailable"}});
      if (n===3) prices.pop();
      return route.fulfill({json:{...reply,prices}});
    }
    state.writes.push(body);
    const rule={id:"10000000-0000-0000-0000-000000000002",band:body.band};
    state.plan={...state.plan,revision:3,rules:[previous,rule],history:[{...entry,revision:3,...rule},...state.plan.history]};
    return route.fulfill({json:{...state.plan,saved:3}});
  });
}

export async function inspectStates(page,capture) {
  const state=sessions.get(page);
  assert.equal(page.url(),new URL("/club/tariffs",page.url()).href);
  const main=page.locator("main#rates");
  assert.equal(await main.locator("[data-rates-ready]:visible").count(),1);
  const add=main.locator("form").filter({has:page.getByRole("heading",{name:"Новый тариф"})});
  const field=name=>add.locator("[name="+name+"]");
  const button=name=>main.getByRole("button",{name,exact:true});
  const press=name=>button(name).press("Enter");
  const focused=async node=>{
    await node.waitFor();
    await page.waitForFunction(el=>document.activeElement===el,await node.elementHandle());
    await node.scrollIntoViewIfNeeded();
    assert.ok(await node.evaluate(el=>el.getBoundingClientRect().width>0));
  };
  const check="Проверить тариф", save="Сохранить тариф";
  await field("court").selectOption("2");
  await field("end").selectOption("19");
  await field("amount").fill("1400");
  await field("coach").fill("600");
  await press(check);
  await focused(add.getByRole("alert").filter({hasText:/09:00–16:00.*Все корты/}));
  assert.equal(await field("start").getAttribute("aria-invalid"),"true");
  await capture("blocked");
  await press("К интервалу 1");
  await focused(field("start"));
  await field("start").selectOption("16");
  for (const phase of ["unavailable","incomplete"]) {
    await press(check);
    await focused(add.getByRole("alert").filter({hasText:"Не удалось проверить интервалы"}));
    assert.equal(await button(save).count(),0);
    assert.equal(await field("amount").inputValue(),"1400");
    await capture(phase);
    await page.keyboard.press("Tab");
    await focused(button(check));
  }
  await page.keyboard.press("Enter");
  const heading=add.getByRole("heading",{name:"Проверьте тариф",exact:true});
  await focused(heading);
  const parts=add.locator("ol li");
  assert.equal(await parts.count(),2);
  assert.match(await parts.first().innerText(),/16:00–17:00/);
  assert.match(await parts.last().innerText(),/17:00–19:00/);
  const values=async row=>(await row.locator("dd").allTextContents()).map(s=>s.replace(/[^\d,]/g,""));
  assert.deepEqual(await values(parts.first()),["1200","1400","800","600","2000","2000"]);
  assert.deepEqual(await values(parts.last()),["1800","1400","800","600","2600","2000"]);
  await capture("review");
  await page.keyboard.press("Escape");
  await focused(button(check));
  await field("amount").fill("999999,99");
  await field("coach").fill("999999,98");
  await press(check);
  await focused(heading);
  assert.equal((await values(parts.first())).at(-1),"1999999,97");
  assert.equal(state.writes.length,0);
  assert.equal(state.checks.length,5);
  await capture("wideAmounts");
  await press(save);
  await focused(main.getByRole("status").filter({hasText:"Тариф добавлен · версия 3"}));
  assert.equal(state.writes.length,1);
  const {key,...write}=state.writes[0];
  assert.ok(key);
  assert.deepEqual(write,{actor,run,revision:2,action:"add",band:state.checks.at(-1).band});
  assert.equal(write.band.price,99999999);
  assert.equal(write.band.coach,99999998);
  await press("Обновить");
  await focused(main.getByRole("status").filter({hasText:"Тарифы загружены"}));
  assert.equal(await main.locator("section ul li").count(),2);
  assert.equal(state.writes.length,1);
  await capture("saved");
}
