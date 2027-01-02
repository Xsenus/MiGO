// Local Playwright + axe fixture. Only synthetic API replies, no real login or payment changes.
import assert from "node:assert/strict";

export const requiredStates = ["summary","invalid","recovered","empty","legacy","permission","open",
  "uncertain","closed","history","updated","denied","finance","case-error","cases","none","selected","case-legacy",
  "last-seat","seat-history","seat-return","resume","other-owner","lookup-error","missing","verified"];
const cases = new WeakMap();
const days = ["2028-02-27","2028-02-28","2028-02-29","2028-03-01","2028-03-02","2028-03-03","2028-03-04"];
const booking = { number: "MG-0011", date: days[2], start: "11:00" };
const seat = { number: "OP-12345678901234567-11111111111111111", date: days[3], start: "14:00" };
const run = "32e5a740-bc74-424a-8b8a-5de36e262462";
const staff = actor => ({
  actor, name:"Александра Константинова-Разумовская", view: (actor === "owner" ? "a" : "b").repeat(32),
});

function report(actor, summary) {
  const base = { actor, date:null, days };
  if (actor === "finance") return { ...base,
    total:{ collected:120000, refunded:0, review:0, requested:0, net:120000, discrepancies:1 },
    rows:[{...seat,seat:true,matched:false,status:"confirmed",payment:"paid",provider:"local",price:120000}],
    csv:"Номер;Дата игры;Время;Стоимость (коп.);Бронь;Оплата;Сверка;Чек;Тестовый провайдер\r\n" +
      [seat.number,seat.date,seat.start,120000,"Место подтверждено","Оплачено","Расхождение","Не выпускался","Симулятор клуба"].join(";")+"\r\n",
  };
  if (summary) return { ...base,
    total:{ checkedBookings:3, checkedSeats:2, bookingDiscrepancies:1, seatDiscrepancies:1 },
    rows:[{reason:"payment_evidence",bookings:1,seats:1}],
    cash:{documents:5,confirmed:4,pending:0,unknown:0,declined:0,flagged:1},
  };
  const usage = { booked:0, attended:0, maintenance:0, cancelled:0, capacity:12 };
  const rows = days.flatMap(date => [1,2,3].map(court => ({ ...usage, date, court })));
  return { ...base,rows,total:{...usage,capacity:252},
    csv:"Дата игры;Корт;Часы брони;Посещения;Часы ремонта;Отмены;Часы без ремонта\r\n" +
      rows.map(row => [row.date,row.court,0,0,0,0,12].join(";")+"\r\n").join(""),
  };
}

