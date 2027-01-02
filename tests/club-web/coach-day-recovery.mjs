// Intercept all owner and staff calls on /club/coach-pay. A simulated lost
// response never reaches a server. No real session, writes or downloads.
import assert from "node:assert/strict";

export const requiredStates = ["inconsistent","loading","alternate","retried","first-failure","lost-reply","uncertain","upgrade_required","denied"];
const cases = new WeakMap();
const http = {denied:403,invalid:400,limit:413,offline:503,inconsistent:409,upgrade_required:409};
const today = "2028-02-28", failed = "2028-02-29", alternate = "2028-03-01";
const run = "11111111-2222-4333-8444-555555555555";
const trainer = {person:6,role:"coach",name:"Александра Константинова-Разумовская",enabled:true};

function snapshot(day) {
  const number = day===today ? "MG-0001" : day===failed ? "MG-0002" : "MG-0003";
  const amount = day===today ? 25001 : day===failed ? 36000 : 12345;
  const terms = {lesson:{kind:"fixed",value:amount},trigger:"paid_attended",noShow:null,cancellation:null};
  const policy = {revision:1,coachId:6,terms,from:today};
  const row = {number,id:"dddddddd-2222-4333-8444-555555555555",coachId:6,version:3,status:"attended",
    payment:"paid",start:"11:00",court:1,quoteVersion:1,tariffRevision:1,canRecord:false,noShowAmount:null,
    estimate:{ruleRevision:1,fee:50001,reason:"lesson",amount},
    posted:{sequence:1,ruleRevision:1,amount,reason:"lesson",outcome:"lesson"}};
  return {run,coachPayPartition:"11111111-2222-4333-8444-555555555556",today,day,revision:1,effective:[policy],
    history:[{...policy,author:"Владелец",at:today+"T09:00:00+07:00"}],
    preview:{rows:[row],total:amount,recorded:amount}};
}

export async function prepare(page) {
  const state = {reads:[],stops:[],unexpected:[],error:null,gate:null};
  cases.set(page,state);
  await page.route("**/club/staff/data", route => {
    const {action} = route.request().postDataJSON();
    if (action==="current") return route.fulfill({json:{actor:"owner",name:"Тестовый владелец",view:"a".repeat(32)}});
    if (action==="team") return route.fulfill({json:{members:[trainer]}});
    state.unexpected.push(action);
    return route.fulfill({status:403,json:{error:"denied"}});
  });
  await page.route("**/club/coach-pay/data",async route => {
    const body = route.request().postDataJSON();
    if (body.action==="stop" && body.actor==="owner") {
      state.stops.push([body.coachId,body.from]);
      state.key=body.key;
      return route.fulfill({status:503,json:{}});
    }
    if (body.action==="lookup" && body.key===state.key && body.lookup==="stop" && body.revision===1) {
      return route.fulfill({json:{run,coachPayPartition:snapshot(today).coachPayPartition,
        key:state.key,lookup:"stop",saved:null}});
    }
    if (body.action!=="read" || body.actor!=="owner") {
      state.unexpected.push(body.action);
      return route.fulfill({status:403,json:{error:"denied"}});
    }
    state.reads.push(body.day ?? null);
    const error = state.error;
    if (state.gate) await state.gate.promise;
    if (error) return route.fulfill({status:http[error],json:{error}});
    return route.fulfill({json:snapshot(body.day ?? today)});
  });
}

