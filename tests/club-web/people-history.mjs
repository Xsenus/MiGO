// Synthetic directory in the real staff shell, exercised by the local Playwright + axe runner.
import assert from "node:assert/strict";
export const requiredStates = ["card","earlier","last","access","newer","unrelated","retry","other","stale","refreshed","denied"];
const sessions = new WeakMap();
const actor = "admin", view = "a".repeat(32), run = "e86c55d3-8328-432e-9f4e-1dfd5d2181e4";
const visit = (number,hour="03") => ({number, court:2, starts:"2044-01-15T"+hour+":00:00+00:00",
  status:"cancelled", game:number===5});
const events = Array.from({length:13},(_,i)=>({actor:"owner",revision:14-i,at:"2044-01-15T03:00:00+00:00",
  reason:i%2?"restore":"request"}));
const visits = [15,14,13,12,11].map(n=>visit(n,"04"));
const first = "player/14/visits/2044-01-15T11:00/MG-0011", next = "player/14/visits/2044-01-15T10:00/MG-0006";
const player = {subject:"player", archived:true, revision:14, canManage:true, blocker:null,
  visits, events:events.slice(0,6), earlier:{visits:first,events:"player/14/events/9"}};
const guest = {subject:"guest",archived:false,revision:1,canManage:true,blocker:null,visits:[],events:[],
  earlier:{events:null,visits:null}};

export async function prepare(page) {
  const state = {mode:"ready", writes:0};
  sessions.set(page,state);
  await page.route("**/club/staff/data", route=>route.fulfill({json:{actor,view,name:"Марина Александрова-Разумовская"}}));
  await page.route("**/club/people/data", async route=>{
    const req = route.request(), q = req.postDataJSON();
    assert.equal(q.actor,actor);
    assert.equal(req.headers()["x-club-view"],view);
    if (q.action==="read") return route.fulfill({json:{run,cards:[player,guest],result:"read",
      cardPartition:state.mode==="previous" ? null : "105f56cd-ba7e-4606-88b6-5e1b720929af"}});
    if (q.action==="restore" || q.action==="archive") state.writes++;
    assert.deepEqual(q,{actor,run,revision:14,subject:"player",action:q.action,before:q.before});
    const mode = state.mode;
    state.mode = "ready";
    if (mode==="denied" || mode==="stale") return route.fulfill({status:mode==="denied"?403:409,json:{error:mode}});
    const data = {...q,earlier:null};
    if (q.action==="visits") {
      assert.ok([first,next].includes(q.before));
      data.entries = (q.before===first ? ["9223372036854775807",9,8,7,6] : [5,4]).map(n=>visit(n));
      if (q.before===first) data.earlier = next;
    } else {
      assert.equal(q.action,"events");
      assert.ok(["player/14/events/9","player/14/events/3"].includes(q.before));
      data.entries = q.before.endsWith("/9") ? events.slice(6,12) : events.slice(12);
      if (data.entries.length===6) data.earlier = "player/14/events/3";
    }
    if (mode==="other") data.subject = "guest";
    if (mode==="slow") {
      state.started.resolve();
      await state.release.promise;
      return route.fulfill({json:data}).catch(()=>{});
    }
    return route.fulfill({json:data});
  });
}

export async function inspectStates(page,capture) {
  assert.equal(new URL(page.url()).pathname,"/club/people");
  const state = sessions.get(page);
  const button = name=>page.getByRole("button",{name,exact:true});
  const focus = async locator=>{
    await locator.waitFor();
    await locator.evaluate(el=>new Promise((resolve,reject)=>{
      let n=0;
      function check() {
        if (el===document.activeElement) resolve();
        else if (++n>80) reject(new Error("Keyboard focus did not follow history"));
        else requestAnimationFrame(check);
      }
      check();
    }));
  };
  const enter = name=>button(name).press("Enter");
  const article = page.locator("article#profile");
  const visitsTitle = page.locator("#visits-title"), accessTitle = page.locator("#events-title");
  const ready = async name=>capture(name,{ready:"article#profile #visits-title"});
  const step = async (label,title,number)=>{
    await enter(label);
    await focus(title);
    assert.match(await title.innerText(),new RegExp("Страница "+number));
  };
  const back = "Более новые записи", older = "Более ранние записи";
  const logs = "Более ранние изменения";
  await button(older).waitFor();
  await ready("card");
  await step(older,visitsTitle,2);
  assert.match(await article.innerText(),/MG-9223372036854775807/);
  await ready("earlier");
  await step(older,visitsTitle,3);
  assert.equal(await button(older).count(),0);
  assert.match(await article.innerText(),/Открытая игра/);
  await ready("last");
  await step(logs,accessTitle,2);
  await step(logs,accessTitle,3);
  assert.equal(await button(logs).count(),0);
  assert.match(await article.innerText(),/Версия 2\b/);
  await ready("access");
  await step(back,visitsTitle,2);
  await step(back,visitsTitle,1);
  assert.match(await accessTitle.innerText(),/Страница 3/);
  await ready("newer");
  state.mode = "other";
  await enter(older);
  await focus(article.getByRole("alert"));
  assert.match(await article.innerText(),/MG-0015/);
  await ready("unrelated");
  await step("Повторить загрузку",visitsTitle,2);
  await ready("retry");
  state.mode = "slow";
  state.started = Promise.withResolvers();
  state.release = Promise.withResolvers();
  try {
    await enter(older);
    await state.started.promise;
    await page.getByRole("button",{name:/Женя/}).press("Enter");
    await focus(article);
  } finally { state.release.resolve(); }
  assert.doesNotMatch(await article.innerText(),/MG-|Версия 2\b/);
  await ready("other");
  await page.getByRole("button",{name:/Саша/}).press("Enter");
  await button(older).waitFor();
  await focus(article);
  state.mode = "stale";
  await enter(older);
  await focus(page.locator("main#directory [role=status]").filter({hasText:"Карточка изменилась"}));
  assert.equal(await article.count(),0);
  await capture("stale",{ready:"main#directory [role=status] button"});
  await enter("Загрузить заново");
  await button(older).waitFor();
  await ready("refreshed");
  state.mode = "denied";
  await enter(logs);
  await focus(page.locator("main#directory [role=status]").filter({hasText:"Доступ изменился"}));
  assert.equal(await article.count(),0);
  await capture("denied",{ready:"main#directory [role=status] button"});
  state.mode = "previous";
  await enter("Загрузить заново");
  await page.getByText(/Карточки доступны для просмотра/).waitFor();
  assert.equal(await button("Восстановить профиль").isDisabled(),true);
  await step(older,visitsTitle,2);
  assert.match(await article.innerText(),/MG-9223372036854775807/);
  assert.equal(state.writes,0);
}
