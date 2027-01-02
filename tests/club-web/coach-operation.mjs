// Synthetic owner replies only. A reload must issue reads, never a new coach command.
import assert from "node:assert/strict";

export const requiredStates=["review","storage","lost","missing","late","rule","peer","mismatch","unavailable","recovered"];
const cases=new WeakMap();
const id=n=>"51000000-0000-0000-0000-"+String(n).padStart(12,"0");
const today="2028-02-29", partition=id(2);
const trainer={person:6,role:"coach",name:"Александра Константинова-Разумовская",enabled:true};
const terms={lesson:{kind:"fixed",value:25001},trigger:"paid_attended",noShow:null,cancellation:null};
function snapshot(state) {
  const stopped=state.mode==="recovered", posted=state.posted;
  const revision=stopped?2:1;
  const policy={revision:1,coachId:6,terms,from:today,author:"Владелец",at:today+"T09:00:00+07:00"};
  const latest={...policy,revision:2,terms:null};
  const row={number:"MG-0001",id:id(5),coachId:6,version:3,status:"attended",payment:"paid",start:"11:00",
    court:1,quoteVersion:1,tariffRevision:1,canRecord:!posted,noShowAmount:null,
    estimate:{ruleRevision:1,fee:50001,reason:"lesson",amount:25001},
    posted:posted?{sequence:1,ruleRevision:1,amount:25001,reason:"lesson",outcome:"lesson"}:null};
  return {run:state.run,coachPayPartition:state.slot,today,day:today,revision,effective:[stopped?latest:policy],
    history:stopped?[latest,policy]:[policy],preview:{rows:[row],total:25001,recorded:posted?25001:0}};
}

export async function prepare(page) {
  const state={run:id(1),slot:partition,writes:[],reads:[],mode:"missing",errors:[],posted:false};
  cases.set(page,state);
  await page.route("**/club/staff/data",route=>{
    const {action}=route.request().postDataJSON();
    if (action==="current") return route.fulfill({json:{actor:"owner",name:"Тестовый владелец",
      view:(state.slot===partition?"a":"b").repeat(32)}});
    if (action==="team") return route.fulfill({json:{members:[trainer]}});
    state.errors.push(action);
    return route.fulfill({status:403,json:{error:"denied"}});
  });
  await page.route("**/club/coach-pay/data",route=>{
    const body=route.request().postDataJSON();
    if (body.actor!=="owner") state.errors.push("actor");
    if (body.action==="read") return route.fulfill({json:snapshot(state)});
    if (body.action==="record" || body.action==="stop") {
      state.writes.push(body);
      return route.fulfill({status:503,json:{}});
    }
    if (body.action!=="lookup" || state.slot!==partition) state.errors.push(body.action);
    state.reads.push(body);
    if (state.mode==="late") state.posted=true;
    if (state.mode==="unavailable") return route.fulfill({status:503,json:{}});
    const saved=state.mode==="missing"?null:body.lookup==="stop"?2:1;
    return route.fulfill({json:{run:state.run,key:body.key,lookup:body.lookup,saved,
      coachPayPartition:state.mode==="mismatch"?id(7):partition}});
  });
}

export async function inspectStates(page,capture) {
  const state=cases.get(page);
  const root=page.locator("main[data-coach-pay]");
  const button=name=>root.getByRole("button",{name,exact:typeof name==="string"});
  const press=name=>button(name).press("Enter");
  const alert=root.getByRole("alert"),status=root.getByRole("status");
  const dialog=root.getByRole("dialog");
  const focus=async (target,pattern)=>{
    await target.filter({hasText:pattern}).waitFor();
    await page.waitForFunction(el=>el===document.activeElement,await target.elementHandle(),{timeout:4000});
    assert.ok(await target.evaluate(el=>{
      const r=el.getBoundingClientRect(),s=getComputedStyle(el);
      return r.top<innerHeight && r.bottom>0 && parseFloat(s.outlineWidth)>0;
    }),"Notice or control must have a visible focus outline");
  };
  const slot="migo.coach-pay.pending."+partition;
  const stored=()=>page.evaluate(k=>sessionStorage.getItem(k),slot);
  assert.equal(new URL(page.url()).pathname,"/club/coach-pay");
  await press("Расчёт MG-0001");
  await press(/^Начислить /);
  await dialog.getByText("Проверьте данные").waitFor();
  await capture("review");
  await page.evaluate(k=>{
    const save=Storage.prototype.setItem;
    Storage.prototype.setItem=function(name,value){
      if (name!==k) return save.call(this,name,value);
      Storage.prototype.setItem=save;
    };
  },slot);
  await press("Подтвердить начисление");
  await focus(alert,/не отправлен/);
  assert.equal(state.writes.length,0);
  await capture("storage");
  await press("Подтвердить начисление");
  await focus(alert,/Ответ не получен/);
  const base={lookup:"record",key:state.writes[0].key,sequence:0};
  assert.equal(await stored(),JSON.stringify(base));
  await capture("lost");
  await page.keyboard.press("Tab");
  await focus(button("Проверить запись"),/Проверить/);
  await page.keyboard.press("Enter");
  await dialog.waitFor({state:"hidden"});
  await focus(alert,/пока нет записи/);
  assert.ok(await button("Добавить правило").isDisabled());
  assert.equal(await stored(),JSON.stringify(base));
  await capture("missing");
  state.mode="late";
  await press("Завершить сверку");
  await focus(status,/Начисление сохранено/);
  assert.deepEqual((await root.locator("dl dd").allTextContents()).map(s=>s.replace(/\s/g,"")),["250,01₽","250,01₽"]);
  assert.equal(await stored(),null);
  const query={actor:"owner",action:"lookup",run:state.run,...base};
  assert.deepEqual(state.reads,[query,query]);
  assert.equal(state.writes.length,1);
  await capture("late");

  await press(/^Изменить правило/);
  await press("Остановить правило");
  await dialog.getByText("Проверьте данные").waitFor();
  await press("Остановить правило");
  await focus(alert,/Ответ не получен/);
  const rule={lookup:"stop",key:state.writes[1].key,revision:1};
  assert.equal(await stored(),JSON.stringify(rule));
  await capture("rule");
  state.slot=id(7);
  state.run=id(6);
  await page.reload();
  await root.locator("#rules").waitFor();
  assert.equal(state.reads.length,2);
  assert.equal(await stored(),JSON.stringify(rule));
  await capture("peer");
  state.slot=partition;
  state.mode="mismatch";
  await page.reload();
  await focus(alert,/Не удалось проверить/);
  assert.equal(await root.getByLabel("Другой день занятий").count(),0);
  assert.equal(await stored(),JSON.stringify(rule));
  await capture("mismatch",{ready:"main[data-coach-pay] [role=alert]"});
  state.mode="unavailable";
  await press("Повторить загрузку");
  await page.waitForFunction(()=>document.querySelector("main [role=alert]")!==null);
  await focus(alert,/Не удалось проверить/);
  assert.equal(await stored(),JSON.stringify(rule));
  await capture("unavailable",{ready:"main[data-coach-pay] [role=alert]"});
  state.mode="recovered";
  await press("Повторить загрузку");
  await focus(status,/Правило остановлено. Редакция правила 2/);
  assert.equal(await stored(),null);
  assert.equal(state.writes.length,2);
  const stop={actor:"owner",action:"lookup",run:state.run,...rule};
  assert.deepEqual(state.reads,[query,query,stop,stop,stop]);
  assert.deepEqual(state.errors,[]);
  await capture("recovered");
}
