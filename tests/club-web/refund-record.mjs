// Playwright + axe with synthetic D2 report responses. All operations are reads.
import assert from "node:assert/strict";

export const requiredStates = ["verified","error","recovered","balance","events","payment","legacy"];
const cases = new WeakMap();
const days = ["2028-02-27","2028-02-28","2028-02-29","2028-03-01","2028-03-02","2028-03-03","2028-03-04"];
const seat = { number:"OP-12345678901234567-11111111111111111", date:days[3], start:"14:00" };
const actor = "finance";
const paid = {...seat,price:120000,payment:"paid",matched:false};
const report = { actor,date:null,days,
  total:{collected:120000,refunded:0,review:0,requested:0,net:120000,discrepancies:1},
  rows:[{...paid,seat:true,status:"confirmed",provider:"local"}],
  csv:"Номер;Дата игры;Время;Стоимость (коп.);Бронь;Оплата;Сверка;Чек;Тестовый провайдер\r\n" +
    [seat.number,seat.date,seat.start,paid.price,"Место подтверждено","Оплачено","Расхождение","Не выпускался","Симулятор клуба"].join(";")+"\r\n",
};
const sale = {kind:"sale",amount:paid.price,status:"confirmed",reason:null};
const part = {...sale,kind:"refund",amount:35001};
const receipts = { actor,...paid,documents:[sale,part,{...part,amount:15000,status:"unknown"}],
  total:{sale:paid.price,refunds:50001,verifiedSale:paid.price,verifiedRefunds:35001} };
const verified = {status:"verified",reserved:300,returned:50001,remainder:69699,
  pending:1,unknown:1,confirmed:2,declined:0};

export async function prepare(page) {
  const state = {refund:verified,reads:0};
  cases.set(page,state);
  await page.route("**/club/staff/data",route => route.fulfill({
    json:{actor,name:"Александра Константинова-Разумовская",view:"b".repeat(32)}
  }));
  await page.route("**/club/reports/data",route => {
    const body = route.request().postDataJSON();
    if (!body.cashNumber) return route.fulfill({json:report});
    assert.deepEqual(body,{actor,date:seat.date,start:seat.start,cashNumber:seat.number,includeRefunds:true});
    state.reads++;
    return route.fulfill({json:{...receipts,refund:state.refund}});
  });
}

export async function inspectStates(page,capture) {
  assert.equal(new URL(page.url()).pathname,"/club/reports");
  const state = cases.get(page);
  const table = page.locator('[data-club-report="finance"]');
  await table.getByText("После полных возвратов",{exact:true}).waitFor();
  await table.getByText("Полные возвраты",{exact:true}).waitFor();
  const toggle = table.getByRole("button",{name:"Чеки по записи "+seat.number,exact:true});
  const region = table.getByRole("region",{name:"Возвраты по записи "+seat.number});
  const panel = table.locator("td[colspan]");
  const close = async () => {
    await toggle.press("Enter");
    await panel.waitFor({state:"detached"});
    assert.equal(await toggle.getAttribute("aria-expanded"),"false");
    assert.ok(await toggle.evaluate(el => el === document.activeElement));
  };
  const amounts = async () => {
    await region.getByText("Остаток",{exact:true}).waitFor();
    assert.deepEqual((await region.locator("dd").allTextContents()).map(s => s.replace(/\s/g,"")),
      ["500,01₽","3₽","696,99₽"]);
    assert.match(await region.innerText(),/Без ответа · 1/);
    assert.match(await panel.innerText(),/350,01\s*₽ из 500,01\s*₽/);
    assert.ok(await region.evaluate(el => el.scrollWidth <= el.clientWidth+1));
  };
  await toggle.press("Enter");
  await amounts();
  assert.equal(await toggle.getAttribute("aria-expanded"),"true");
  await capture("verified");
  await close();

  state.refund = {...verified,remainder:69700};
  await toggle.press("Enter");
  await panel.getByText(/Не удалось сверить остаток/).waitFor();
  assert.equal(await region.count(),0);
  await capture("error");
  state.refund = verified;
  await panel.getByRole("button",{name:"Повторить загрузку чеков по записи "+seat.number}).press("Enter");
  await amounts();
  assert.ok(await panel.locator("p[aria-live]").evaluate(el => el === document.activeElement && el.matches(":focus-visible")));
  await capture("recovered");
  for (const [status,message] of [["balance","Суммы заявок"],["events","подтверждения по каждому"],
    ["payment","исходный платёж"],["unsupported","обновите учебный клуб"]]) {
    await close();
    state.refund = {status};
    await toggle.press("Enter");
    await region.getByText(message).waitFor();
    assert.equal(await region.locator("dd").count(),0);
    assert.equal(await panel.locator("li").count(),3);
    await capture(status === "unsupported" ? "legacy" : status);
  }
  await close();
  assert.equal(state.reads,requiredStates.length);
}