export async function prepare(page) {
  const state = { actor:"owner", revision:0, finance:false, writes:0, entries:new Map(),
    release:Promise.withResolvers() };
  cases.set(page,state);
  await page.route("**/club/staff/data", route => route.fulfill({ json:staff(state.actor) }));
  await page.route("**/club/reports/data", route => {
    const query = route.request().postDataJSON();
    const data = report(state.actor,query.discrepancySummary);
    if (query.discrepancySummary) {
      assert.deepEqual(query,{actor:"owner",date:null,discrepancySummary:true,completeSummary:true,
        includeCash:true,includeDecisions:true});
      const closed = Number(state.entries.has(booking.number));
      data.decisions = {records:3,unreviewed:2-closed,reopened:1,closed};
      if (state.variant === "invalid") data.decisions.records = 2;
      if (state.variant === "legacy") delete data.decisions;
      if (state.variant === "empty") {
        data.decisions = {records:0,unreviewed:0,reopened:0,closed:0};
        data.total = {...data.total,bookingDiscrepancies:0,seatDiscrepancies:0};
        data.rows = [];
        data.cash = {...data.cash,confirmed:5,flagged:0};
      }
    }
    return route.fulfill({json:data});
  });
  await page.route("**/club/reports/dispute", async route => {
    const req = route.request(), body = req.postDataJSON(), {actor, action} = body;
    assert.equal(req.headers()["x-club-view"],staff(state.actor).view);
    assert.equal(actor,state.actor);
    if (action !== "options") {
      assert.equal(body.run,run);
      assert.equal(body.revision,state.revision);
    }
    if (action === "save") {
      assert.equal(actor,"owner");
      state.revision++;
      state.finance = body.finance;
    }
    const version = { run,revision:state.revision };
    const permitted = actor === "owner" || state.finance;
    const disputePartition = !permitted ? null : state.other ? "701aefdf-b41e-49b0-bd17-abe3dd864fc3" :
      actor === "owner" ? "f88ed866-770d-4c7a-abb8-1969c47b5139" : "a402454c-6362-4cce-9745-d7e2bb8fd681";
    const tracking = {disputePartition,sequence:1,reconciled:"a".repeat(64),duplicate:"b".repeat(64),corrected:"c".repeat(64)};
    if (["save","options"].includes(action))
      return route.fulfill({json:{...version,finance:state.finance,permitted,disputePartition}});
    assert.ok(permitted);
    if (action === "lookup") {
      assert.equal(state.other,false);
      assert.equal(state.entries.has(booking.number),true);
      const ref = {number:booking.number,sequence:1,proof:tracking.reconciled};
      assert.deepEqual(body,{...version,...ref,actor:"owner",action:"lookup"});
      state.reads = (state.reads ?? 0)+1;
      const result = {...version,...ref,disputePartition,saved:state.reads!==2};
      if (state.reads===1) result.sequence++;
      return route.fulfill({json:result});
    }
    if (action === "cases") {
      assert.equal(actor,"owner");
      assert.equal(body.date,null);
      assert.equal(body.after,"");
      if (state.oldList) return route.fulfill({status:409,json:{error:"upgrade_required"}});
      const all = [{...booking,reason:"receipt",status:state.entries.has(booking.number)?"closed":"new"},
        {...booking,start:"12:00",number:"MG-0012",reason:"payment_evidence",status:"new"},
        {...seat,reason:"payment_evidence",status:"reopened"}];
      const rows = all.filter(row => body.filter === "waiting" ? row.status !== "closed" : row.status === body.filter);
      const last = rows.at(-1);
      const page = {after:"",more:false,last:last ? last.date+"T"+last.start+"/"+last.number : null};
      if (state.invalidList) rows[0].price = 1500;
      return route.fulfill({json:{...version,filter:body.filter,days,rows,page}});
    }
    if (actor === "owner" && body.number === seat.number) {
      for (const field of ["date","start"]) assert.equal(body[field],seat[field]);
      const finding = { reason:"payment_evidence",flagged:0 };
      if (action === "inspect")
        return route.fulfill({json:{...version,...seat,...finding,stamp:"f".repeat(64),closed:false,resolution:null,tracking}});
      assert.equal(action,"history");
      const entries = Array.from({length:10},(_,i) => ({
        ...finding, decision:"reconciled", rule:0, actor, own:true, sequence:10-i,
        slot:seat.date+"T"+seat.start+":00+07:00", recorded:"2028-03-01T15:2"+(9-i)+":00+07:00",
      }));
      return route.fulfill({json:{...version,entries,hasEarlier:false}});
    }
    const target = actor === "owner" ? booking : seat;
    for (const field of ["number","date","start"]) assert.equal(body[field],target[field]);
    const finding = { reason:actor === "owner" ? "receipt" : "payment_evidence",flagged:actor === "owner" ? 1 : 0 };
    const stamp = (actor === "owner" ? "d" : "e").repeat(64);
    if (action === "close") {
      assert.equal(body.stamp,stamp);
      assert.equal(body.sequence,tracking.sequence);
      assert.equal(body.proof,tracking[body.decision]);
      assert.equal(state.entries.has(target.number),false);
      state.writes++;
      state.entries.set(target.number,{ ...finding, decision:body.decision, rule:state.revision,
        actor, own:true, sequence:1, slot:target.date+"T"+target.start+":00+07:00", recorded:"2028-02-29T09:22:00+07:00" });
      // The first write succeeds but the reply is incomplete. Never retry a write automatically.
      if (actor === "owner") {
        await state.release.promise;
        return route.fulfill({ json:{...version} });
      }
    }
    const resolution = state.entries.get(target.number) ?? null;
    if (action === "history")
      return route.fulfill({json:{...version,entries:resolution?[resolution]:[],hasEarlier:false}});
    return route.fulfill({json:{...version,...target,...finding,stamp,closed:!!resolution,resolution,
      tracking:action==="inspect" ? (resolution ? null : tracking) : undefined}});
  });
}