export async function inspectStates(page,capture) {
  assert.equal(new URL(page.url()).pathname,"/club/coach-pay");
  const state = cases.get(page);
  const desk = page.locator("main[data-coach-pay]");
  const date = desk.getByLabel("День занятий");
  const button = name => desk.getByRole("button",{name,exact:true});
  const issue = desk.getByRole("alert");
  const status = desk.getByRole("status");
  const focus = async locator => {
    await locator.waitFor();
    await page.waitForFunction(el=>document.activeElement===el,await locator.elementHandle(),{timeout:4000});
    const visible = await locator.evaluate(el=>{
      const rect=el.getBoundingClientRect();
      return rect.bottom>0 && rect.top<innerHeight;
    });
    assert.ok(visible,"Focused control off screen: "+locator);
  };
  const hidden = async () => {
    assert.equal(await desk.locator("#lessons, #rules, article, dl").count(),0);
    assert.equal(await button("Ведомость за период").count(),0);
    assert.equal(await button("Добавить правило").count(),0);
  };
  await desk.getByText(/MG-0001/).waitFor();
  await date.fill(failed);
  state.error="inconsistent";
  await button("Показать").press("Enter");
  await focus(issue);
  assert.equal(await issue.locator("time").getAttribute("datetime"),failed);
  await hidden();
  await capture("inconsistent",{ready:"main[data-coach-pay] [role=alert]"});
  const other = desk.getByLabel("Другой день занятий");
  const show = button("Показать");
  const retry = button("Повторить загрузку");
  assert.match(await issue.innerText(),/правило начисления/);
  assert.equal(await other.inputValue(),failed);
  assert.ok(await show.isDisabled());
  await page.keyboard.press("Tab");
  await focus(retry);
  await page.keyboard.press("Tab");
  await focus(other);
  assert.equal(await other.getAttribute("aria-describedby"),"day-range");
  const range = desk.locator("#day-range");
  assert.match(await range.innerText(),/28 февраля 2027.*27 февраля 2029/);
  for (const boundary of ["2027-02-28","2029-02-27"]) {
    await other.fill(boundary);
    assert.ok(await show.isEnabled());
  }
  for (const outside of ["2027-02-27","2029-02-28"]) {
    await other.fill(outside);
    assert.ok(await show.isDisabled());
    assert.equal(await other.getAttribute("aria-invalid"),"true");
  }
  await other.fill("");
  assert.ok(await show.isDisabled());
  await other.fill(alternate);
  assert.equal(await other.getAttribute("aria-invalid"),null);
  assert.ok(await show.isEnabled());
  assert.equal(await issue.locator("time").getAttribute("datetime"),failed);
  // Editing the draft and pressing Retry must still re-read the failed day.
  state.error="offline";
  await retry.press("Enter");
  await issue.getByText(/Не удалось получить данные/).waitFor();
  await focus(issue);
  assert.match(await issue.innerText(),/Не удалось получить данные/);
  assert.equal(await other.inputValue(),failed);
  assert.deepEqual(state.reads,[null,failed,failed]);
  await hidden();
  await other.fill(alternate);
  state.error=null;
  state.gate=Promise.withResolvers();
  try {
    await show.press("Enter");
    await focus(status);
    await page.keyboard.press("Enter");
    assert.equal(await status.locator("time").getAttribute("datetime"),alternate);
    await hidden();
    assert.equal(await retry.count(),0);
    await capture("loading",{ready:"main[data-coach-pay] [role=status]"});
  } finally { state.gate.resolve(); state.gate=null; }
  await desk.getByText(/MG-0003/).waitFor();
  await focus(status);
  assert.equal(await date.inputValue(),alternate);
  assert.doesNotMatch(await status.innerText(),/\.\./);
  assert.equal(await issue.count(),0);
  assert.equal(await desk.getByText(/MG-0001|MG-0002/).count(),0);
  await capture("alternate");
  // Move again from a populated day. Old totals must disappear while waiting.
  await date.fill(failed);
  state.error="inconsistent";
  state.gate=Promise.withResolvers();
  try {
    await show.press("Enter");
    await focus(status);
    await hidden();
    assert.equal(await status.locator("time").getAttribute("datetime"),failed);
  } finally { state.gate.resolve(); state.gate=null; }
  await focus(issue);
  await hidden();
  state.error=null;
  await page.keyboard.press("Tab");
  await focus(retry);
  await page.keyboard.press("Enter");
  await desk.getByText(/MG-0002/).waitFor();
  await focus(status);
  assert.equal(await date.inputValue(),failed);
  assert.equal(await desk.getByText(/MG-0001|MG-0003/).count(),0);
  assert.equal(await issue.count(),0);
  assert.ok(await button("Ведомость за период").isEnabled());
  await capture("retried");

  // If the server's default date fails on entry there is no calendar anchor yet.
  state.error="limit";
  await page.reload();
  await focus(issue);
  assert.match(await issue.innerText(),/Слишком много/);
  assert.equal(await other.inputValue(),"");
  assert.ok(await show.isDisabled());
  await hidden();
  await capture("first-failure",{ready:"main[data-coach-pay] [role=alert]"});
  assert.match(await range.innerText(),/365/);
  await other.fill("2030-01-01");
  state.error="invalid";
  await show.press("Enter");
  await issue.getByText(/Дата вне доступного периода/).waitFor();
  await focus(issue);
  assert.equal(await issue.locator("time").getAttribute("datetime"),"2030-01-01");
  await hidden();
  await other.fill(today);
  state.error=null;
  await show.press("Enter");
  await desk.getByText(/MG-0001/).waitFor();
  assert.equal(await date.inputValue(),today);

  // An unknown write result still pins the original rule's date, even if
  // the first attempt to check it also fails. Never repeat the command.
  await desk.getByRole("button",{name:/^Изменить правило/}).press("Enter");
  const dialog = desk.getByRole("dialog");
  await dialog.locator("input[name=from]").fill(alternate);
  await button("Остановить правило").press("Enter");
  await focus(dialog.getByRole("heading",{name:"Проверьте данные"}));
  await button("Остановить правило").press("Enter");
  await focus(dialog.getByRole("alert"));
  await page.keyboard.press("Escape");
  await dialog.waitFor({state:"hidden"});
  await focus(issue);
  assert.doesNotMatch(await issue.innerText(),/\.\./);
  for (const locator of [issue,retry]) {
    assert.ok(await locator.evaluate(el=>{
      const {top,bottom}=el.getBoundingClientRect();
      return top>=0 && bottom<=innerHeight;
    }),"Incomplete notice after Escape: "+locator);
  }
  await capture("lost-reply",{ready:"main[data-coach-pay] [role=alert]"});
  assert.ok(await date.isDisabled());
  state.error="inconsistent";
  await retry.press("Enter");
  await issue.locator("time").waitFor();
  await focus(issue);
  assert.equal(await issue.locator("time").getAttribute("datetime"),alternate);
  assert.equal(await other.count(),0);
  assert.match(await issue.innerText(),/Остановить правило/);
  await hidden();
  await capture("uncertain",{ready:"main[data-coach-pay] [role=alert]"});
  state.error=null;
  await retry.press("Enter");
  await desk.getByText(/MG-0003/).waitFor();
  await focus(issue);
  assert.ok(await date.isDisabled());
  await button("Завершить сверку").press("Enter");
  await status.filter({hasText:"Запись не найдена"}).waitFor();
  await focus(status);
  assert.equal(await date.inputValue(),alternate);
  assert.ok(await date.isEnabled());

  for (const error of ["upgrade_required","denied"]) {
    if (error==="denied") {
      state.error=null;
      await page.reload();
      await desk.getByText(/MG-0001/).waitFor();
    }
    state.error=error;
    await button("Обновить").press("Enter");
    await focus(issue);
    await hidden();
    assert.equal(await other.count(),0);
    assert.equal(await retry.count(),0);
    assert.match(await issue.innerText(),error==="denied" ? /Доступ изменился/ : /нужно обновление/);
    await capture(error,{ready:"main[data-coach-pay] [role=alert]"});
  }
  assert.deepEqual(state.reads,[null,failed,failed,alternate,failed,failed,null,"2030-01-01",today,alternate,alternate,alternate,alternate,null,today]);
  assert.deepEqual(state.stops,[[6,alternate]]);
  assert.deepEqual(state.unexpected,[]);
}
