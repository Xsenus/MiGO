// Run via the local Playwright + axe scenario runner against /club/coach-pay.
// Read-only synthetic owner, roster and statement responses. No CSV should leave the page.
import assert from "node:assert/strict";

export const requiredStates = ["statement","inconsistent","recovered"];
const sessions = new WeakMap();
const run = "11111111-2222-4333-8444-555555555555";
const from = "2028-02-28", day = "2028-02-29", coachId = 6;
const query = {actor:"owner",action:"statement",run,from,day,coachId};
const name = "Александра Константинова-Разумовская";

function statement(number) {
  const csv = "Дата занятия;Время;Тренер №;Бронь;Корт;Работа тренера (коп.);" +
    "Основание;Последнее действие;Редакция правила;Версия;Начислено (коп.);Изменение (коп.);Итог (коп.)\r\n" +
    [day,"11:00",coachId,number,2,50001,"Занятие","Начисление",2,1,25001,0,25001].join(";")+"\r\n";
  const amounts = {original:25001,delta:0,recorded:25001};
  return {run,report:{from,through:day,coachId,csv,total:{posted:1,voided:0,unposted:0,...amounts},
    rows:[{number,date:day,start:"11:00",court:2,coachId,fee:50001,outcome:"lesson",reason:"lesson",
      ruleRevision:2,sequence:1,...amounts}]}};
}

export async function prepare(page) {
  const state = {reads:[],downloads:0,unexpected:[]};
  sessions.set(page,state);
  page.on("download",()=>state.downloads++);
  await page.route("**/club/staff/data", route => {
    const {action} = route.request().postDataJSON();
    if (action==="current") return route.fulfill({json:{actor:"owner",name:"Тестовый владелец",view:"a".repeat(32)}});
    if (action==="team") return route.fulfill({json:{members:[{person:coachId,name,role:"coach",enabled:true}]}});
    state.unexpected.push(action);
    return route.fulfill({status:403,json:{error:"denied"}});
  });
  await page.route("**/club/coach-pay/data", route => {
    const body = route.request().postDataJSON();
    if (body.action==="read") return route.fulfill({json:{run,coachPayPartition:"11111111-2222-4333-8444-555555555556",day,today:day,revision:0,history:[],effective:[],
      preview:{rows:[],recorded:0,total:0}}});
    if (body.action!=="statement") {
      state.unexpected.push(body.action);
      return route.fulfill({status:403,json:{error:"denied"}});
    }
    state.reads.push(body);
    if (state.reads.length===2) return route.fulfill({status:409,json:{error:"inconsistent"}});
    return route.fulfill({json:statement(state.reads.length===1 ? "MG-0001" : "MG-0002")});
  });
}

export async function inspectStates(page,capture) {
  const state = sessions.get(page);
  assert.equal(new URL(page.url()).pathname,"/club/coach-pay");
  const desk = page.locator("main[data-coach-pay]");
  const button = name => desk.getByRole("button",{name,exact:true});
  const focus = async locator => {
    await locator.waitFor();
    await page.waitForFunction(el=>document.activeElement===el,await locator.elementHandle(),{timeout:4000});
    assert.ok(await locator.evaluate(el=>{
      const rect=el.getBoundingClientRect();
      return rect.bottom>0 && rect.top<innerHeight;
    }));
  };
  await button("Ведомость за период").press("Enter");
  await focus(desk.getByRole("heading",{level:1,name:"Ведомость тренеров"}));
  const first = desk.getByLabel("Начало периода");
  const last = desk.getByLabel("Конец периода");
  const trainer = desk.getByLabel("Выбрать тренера");
  const issue = desk.getByRole("alert"), table = desk.getByRole("table",{name:"Занятия и начисления"});
  const create = button("Сформировать"), csv = button("Скачать CSV");
  const heading = desk.getByRole("heading",{level:2});
  await first.fill(from);
  await trainer.selectOption(String(coachId));
  await create.press("Enter");
  await focus(heading);
  await table.getByText("MG-0001",{exact:true}).waitFor();
  await capture("statement");
  await csv.press("Enter");
  await focus(issue);
  assert.match(await issue.innerText(),/Данные не сходятся/);
  assert.equal(await table.count(),0);
  assert.equal(await csv.count(),0);
  assert.equal(await button("Повторить запрос").count(),0);
  assert.deepEqual(await Promise.all([first.inputValue(),last.inputValue(),trainer.inputValue()]),[from,day,String(coachId)]);
  assert.deepEqual(state.reads,[query,query]);
  await capture("inconsistent");
  await page.keyboard.press("Shift+Tab");
  await focus(create);
  await page.keyboard.press("Enter");
  await focus(heading);
  await table.getByText("MG-0002",{exact:true}).waitFor();
  assert.equal(await desk.getByText("MG-0001",{exact:true}).count(),0);
  assert.equal(await issue.count(),0);
  assert.ok(await csv.isEnabled());
  await capture("recovered");
  assert.deepEqual(state,{reads:[query,query,query],downloads:0,unexpected:[]});
}
