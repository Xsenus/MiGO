// Browser-only D2 state transitions. PostgreSQL and retry receipts are also checked in the stand.
import assert from "node:assert/strict";

export const requiredStates=["blocked","unavailable","review","changed","retry","saved"];
const actor="owner", run="40000000-0000-0000-0000-000000000001";
const name="Александра Константинова-Разумовская";
const today="2027-01-03", id="10000000-0000-0000-0000-000000000001";
const initial={from:"2027-01-04",through:"2027-01-12",court:1,start:9,end:16,days:[1,2],price:130000,coach:40000};
const record={actor,author:name,at:today+"T10:00:00+07:00",id};
const sessions=new WeakMap();

function apply(state,band) {
  const {plan}=state;
  const previous=plan.rules[0].band;
  const revision=plan.revision+1;
  const history=[{...record,action:"reprice",revision,previous,band},...plan.history];
  const rules=[{id,band}];
  if (band.from!==previous.from) rules.push({id:"10000000-0000-0000-0000-000000000002",
    band:{...previous,through:"2027-01-04"}});
  state.plan={...plan,rules,history,revision};
}

export async function prepare(page) {
  const state={checks:[],writes:[],plan:{actor,run,today,revision:2,last:"2028-01-03",tariffPartition:"a0000000-0000-0000-0000-000000000001",canEdit:true,
    policy:{sameDay:false,adminEdit:false},defaults:{day:120000,evening:180000,coach:80000},
    rules:[{id,band:initial}],history:[{...record,action:"add",revision:2,band:initial}]}};
  sessions.set(page,state);
  await page.route("**/club/staff/data",route=>route.fulfill({json:{actor,name,view:"a".repeat(32)}}));
  await page.route("**/club/tariffs/data",async route=>{
    const body=route.request().postDataJSON();
    if (body.action==="read") return route.fulfill({json:state.plan});
    if (body.action==="preview") {
      const n=state.checks.push(body);
      const reply={...body,today,retained:{...body.original,through:"2027-01-04"},conflict:null};
      if (n===1) reply.conflict={row:1,date:"2027-01-05",court:2,start:16,end:17,ruleStart:14,ruleEnd:17};
      if (n===2) return route.fulfill({status:503,json:{error:"unavailable"}});
      return route.fulfill({json:reply});
    }
    const n=state.writes.push(body);
    if (n===1) {
      apply(state,{...initial,price:160000,court:3});
      return route.fulfill({status:409,json:{error:"stale"}});
    }
    if (n===2) {
      apply(state,body.band);
      return route.fulfill({status:503,json:{error:"unavailable"}});
    }
    return route.fulfill({json:{...state.plan,saved:4}});
  });
}

export async function inspectStates(page,capture) {
  const state=sessions.get(page);
  assert.equal(page.url(),new URL("/club/tariffs",page.url()).href);
  const main=page.locator("main#rates");
  assert.equal(await main.locator("[data-rates-ready]:visible").count(),1);
  const form=main.getByRole("form",{name:"Изменить условия"});
  const field=name=>form.locator("[name="+name+"]");
  const button=name=>main.getByRole("button",{name,exact:true});
  const press=name=>button(name).press("Enter");
  const focused=async node=>{
    await node.waitFor();
    await page.waitForFunction(el=>document.activeElement===el,await node.elementHandle());
    await node.scrollIntoViewIfNeeded();
  };
  const open="Изменить условия",check="Проверить условия",confirm="Подтвердить изменение";
  await press(open);
  await field("court").press("Escape");
  await focused(button(open));
  await press(open);
  await field("court").selectOption("2");
  await field("from").fill("2027-01-05");
  await field("start").selectOption("16");
  await field("end").selectOption("19");
  await field("amount").fill("999999,99");
  await field("coach").fill("999999,98");
  await field("day").nth(2).press("Space");
  await press(check);
  await focused(form.getByRole("alert").filter({hasText:"16:00–17:00"}));
  assert.equal(await button(confirm).count(),0);
  await capture("blocked");
  await field("start").selectOption("17");
  await press(check);
  await focused(form.getByRole("alert").filter({hasText:"Не удалось проверить"}));
  await capture("unavailable");
  await page.keyboard.press("Tab");
  await focused(button(check));
  await page.keyboard.press("Enter");
  const review=form.getByRole("heading",{name:"Проверьте изменения"});
  await focused(review);
  assert.match(await form.innerText(),/сохранятся по 4 янв/);
  assert.match(await form.innerText(),/Корт 2 · 17:00–19:00/);
  await capture("review");
  await page.keyboard.press("Escape");
  await focused(field("from"));
  assert.equal(await field("amount").inputValue(),"999999,99");
  await press(check);
  await focused(review);
  assert.equal(state.writes.length,0);
  await press(confirm);
  const status=main.locator('[role="status"]').first();
  await focused(status.filter({hasText:"Список изменился"}));
  await press("Обновить тарифы");
  await press("К черновику");
  await focused(button("Продолжить правку"));
  assert.match(await form.innerText(),/Корт 3 · 09:00–16:00/);
  assert.equal(await button(confirm).count(),0);
  await capture("changed");
  await press("Продолжить правку");
  await focused(field("from"));
  assert.equal(await field("court").inputValue(),"2");
  assert.equal(await field("amount").inputValue(),"999999,99");
  await press(check);
  await focused(review);
  const band={...initial,court:2,start:17,end:19,from:"2027-01-05",days:[1,2,3],price:99999999,coach:99999998};
  assert.deepEqual(state.checks.at(-1),{actor,run,revision:3,id,original:state.plan.rules[0].band,band,action:"preview"});
  await press(confirm);
  await focused(status.filter({hasText:"Ответ не получен"}));
  await capture("retry");
  await press("Повторить");
  await focused(status.filter({hasText:"Условия тарифа изменены · версия 4"}));
  assert.equal(state.writes.length,3);
  assert.deepEqual(state.writes[1],state.writes[2]);
  const {key,...write}=state.writes[2];
  assert.ok(key && key!==state.writes[0].key);
  assert.deepEqual(write,{...state.checks.at(-1),action:"reprice"});
  await main.locator("summary").filter({hasText:"История изменений"}).press("Enter");
  const row=main.locator("ol li").first();
  assert.match(await row.innerText(),/Было[\s\S]*Корт 3[\s\S]*Стало[\s\S]*Корт 2/);
  await row.scrollIntoViewIfNeeded();
  await capture("saved");
}
