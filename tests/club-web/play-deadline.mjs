// Synthetic responses for the local Playwright + axe runner. D2 has its own real deadline test.
import assert from "node:assert/strict";

export const requiredStates = ["expired", "offline", "paused", "reopened", "cancelled", "confirmed", "choices",
  "too-late", "cancel", "pending", "refund"];
const sessions = new WeakMap();
const run = "36e85fec-4fde-4787-8813-3779a007893e";
const offering = "71cd8369-d1b1-4769-ac88-3e74df1718e2";
const paid = "cb750a7f-d533-4292-b4fa-2cbffa539d53";
const offer = "653b99cf-d017-4279-bc0a-f6ed9af51798";
const day = "2028-02-29";

function row(state, actor, id) {
  const first = id === offering;
  const admin = actor === "admin";
  const phase = first ? state.first : state.second;
  const open = phase === "open", cancelled = phase === "cancelled";
  const count = first || cancelled ? 0 : 1;
  const deadline = day + (first ? "T13:00:00+07:00" : "T14:00:00+07:00");
  return {id, date:day, start:first ? "14:00" : "15:00", court:2, coach:!first, phase,
    revision:open ? 1 : cancelled || phase === "running" ? 3 : 2,
    terms:{minimum:first ? 1 : 2, capacity:first ? 1 : 2, fee:first ? 0 : 50000, cutoffMinutes:60,
      seats:{order:"fifo", minutes:15, rejoin:true}},
    count, registered:actor === "guest" && count > 0, waiting:false, waitingCount:0, reserved:open,
    deadline, offer:open && actor === "player" ? {id:offer,until:deadline} : null, canRejoin:true,
    canHold:admin && phase === "decision" && !state.late, nominees:admin ? [] : null,
    participants:admin ? (count ? ["guest"] : []) : null,
    refunds:!first && cancelled && (admin || actor === "guest") ? 50000 : 0, refunded:0};
}

export async function prepare(page) {
  const state = {first:"open",second:"decision",late:false,offline:false,writes:[]};
  sessions.set(page,state);
  await page.route("**/club/gateway",route=>route.fulfill({json:{
    run,key:null,result:null,lookup:false,calendar:{days:["2028-02-28",day],slots:[],bookings:[],
      coachName:"Александра Константинова-Разумовская",zone:"Asia/Novosibirsk"}}}));
  await page.route("**/club/play/data",route=>{
    const {actor,command} = route.request().postDataJSON();
    if (command) {
      state.writes.push({actor,command});
      if (command.action === "accept" || command.action === "hold") {
        state.first = "decision";
        state.late = command.action === "hold";
        return route.fulfill({status:409,json:{error:"stale"}});
      }
      if (command.action === "cancel" && state.second !== "cancelled") {
        state.second = "cancelled";
        return route.fulfill({status:503,json:{}});
      }
    }
    if (state.offline) return route.fulfill({status:503,json:{}});
    return route.fulfill({json:{run,board:[offering,paid].map(id=>row(state,actor,id)),providers:["local"],
      key:command?.key ?? null,changed:command?.id ?? null}});
  });
}

