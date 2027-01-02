// Synthetic responses only. Confirm that verification never issues a second mutation.
import assert from "node:assert/strict";
export const requiredStates = ["ready","confirm","lost","unavailable","checked","missing","finished","saved"];
const states = new WeakMap();
const actor = "admin", view = "3".repeat(32);
const cardPartition = "1b54ee87-0001-4112-8b48-0308a054d39b";
const run = "ad22a263-6679-4672-8514-6cb7da8c62c7";
const restarted = "4e127529-0b9a-489e-acde-b7c17f0a3ccd";
const card = {subject:"player", archived:false, revision:1, canManage:true, blocker:null,
  visits:[],events:[],earlier:{visits:null,events:null}};
const outcome = {subject:"player", archived:true, revision:2};
const guest = {...card,subject:"guest"};

export async function prepare(page) {
  const state = {writes:0, reads:0, mode:"start", run};
  states.set(page,state);
  await page.route("**/club/staff/data", route=>route.fulfill({json:{actor,view,
    name:"Марина Александрова-Разумовская"}}));
  await page.route("**/club/people/data", async route=>{
    const req = route.request(), q = req.postDataJSON();
    assert.equal(q.actor,actor);
    assert.equal(req.headers()["x-club-view"],view);
    const current = state.writes===3 ? {...card,revision:4,archived:true} :
      state.writes>0 ? {...card,revision:3} : card;
    const base = {run:state.run,cardPartition,cards:[current,guest]};
    if (q.action==="read") {
      assert.equal(q.track,true);
      return route.fulfill({json:{...base,result:"read",key:null,outcome:null}});
    }
    assert.equal(q.run,state.run);
    assert.equal(q.cardPartition,cardPartition);
    if (q.action==="lookup") {
      assert.deepEqual(q,{actor,run:state.run,cardPartition,action:"lookup",key:state.key});
      state.reads++;
      if (state.mode==="bad") return route.fulfill({json:{...base,result:"recorded",key:run,outcome}});
      if (state.mode==="missing") return route.fulfill({json:{...base,result:"missing",key:state.key,outcome:null}});
      return route.fulfill({json:{...base,result:"recorded",key:state.key,outcome}});
    }
    assert.equal(q.action,"archive");
    assert.equal(q.subject,"player");
    assert.equal(q.revision,state.writes===0 ? 1 : 3);
    assert.notEqual(q.key,state.key);
    state.key = q.key;
    state.writes++;
    if (state.writes<3) return route.fulfill({json:{}});
    return route.fulfill({json:{...base,cards:[{...card,revision:4,archived:true},guest],
      key:q.key,result:"applied",outcome:null}});
  });
}

export async function inspectStates(page,capture) {
  const state = states.get(page);
  const scope = "main#directory";
  const article = page.locator("article#profile");
  const button = name=>page.getByRole("button",{name,exact:true});
  const press = name=>button(name).press("Enter");
  const message = page.locator(scope+" > [role=status]");
  async function check(text,label) {
    await message.filter({hasText:text}).waitFor();
    await page.waitForFunction(el=>el===document.activeElement,await message.elementHandle());
    if (label) await capture(label,{ready:scope+" > [role=status]"});
  }
  assert.equal(new URL(page.url()).pathname,"/club/people");
  await capture("ready",{ready:"article#profile"});
  await press("В архив");
  await capture("confirm",{ready:"dialog[open]"});
  await press("Перенести в архив");
  await check("Ответ потерян","lost");
  state.mode = "bad";
  await press("Проверить изменение");
  await check("Не удалось проверить журнал","unavailable");
  assert.equal(await article.count(),0);
  state.mode = "saved";
  state.run = restarted;
  await page.reload();
  await check("Вы перенесли профиль в архив. Версия 2. Сейчас профиль активен. Версия 3.","checked");
  assert.equal(state.writes,1);
  assert.match(await article.innerText(),/Игрок · Версия 3/);
  state.mode = "missing";
  await press("В архив");
  await press("Перенести в архив");
  await check("Ответ потерян");
  await press("Проверить изменение");
  await check("В журнале пока нет","missing");
  assert.equal(await button("В архив").isDisabled(),true);
  await press("Завершить сверку");
  await check("Сверка завершена","finished");
  assert.equal(state.writes,2);
  assert.equal(state.reads,4);
  await press("В архив");
  await press("Перенести в архив");
  await check("Профиль в архиве","saved");
  assert.equal(state.writes,3);
  assert.match(await article.innerText(),/Игрок · Версия 4/);
}
