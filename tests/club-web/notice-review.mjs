// Synthetic responses for the closed staff route. No external channels or user accounts.
import assert from "node:assert/strict";

export const requiredStates = ["owner","legacy","empty","invalid","different","missing","confirm","uncertain",
  "recovered","repeated","admin","revoked"];
const sessions = new WeakMap();
const run = "23281cd7-1020-47b6-9d69-9658a10bde0a";
const created = "2028-04-04T10:00:00+07:00";
const item = {handle:"a".repeat(64),recipient:"player",kind:"refund_requested",court:1,starts:created,created,
  expires:null,status:"absent",byRole:null,own:false,repeatedAt:null};

export async function prepare(page) {
  const state = {actor:"owner",admin:false,revision:0,restored:false,writes:0,release:Promise.withResolvers()};
  sessions.set(page,state);
  await page.route("**/club/staff/data", route => route.fulfill({ json:{
    name:"Екатерина Константинова-Золотарёва",actor:state.actor,view:"c".repeat(32),
  }}));
  await page.route("**/club/channels/data", route => route.fulfill({json:{
    run,available:{telegram:false,max:false},
    plan:{telegram:"off",max:"off",preferred:"telegram",revision:1,cardVersion:1},
  }}));
  await page.route("**/club/channels/notice", async route => {
    const request = route.request(), body = request.postDataJSON();
    assert.equal(request.headers()["x-club-view"],"c".repeat(32));
    assert.equal(body.actor,state.actor);
    if (body.action !== "list") assert.ok(!Object.hasOwn(body,"filter"));
    if (body.action !== "options") {
      assert.equal(body.run,run);
      assert.equal(body.revision,state.revision);
    }
    if (body.action === "save") {
      assert.equal(body.actor,"owner");
      state.admin = body.admin;
      state.revision++;
    }
    const version = {run,revision:state.revision};
    const permitted = state.actor === "owner" || state.admin;
    if (["save","options"].includes(body.action))
      return route.fulfill({json:{...version,admin:state.admin,permitted}});
    assert.ok(permitted);
    if (body.action === "retry") {
      assert.equal(body.handle,item.handle);
      assert.deepEqual(Object.keys(body).sort(),["action","actor","handle","revision","run"]);
      state.writes++;
      state.restored = true;
      await state.release.promise;
      return route.fulfill({json:version});
    }
    const current = state.restored ? {...item,status:"repeated",byRole:"owner",own:state.actor==="owner",repeatedAt:created} : item;
    if (body.action === "inspect") {
      assert.equal(body.handle,item.handle);
      return route.fulfill({json:{...version,items:[current],more:false}});
    }
    assert.equal(body.action,"list");
    const items = [current,...["present","different","expired","blocked"].map((status,i) =>
      ({...item,handle:String(i).repeat(64),recipient:"admin",status,kind:"court_offer",expires:created}))];
    if (!body.filter) return route.fulfill({json:{...version,items,more:false}});
    if (state.legacy) return route.fulfill({status:409,json:{error:"upgrade_required"}});
    const matches = items.filter(row => body.filter === "missing" ?
      ["absent","blocked","expired"].includes(row.status) : row.status === body.filter);
    if (state.slow && body.filter === "missing") await state.slow.promise;
    return route.fulfill({json:{...version,filter:body.filter,items:state.invalid ? items : matches,more:false}});
  });
}