export async function inspectStates(page,capture) {
  assert.equal(new URL(page.url()).pathname,"/club/play");
  const state = sessions.get(page);
  const main = page.locator("main[data-club-play]");
  await main.getByRole("heading",{name:"Открытые игры",exact:true}).waitFor();
  const role = page.getByRole("combobox",{name:"Сменить роль"});
  const games = main.getByRole("article");
  const first = games.first(), second = games.nth(1);
  const button = (parent,name)=>parent.getByRole("button",{name,exact:true});
  const press = async control=>{
    await control.focus();
    await control.press("Enter");
  };
  const focused = async control=>{
    await control.waitFor();
    const position = await control.evaluate(el=>{
      const r = el.getBoundingClientRect();
      return {focused:document.activeElement === el,top:r.top,bottom:r.bottom,height:innerHeight};
    });
    assert.ok(position.focused && position.top >= 0 && position.bottom <= position.height,
      "Expected visible focus on "+control+" "+JSON.stringify(position));
  };
  const status = main.getByRole("status");
  const refresh = button(main,"Обновить список");
  const noOffer = async ()=>{
    assert.equal(await first.getByRole("button").count(),0,"Expired invitation is still actionable");
    assert.doesNotMatch(await first.innerText(),/Ваше место до|Вы в игре|Набор открыт/);
  };
  await first.getByText(/^Ваше место до/).waitFor();
  await press(button(first,"Принять приглашение"));
  await status.getByText(/Условия изменились/).waitFor();
  await focused(status);
  await noOffer();
  await capture("expired");
  state.offline = true;
  await press(refresh);
  await status.getByText(/Не удалось получить список/).waitFor();
  await focused(status);
  await noOffer();
  await capture("offline");
  state.offline = false;
  await press(refresh);
  await first.getByText("Ждём решения").waitFor();
  await noOffer();
  await first.getByText(/Место не подтверждено/).waitFor();
  assert.equal(state.writes.length,1);
  assert.equal(state.writes[0].command.offer,offer);
  await capture("paused");

  // Two independent outcomes from the same paused game. The former recipient only reads.
  const readFirst = async (phase, label) => {
    state.first = phase;
    await press(button(main,"Обновить"));
    await first.getByText(label,{exact:true}).waitFor();
    assert.doesNotMatch(await first.innerText(),/Ваше место до|Вы в игре|возврат|Возвращено/);
    assert.equal(await button(first,"Принять приглашение").count(),0);
    assert.equal(await button(first,"Отказаться").count(),0);
  };
  await readFirst("running","Игра состоится");
  assert.ok(await button(first,"Записаться бесплатно").isEnabled());
  await capture("reopened");
  await readFirst("decision","Ждём решения");
  await noOffer();
  await readFirst("cancelled","Отменена");
  await noOffer();
  await capture("cancelled");
  assert.equal(state.writes.length,1);
  state.first = "decision";
  await role.selectOption("guest");
  await second.getByText(/Ваша запись сохранена/).waitFor();
  assert.equal(await second.getByRole("button").count(),0);
  await capture("confirmed");
  await role.selectOption("admin");
  const hold = button(second,"Провести игру");
  await hold.waitFor();
  const draft = main.locator("input[name=rubles]");
  await draft.fill("731");
  await capture("choices");
  await press(hold);
  await status.getByText(/Условия изменились/).waitFor();
  await focused(status);
  assert.equal(await second.getByRole("button").count(),0);
  assert.ok(await button(first,"Провести игру").isEnabled());
  await press(refresh);
  const cancel = button(second,"Отменить игру");
  await second.getByText(/Можно только отменить игру/).waitFor();
  await status.getByText(/Проверьте состояние игры/).waitFor();
  await focused(status);
  assert.equal(await hold.count(),0);
  assert.equal(await draft.inputValue(),"731");
  await capture("too-late");

  await press(cancel);
  const dialog = page.getByRole("dialog",{name:"Отменить игру"});
  await dialog.waitFor();
  await capture("cancel",{ready:"dialog[open]"});
  await page.keyboard.press("Escape");
  await focused(cancel);
  assert.equal(state.writes.length,2);
  await press(cancel);
  await press(button(dialog,"Подтвердить отмену"));
  await status.getByText(/Ответ не получен/).waitFor();
  await focused(status);
  assert.ok(await cancel.isDisabled());
  await capture("pending");
  await press(button(main,"Повторить запрос"));
  await second.getByText("Отменена",{exact:true}).waitFor();
  await second.getByText(/Запрошен возврат.*Подтверждения ещё нет/).waitFor();
  await status.getByText(/Изменения сохранены/).waitFor();
  await focused(status);
  assert.doesNotMatch(await second.innerText(),/Возвращено/);
  assert.equal(await second.getByRole("button").count(),0);
  assert.deepEqual(state.writes.map(w=>[w.actor,w.command.action,w.command.id]),[
    ["player","accept",offering],["admin","hold",paid],["admin","cancel",paid],["admin","cancel",paid]]);
  assert.deepEqual(state.writes[2],state.writes[3]);
  await capture("refund");
}
