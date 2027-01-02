// Run on the loopback /club/tariffs page. Simulate staff profiles, dashboard options and tariff reads.
import assert from "node:assert/strict";
import { paintedFocus } from "./stand/painted-focus.mjs";

export const requiredStates=["latest","waiting","retry","middle","oldest","stale","refreshed"];
const sessions=new WeakMap();
const run="20000000-0000-0000-0000-000000000033";
const at="2044-02-01T10:00:00+07:00";
const author="Александра Константинова-Разумовская";
const rule={id:"10000000-0000-0000-0000-000000000003",
  band:{court:1,from:"2044-02-03",through:"2044-02-07",days:[1,2,3,4,5,6,7],start:16,end:18,
    price:114444,coach:50000}};
const first={...rule.band,from:"2044-02-02",price:128000};

function entries(through) {
  return Array.from({length:Math.min(12,through-1)},(_,i)=>{
    const revision=through-i;
    const event={revision,actor:"owner",author,at,adminEdit:revision%2===1,sameDay:false};
    if (revision===2) return {...event,action:"add",band:first,id:rule.id};
    if (revision===3) return {...event,actor:"admin",author:"Валентин Сергеевич",action:"reprice",
      band:rule.band,previous:first,id:rule.id};
    return {...event,action:"policy"};
  });
}

export async function prepare(page) {
  const state={revision:27,requests:[],writes:[],fail:"",hold:null,actor:"owner"};
  sessions.set(page,state);
  await page.route("**/club/staff/data",route=>route.fulfill({json:{
    actor:state.actor,name:author,view:(state.actor==="owner" ? "a" : "b").repeat(32)}}));
  await page.route("**/club/staff/history",route=>{
    const body=route.request().postDataJSON();
    if (body.action!=="options" || body.actor!=="admin" || state.actor!=="admin") {
      state.writes.push(body);
      return route.fulfill({status:400,json:{error:"invalid"}});
    }
    return route.fulfill({json:{run,revision:1,personal:false,adminShifts:false,coaches:[]}});
  });
  await page.route("**/club/tariffs/data",async route=>{
    const cmd=route.request().postDataJSON();
    const {actor,action,historyThrough}=cmd;
    const revision=state.revision;
    if (action==="read") return route.fulfill({json:{actor,run,revision,tariffPartition:"a0000000-0000-0000-0000-000000000001",canEdit:actor==="owner",
      policy:{sameDay:false,adminEdit:false},today:"2044-02-01",last:"2045-01-31",
      defaults:{day:120000,evening:180000,coach:50000},rules:[rule],history:entries(revision)}});
    if (action!=="history") {
      state.writes.push(cmd);
      return route.fulfill({status:400,json:{error:"invalid"}});
    }
    state.requests.push(cmd);
    if (state.hold) await state.hold.promise;
    if (state.fail==="network") return route.fulfill({status:503,json:{error:"unavailable"}});
    if (state.fail==="denied") return route.fulfill({status:403,json:{error:"denied"}});
    if (revision!==cmd.revision) return route.fulfill({status:409,json:{error:"stale"}});
    const history=entries(historyThrough);
    if (state.fail==="duplicate") history[1]=history[0];
    if (state.fail==="badTerms") history[1].added=[rule,{id:rule.id,band:{...rule.band,days:null}}];
    return route.fulfill({json:{actor,run,revision,historyThrough,history}});
  });
}