export async function inspectStates(page,capture) {
  const state = sessions.get(page);
  const desk = page.getByRole("region",{name:"Разбор уведомлений"});
  const button = name => desk.getByRole("button",{name,exact:true});
  const toggle = button("Разбор уведомлений");
  const focus = async text => {
    const el = desk.getByText(text);
    await el.waitFor();
    await page.waitForFunction(node => document.activeElement===node,await el.elementHandle(),{timeout:4000});
  };
  await toggle.focus();
  await page.keyboard.press("Enter");
  await focus(/Задания после четырёх попыток/);
  const box = desk.getByRole("checkbox");
  assert.equal(await box.isChecked(),false);
  assert.equal(await desk.locator("li button").count(),1);
  await box.focus();
  await page.keyboard.press("Space");
  await button("Разрешить доступ").click();
  await focus(/Доступ администраторам открыт/);
  await capture("owner");
  const chooser = desk.getByRole("combobox",{name:"Состояние сообщения"});
  const choose = async value => {
    await chooser.focus();
    await chooser.selectOption(value);
  };
  const results = async (label, count) => {
    await desk.getByRole("status").getByText(label).waitFor();
    assert.equal(await desk.locator("li").count(),count);
  };
  state.legacy=true;
  await choose("missing");
  await focus(/Для фильтров требуется обновление/);
  assert.equal(await desk.locator("li").count(),0);
  await capture("legacy");
  await button("Показать все задания").press("Enter");
  await focus(/Задания после четырёх попыток/);
  state.legacy=false;
  state.slow=Promise.withResolvers();
  const pending = page.waitForRequest(req => req.url().endsWith("/channels/notice") && req.postDataJSON().filter === "missing");
  await choose("missing");
  await pending;
  await choose("repeated");
  await results(/По этому фильтру заданий нет/,0);
  state.slow.resolve();
  state.slow=null;
  assert.equal(await chooser.evaluate(el => document.activeElement===el),true);
  await capture("empty");
  state.invalid=true;
  await choose("different");
  await focus(/Не удалось загрузить задания/);
  assert.equal(await desk.locator("li").count(),0);
  await capture("invalid");
  state.invalid=false;
  await button("Загрузить заново").press("Enter");
  await focus(/Нужна сверка · на странице 1/);
  assert.equal(await desk.locator("li button").count(),0);
  await capture("different");
  await choose("missing");
  await results(/Нет в ящике · на странице 3/,3);
  await capture("missing");
  await desk.locator("li button").press("Enter");
  await focus(/Ящик проверен/);
  await capture("confirm");
  try {
    const sent = page.waitForRequest(req => req.url().endsWith("/channels/notice") && req.postDataJSON().action === "retry");
    await button("Восстановить в ящике").press("Enter");
    await sent;
    await desk.getByText("Восстанавливаем сообщение…").waitFor();
    await page.keyboard.press("Enter");
    await toggle.press("Enter");
    assert.equal(await toggle.getAttribute("aria-expanded"),"true");
  } finally { state.release.resolve(); }
  await focus(/Не удалось подтвердить восстановление/);
  assert.equal(await button("Восстановить в ящике").count(),0);
  await capture("uncertain");
  await button("Проверить результат").click();
  await focus(/В ящике есть восстановленное сообщение/);
  assert.equal(state.writes,1);
  await desk.getByText(/Владелец \(вы\)/).waitFor();
  await capture("recovered");
  await button("Вернуться к списку").click();
  await focus(/Нет в ящике · на странице 2/);
  assert.equal(await chooser.inputValue(),"missing");
  assert.equal(await desk.locator("li button").count(),0);
  await choose("repeated");
  await results(/Восстановлены вручную · на странице 1/,1);
  await button("Обновить список").press("Enter");
  await focus(/Восстановлены вручную · на странице 1/);
  assert.equal(state.writes,1);
  await capture("repeated");
  await toggle.press("Enter");
  await focus("Разбор уведомлений");
  state.actor="admin";
  await page.reload();
  await toggle.press("Enter");
  await focus(/Задания после четырёх попыток/);
  assert.equal(await box.count(),0);
  await choose("different");
  await results(/Нужна сверка · на странице 1/,1);
  await capture("admin");
  state.admin=false;
  state.revision++;
  await button("Обновить список").click();
  await focus(/только владелец/);
  assert.equal(await chooser.count(),0);
  assert.equal(await desk.locator("li").count(),0);
  await capture("revoked");
}