export async function inspectStates(page,capture) {
  const state = cases.get(page);
  const button = (name,root=page) => root.getByRole("button",{name,exact:true});
  const dialog = page.getByRole("dialog");
  const focus = async locator => {
    await locator.waitFor();
    await page.waitForFunction(el => document.activeElement === el,await locator.elementHandle(),{timeout:4000});
  };
  const checkHeader = async name => {
    const heading = dialog.getByRole("heading",{name:"Разбор расхождений"});
    assert.ok(await heading.evaluate(el=>{
      const word=document.createRange(), text=el.firstChild;
      word.setStart(text,text.textContent.indexOf("расхождений"));
      word.setEnd(text,text.textContent.length);
      return word.getClientRects().length === 1;
    }),"The heading must wrap between words in "+name);
    for (const locator of [heading,button("Закрыть окно",dialog)]) {
      assert.ok(await locator.evaluate(el=>{
        const rect=el.getBoundingClientRect(), panel=el.closest("dialog").getBoundingClientRect();
        return rect.top >= Math.max(0,panel.top) && rect.bottom <= Math.min(innerHeight,panel.bottom) &&
          el.contains(document.elementFromPoint(rect.left+rect.width/2,rect.top+rect.height/2));
      }),"Dialog controls must remain visible in "+name);
    }
  };
  const snapshot = async name => {
    assert.ok(await dialog.evaluate(el => el.scrollWidth <= el.clientWidth+1));
    await checkHeader(name);
    if (name === "open") {
      assert.ok(await dialog.locator("[name=resolution]").evaluate(el => {
        const bounds = el.getBoundingClientRect(), panel = el.closest("dialog").getBoundingClientRect();
        return bounds.top >= panel.top && bounds.bottom <= panel.bottom;
      }), "Decision field must be visible after inspection");
    }
    await capture(name,{ready:"dialog[open] #review-title"});
  };
  assert.equal(new URL(page.url()).pathname,"/club/reports");
  await button("Сводка расхождений").press("Enter");
  const summary = page.locator('[data-club-report="owner-summary"]');
  const checkCounts = async (label,values) => {
    const counts = summary.locator('dl[aria-label="Решения за период"] dd');
    await counts.first().waitFor();
    assert.deepEqual(await counts.allTextContents(),values);
    await summary.getByText(/Чтобы найти номер брони или места/).waitFor();
    assert.doesNotMatch(await summary.innerText(),/MG-|OP-/);
    assert.equal(await button("Скачать CSV").count(),0);
    await capture(label);
  };
  await checkCounts("summary",["3 из 3","1","0"]);
  state.variant = "invalid";
  await button("Обновить").press("Enter");
  await page.getByText(/Данные отчёта неполны/).waitFor();
  assert.equal(await summary.count(),0);
  await focus(button("Повторить"));
  await capture("invalid");
  state.variant = "normal";
  await button("Повторить").press("Enter");
  await checkCounts("recovered",["3 из 3","1","0"]);
  await focus(button("Обновить"));
  for (const [variant,message] of [["empty","нет расхождений для разбора"],["legacy","Сводка решений недоступна"]]) {
    state.variant = variant;
    await button("Обновить").press("Enter");
    await summary.getByText(message).waitFor();
    assert.equal(await summary.getByText(/Чтобы найти номер брони или места/).count(),0);
    await capture(variant);
  }
  state.variant = "normal";
  await button("Обновить").press("Enter");
  await summary.locator('dl[aria-label="Решения за период"]').waitFor();
  const trigger = button("Разбор расхождений");
  await trigger.waitFor();
  if (page.viewportSize().width <= 390) {
    const change = button("К загрузке кортов");
    await change.waitFor();
    assert.equal((await trigger.boundingBox()).width,(await change.boundingBox()).width);
  }
  await trigger.focus();
  await page.keyboard.press("Enter");
  const checkbox = dialog.getByRole("checkbox");
  assert.equal(await checkbox.isChecked(),false);
  await checkbox.focus();
  await page.keyboard.press("Space");
  await button("Разрешить доступ").click();
  await focus(dialog.getByText("Финансисты теперь могут закрывать расхождения."));
  await snapshot("permission");
  state.invalidList=true;
  await button("Выбрать из списка").press("Enter");
  await focus(dialog.getByText(/Не удалось получить полный список/));
  assert.equal(await dialog.getByRole("listitem").count(),0);
  await snapshot("case-error");
  state.invalidList=false;
  await button("Повторить загрузку").press("Enter");
  await focus(dialog.getByText(/Ждут решения · часть 1 · записей 3/));
  assert.equal(await dialog.getByRole("listitem").count(),3);
  await snapshot("cases");
  const viewport = page.viewportSize();
  if (viewport.width === 320) {
    await page.setViewportSize({width:320,height:600});
    await page.evaluate(() => { document.documentElement.style.fontSize="200%"; });
  }
  const scroller = dialog.locator(":scope > div").last();
  const tabTo = async (target, key="Tab") => {
    await page.keyboard.press(key);
    // Firefox includes the scrollable history itself in reverse keyboard navigation.
    if (key === "Shift+Tab" && await scroller.evaluate(el=>document.activeElement === el && el.scrollHeight > el.clientHeight))
      await page.keyboard.press(key);
    assert.ok(await target.evaluate(el=>document.activeElement === el), "Unexpected tab stop before "+target);
    assert.ok(await target.evaluate(el=>{
      const r=el.getBoundingClientRect();
      return el.matches(":focus-visible") && el.contains(document.elementFromPoint(r.left+r.width/2,r.top+r.height/2));
    }),"Focused control must be visible after "+key+": "+target);
  };
  for (const item of await dialog.getByRole("listitem").all()) await tabTo(item.getByRole("button"));
  await focus(button("Проверить запись "+seat.number));
  await checkHeader("last case");
  await page.keyboard.press("Enter");
  await focus(dialog.getByText("Расхождение открыто"));
  await dialog.getByText("№ "+seat.number,{exact:true}).waitFor();
  await snapshot("last-seat");
  await tabTo(dialog.locator("[name=resolution]"));
  await tabTo(button("История решений"));
  await page.keyboard.press("Enter");
  await focus(dialog.getByText("История решений по записи "+seat.number));
  assert.equal(await dialog.locator("time").count(),10);
  await tabTo(button("История решений"));
  await tabTo(button("Проверить запись"));
  await tabTo(button("К списку"));
  assert.ok(await scroller.evaluate(body =>
    body.scrollTop > 0 && body.scrollWidth <= body.clientWidth+1), "History should scroll vertically");
  await snapshot("seat-history");
  for (const name of ["Проверить запись","История решений","Закрыть окно"])
    await tabTo(button(name,dialog),"Shift+Tab");
  await page.keyboard.press("Enter");
  await focus(trigger);
  assert.equal(state.writes,0);
  if (viewport.width === 320) {
    await page.evaluate(() => { document.documentElement.style.removeProperty("font-size"); });
    await page.setViewportSize(viewport);
  }
  await checkCounts("seat-return",["3 из 3","1","0"]);
  await page.keyboard.press("Enter");
  await button("Выбрать из списка").press("Enter");
  await focus(dialog.getByText(/Ждут решения · часть 1 · записей 3/));
  const filter = dialog.locator("[name=decisionFilter]");
  await filter.selectOption("closed");
  await button("Показать").press("Enter");
  await focus(dialog.getByText(/За этот период по выбранному состоянию записей нет/));
  await snapshot("none");
  await filter.selectOption("new");
  await button("Показать").press("Enter");
  await focus(dialog.getByText(/Без решения · часть 1 · записей 2/));
  await button("Проверить запись "+booking.number).press("Enter");
  await focus(dialog.getByText("Расхождение открыто"));
  assert.equal(await button("Закрыть расхождение").isEnabled(),false);
  await snapshot("selected");
  await button("К списку").press("Enter");
  await focus(dialog.getByText(/Без решения · часть 1 · записей 2/));
  assert.equal(await filter.inputValue(),"new");
  state.oldList=true;
  await button("Показать").press("Enter");
  await focus(dialog.getByText(/Для списка требуется обновление/));
  await snapshot("case-legacy");
  state.oldList=false;
  await button("Ввести номер вручную").press("Enter");
  await focus(dialog.locator("[name=bookingNumber]"));
  assert.equal(state.writes,0);
  await dialog.locator("[name=bookingNumber]").fill(booking.number.toLowerCase());
  await dialog.locator("[name=gameDate]").selectOption(booking.date);
  await dialog.locator("[name=gameStart]").selectOption(booking.start);
  await button("Проверить запись").click();
  await focus(dialog.getByText("Расхождение открыто"));
  assert.equal(await button("Закрыть расхождение").isEnabled(),false);
  await snapshot("open");
  await dialog.locator("[name=resolution]").selectOption("reconciled");
  try {
    const sent = page.waitForRequest(req => req.url().endsWith("/reports/dispute") &&
      req.postDataJSON().action === "close");
    await button("Закрыть расхождение").press("Enter");
    await sent;
    await dialog.getByText("Сохраняем…").waitFor();
    await page.keyboard.press("Enter");
    await page.keyboard.press("Escape");
    assert.ok(await dialog.isVisible());
    assert.equal(await button("Закрыть окно").isEnabled(),false);
  } finally {
    state.release.resolve();
  }
  await focus(dialog.getByText(/Не удалось подтвердить/));
  assert.equal(state.writes,1);
  assert.equal(await button("Закрыть расхождение").count(),0);
  await snapshot("uncertain");
  async function reopen(other) {
    state.other=other;
    await page.reload();
    await button("Сводка расхождений").press("Enter");
    await trigger.press("Enter");
  }
  await reopen(true);
  await button("Выбрать из списка").waitFor();
  assert.equal(await button("Проверить моё решение").count(),0);
  assert.doesNotMatch(await dialog.innerText(),/MG-|OP-/);
  await snapshot("other-owner");
  await reopen(false);
  await focus(dialog.getByText(/В этой вкладке осталось/));
  await snapshot("resume");
  await button("Проверить моё решение").press("Enter");
  await focus(dialog.getByText(/Не удалось получить данные/));
  await snapshot("lookup-error");
  await button("Проверить ещё раз").press("Enter");
  await focus(dialog.getByText(/В этой вкладке осталось/));
  await button("Проверить моё решение").press("Enter");
  await focus(dialog.getByText(/Решение пока не найдено/));
  await snapshot("missing");
  await button("Завершить сверку").press("Enter");
  await focus(dialog.getByText(/Ваше решение по MG-0011 сохранено в журнале под № 1/));
  assert.equal(state.reads,3);
  await snapshot("verified");
  await dialog.locator("[name=bookingNumber]").fill(booking.number);
  await dialog.locator("[name=gameDate]").selectOption(booking.date);
  await dialog.locator("[name=gameStart]").selectOption(booking.start);
  await button("Проверить запись").press("Enter");
  await focus(dialog.getByText("Расхождение закрыто"));
  await dialog.getByText("Данные сверены").waitFor();
  assert.equal(state.writes,1);
  await snapshot("closed");
  await button("История решений").click();
  await focus(dialog.getByText("История решений по записи "+booking.number));
  await snapshot("history");
  await checkbox.uncheck();
  await button("Отозвать доступ").click();
  await focus(dialog.getByText("Доступ оставлен только владельцу."));
  await page.keyboard.press("Escape");
  await checkCounts("updated",["2 из 3","1","1"]);
  await focus(button("Обновить"));
  assert.equal(state.writes,1);
  await trigger.press("Enter");
  await dialog.getByRole("checkbox").waitFor();
  await button("Закрыть окно",dialog).press("Enter");
  await focus(trigger);
  state.actor = "finance";
  await page.reload();
  const row = button("Решение по записи "+seat.number);
  await row.click();
  await dialog.getByText(/только владелец/).waitFor();
  assert.equal(await button("Закрыть расхождение").count(),0);
  await snapshot("denied");
  await page.keyboard.press("Escape");
  await focus(row);
  state.finance = true;
  state.revision++;
  await row.press("Enter");
  await focus(dialog.getByText("Расхождение открыто"));
  await dialog.locator("[name=resolution]").selectOption("duplicate");
  await button("Закрыть расхождение").click();
  await focus(dialog.getByText("Расхождение закрыто"));
  await dialog.getByText("Дубль подтверждён").waitFor();
  assert.equal(state.writes,2);
  await snapshot("finance");
  await page.keyboard.press("Escape");
  await focus(row);
}