export async function inspectStates(page,capture) {
  assert.equal(page.url(),new URL("/club/tariffs",page.url()).href);
  const state=sessions.get(page);
  const main=page.locator("main#rates");
  const history=main.locator("details").filter({has:page.getByText("История изменений",{exact:true})});
  const summary=history.locator("summary").first();
  const status=history.getByRole("status");
  const button=(name)=>history.getByRole("button",{name,exact:true});
  const draft=main.locator("form").filter({has:page.getByRole("heading",{name:"Новый тариф"})});
  const amount=draft.locator("[name=amount]");
  const labels=history.locator("ol > li > b");
  const focused=async target=>{
    assert.ok(await target.evaluate(node=>node===document.activeElement && node.getBoundingClientRect().top>=0 &&
      node.getBoundingClientRect().bottom<=window.innerHeight),"focus must be visible");
  };
  async function check(through) {
    await labels.first().filter({hasText:"№ "+through+" ·"}).waitFor();
    assert.deepEqual((await labels.allTextContents()).map(t=>Number(t.match(/^№ (\d+)/)[1])),
      entries(through).map(row=>row.revision));
    assert.equal(await amount.inputValue(),"1834,56");
    assert.equal(state.writes.length,0);
    assert.ok(await page.evaluate(()=>document.documentElement.scrollWidth<=innerWidth),"page overflow");
  }

  await amount.fill("1834,56");
  await summary.press("Enter");
  await check(27);
  assert.equal(await button("Новее").first().isDisabled(),true);
  await capture("latest");
  state.fail="network";
  const hold=state.hold=Promise.withResolvers();
  await button("Ранее").last().press("Space");
  try {
    await status.filter({hasText:"Загружаем историю"}).waitFor();
    await focused(status);
    await status.press("Enter");
    await check(27);
    await capture("waiting");
  } finally { hold.resolve(); state.hold=null; }
  const retry=button("Повторить загрузку");
  await retry.waitFor();
  await focused(status);
  await check(27);
  await capture("retry");
  assert.deepEqual(state.requests,[{action:"history",actor:"owner",run,revision:27,historyThrough:15}]);

  state.fail="";
  await page.keyboard.press("Tab");
  await focused(retry);
  await page.keyboard.press("Enter");
  await check(15);
  await focused(status);
  await capture("middle");
  state.fail="duplicate";
  await button("Ранее").first().press("Enter");
  await retry.waitFor();
  await check(15);
  state.fail="badTerms";
  await retry.press("Enter");
  await retry.waitFor();
  await check(15);
  state.fail="";
  await retry.press("Enter");
  await check(3);
  assert.equal(await button("Ранее").isDisabled(),true);
  assert.match((await history.locator("li").first().innerText()).replace(/\s+/g," "),/Было 1 280 ₽.*1 144,44 ₽/);
  await focused(status);
  await capture("oldest");
  await button("Новее").press("Enter");
  await check(15);
  state.revision=28;
  await button("Новее").first().press("Enter");
  const refresh=main.getByRole("button",{name:"Обновить тарифы",exact:true});
  // The notice receives focus on the next animation frame. A visible button
  // alone is too early to send Enter when the scenario runs without screenshots.
  const notice=main.locator('[role="status"]:focus').filter({hasText:"Обновить тарифы"});
  async function refreshFromNotice() {
    await page.keyboard.press("Tab");
    await focused(refresh);
    await page.keyboard.press("Enter");
  }
  await notice.waitFor();
  await check(15);
  await capture("stale");
  await refreshFromNotice();
  await check(28);
  assert.deepEqual(state.requests.map(q=>q.historyThrough),[15,15,3,3,3,15,27]);
  await capture("refreshed");

  state.fail="denied";
  await button("Ранее").first().press("Enter");
  await notice.filter({hasText:"Доступ изменился"}).waitFor();
  assert.equal(await labels.count(),0);
  assert.equal(await draft.count(),0);
  state.fail="";
  await refreshFromNotice();
  await amount.waitFor();
  assert.notEqual(await amount.inputValue(),"1834,56");
  assert.equal(state.writes.length,0);

  if (page.viewportSize()?.width!==320) return;
  await page.evaluate(()=>{ document.documentElement.style.fontSize="150%"; });
  await amount.fill("1834,56");
  await summary.press("Enter");
  await check(28);
  await paintedFocus(summary);
  async function tabTo(target) {
    await page.keyboard.press("Tab");
    await paintedFocus(target);
  }
  await tabTo(button("Ранее").first());
  state.fail="network";
  await page.keyboard.press("Enter");
  await retry.waitFor();
  await check(28);
  await paintedFocus(status);
  await tabTo(retry);
  state.fail="";
  await page.keyboard.press("Enter");
  await check(16);
  await paintedFocus(status);
  await tabTo(button("Новее").first());
  await tabTo(button("Ранее").first());

  // A different confirmed staff view replaces the page. No previous draft or range survives.
  const options=page.waitForResponse("**/club/staff/history");
  state.actor="admin";
  await page.evaluate(()=>document.dispatchEvent(new Event("visibilitychange")));
  await page.waitForURL(new URL("/club/staff",page.url()).href);
  assert.equal((await options).status(),200);
  await page.evaluate(async()=>{ await document.fonts.ready; });
  await page.getByRole("link",{name:"Тарифы кортов",exact:true}).press("Enter");
  await main.locator("[data-rates-ready]").waitFor();
  await summary.press("Enter");
  await status.filter({hasText:"Записи 1–12 из 27"}).waitFor();
  assert.equal(await draft.count(),0);
  await button("Ранее").first().press("Enter");
  await status.filter({hasText:"Записи 13–24 из 27"}).waitFor();
  assert.equal(state.requests.at(-1).actor,"admin");
  assert.equal(state.writes.length,0);
}
