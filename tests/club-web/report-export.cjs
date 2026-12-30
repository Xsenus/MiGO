// Fresh synthetic staff club. A saved CSV must match the reviewed, still-authorized report.
const { chromium, webkit, expect } = require("@playwright/test");
const { AxeBuilder } = require("@axe-core/playwright");
const { readFileSync } = require("node:fs");
const path = require("node:path");
const assert = require("node:assert/strict");
const port = process.env.CLUB_TEST_PORT;
assert.match(port,/^[1-9]\d{0,4}$/);
const base = "http://127.0.0.1:" + port + "/club/staff";
const source = readFileSync(process.env.CLUB_TEST_CODES,"utf8").replaceAll("\r\n","\n");
assert(source.startsWith("MiGO · " + base + "\n"));
const codes = source.match(/^[a-f0-9]{24}$/gm);
assert.equal(codes?.length,8);
const button = (page, name) => page.getByRole("button",{name,exact:true});

// A transport can finish after cancellation. Complete both reads explicitly,
// including the discarded one, instead of relying on network timing.
async function deferredReports(page) {
  await page.evaluate(() => {
    const original = window.fetch;
    window.reportReads = [];
    window.restoreReports = () => {
      window.fetch = original;
      for (const read of window.reportReads) read.resolve(Response.json({error:"unavailable"},{status:503}));
      delete window.reportReads;
      delete window.restoreReports;
    };
    window.fetch = (url,options) => {
      if (url !== "/club/reports/data") return original(url,options);
      const {actor,date,start,cashNumber,cashReview,cashFilter,reasonFilter,discrepanciesOnly,after,issueNumber} = JSON.parse(options.body);
      return new Promise(resolve => {
        window.reportReads.push({actor,date,start,cashNumber,cashReview,cashFilter,reasonFilter,discrepanciesOnly,after,issueNumber,signal:options.signal,resolve});
      });
    };
  });
  const reply = (index,data) => page.evaluate(async ({index,data}) => {
    const read = window.reportReads[index];
    read.resolve(Response.json(data ?? {error:"unavailable"},{status:data ? 200 : 503}));
    await new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(resolve)));
  },{index,data});
  return {reply, restore: () => page.evaluate(() => window.restoreReports())};
}

async function lateDayReplies(owner,first,second) {
  const date = owner.locator("select[name=date]");
  const table = owner.getByRole("table",{name:"Загрузка по дням и кортам"});
  const save = button(owner,"Скачать CSV");
  const status = owner.getByRole("status");
  const {reply,restore} = await deferredReports(owner);
  const reads = () => owner.evaluate(() => window.reportReads.map(r => [r.actor,r.date,r.signal.aborted]));
  async function check(message,ready) {
    await expect(date).toHaveValue(second.date);
    await expect(status).toContainText(message);
    if (ready) {
      await expect(table.locator("tbody tr")).toHaveCount(3);
      await expect(table.locator('time[datetime="'+second.date+'"]')).toHaveCount(3);
      await expect(save).toBeEnabled();
    } else {
      await expect(table).toHaveCount(0);
      await expect(save).toBeDisabled();
    }
  }
  try {
    for (const oldLast of [true,false]) for (const oldFailed of [true,false]) for (const failed of [true,false]) {
      await owner.evaluate(() => { window.reportReads = []; });
      await date.focus();
      await date.selectOption(first.date);
      await expect.poll(reads).toEqual([["owner",first.date,false]]);
      await date.selectOption(second.date);
      const expected = [["owner",first.date,true],["owner",second.date,false]];
      await expect.poll(reads).toEqual(expected);
      await check("Загружаем отчёт",false);
      const finishOld = () => reply(0,oldFailed ? null : first);
      if (!oldLast) {
        await finishOld();
        await check("Загружаем отчёт",false);
      }
      await reply(1,failed ? null : second);
      const message = failed ? "Не удалось получить отчёт" : "Отчёт обновлён";
      await check(message,!failed);
      if (oldLast) {
        await finishOld();
        await check(message,!failed);
      }
      await expect(date).toBeFocused();
      assert.deepEqual(await reads(),expected);
      if (failed) {
        await owner.keyboard.press("Tab");
        await expect(button(owner,"Повторить")).toBeFocused();
        await owner.keyboard.press("Enter");
        await expect.poll(reads).toEqual([...expected.slice(0,1),["owner",second.date,true],["owner",second.date,false]]);
        await reply(2,second);
        await check("Отчёт обновлён",true);
        await expect(button(owner,"Обновить")).toBeFocused();
      }
    }
  } finally { await restore(); }
}

async function checkPages(page, original, changed, files) {
  const endpoint = "**/club/reports/data";
  const send = async (json, status=200) => page.route(endpoint, route => route.fulfill({status,json}), {times:1});
  const save = button(page,"Скачать часть");
  const status = page.getByRole("status");
  const part = page.getByRole("navigation",{name:"Части отчёта",exact:true});
  const rows = page.locator("[data-club-report=finance] tbody tr");
  const booking = changed.rows[0];
  const numbers = Array.from({length:501},(_,i) => "MG-"+String(i+1).padStart(4,"0"));
  function result(items, after, more) {
    const total = booking.price * items.length;
    return {...changed, rows:items.map(number=>({...booking,number})),
      total:{...changed.total,collected:total,net:total},
      page:{after,last:booking.date+"T10:00/"+items.at(-1),more},
      csv:original.csv+items.map(n=>changed.csv.slice(original.csv.length).replace("MG-0001",n)).join("")};
  }
  const first = result(numbers.slice(0,500),"",true);
  const last = result(numbers.slice(500),first.page.last,false);
  await send({error:"limit"},413);
  await button(page,"Обновить").press("Enter");
  await expect(status).toContainText("Больше 500 строк");
  await send({...first,page:{...first.page,more:false}});
  await button(page,"Открыть по частям").press("Enter");
  async function checkBoundary(heading) {
    await expect(part.getByRole("heading")).toHaveText(heading);
    await expect(rows).toHaveCount(500);
    await expect(rows.first()).toContainText("MG-0001");
    await expect(rows.last()).toContainText("MG-0500");
    assert.equal(files.length,0);
  }
  await checkBoundary("Часть 1 · последняя");
  await expect(save).toBeEnabled();
  await expect(part.getByRole("button",{name:"Следующая"})).toBeDisabled();
  // The same 500 rows now have a successor. Review the new boundary before saving.
  await send(first);
  await save.press("Enter");
  await expect(status).toContainText("нажмите «Скачать часть» ещё раз");
  await expect(part.getByRole("button",{name:"Следующая"})).toBeEnabled();
  await checkBoundary("Часть 1");

  // Finish the old export after loading the new part, even if the request
  // has been cancelled. The old reply must not publish a file or move focus.
  const {reply,restore} = await deferredReports(page);
  try {
    const reads = () => page.evaluate(() => window.reportReads.map(r => [r.after,r.signal.aborted]));
    await save.press("Enter");
    await expect.poll(reads).toEqual([["",false]]);
    await expect(status).toContainText("Проверяем доступ");
    await part.getByRole("button",{name:"Следующая"}).press("Enter");
    await expect.poll(reads).toEqual([["",true],[first.page.last,false]]);
    await reply(1,last);
    async function checkLast() {
      await expect(part.getByRole("heading")).toHaveText("Часть 2 · последняя");
      await expect(rows).toHaveCount(1);
      await expect(rows.first()).toContainText("MG-0501");
      await expect(status).toContainText("Отчёт обновлён");
      await expect(save).toBeEnabled();
      await expect(button(page,"Обновить")).toBeFocused();
      assert.equal(files.length,0);
    }
    await checkLast();
    await reply(0,first);
    await checkLast();
    assert.deepEqual(await reads(),[["",true],[first.page.last,false]]);

    // Check the reverse trip too. A pending single-row download cannot
    // survive a return to the first 500 rows.
    await save.press("Enter");
    await expect.poll(async () => (await reads()).slice(2)).toEqual([[first.page.last,false]]);
    await part.getByRole("button",{name:"Предыдущая"}).press("Enter");
    await expect.poll(async () => (await reads()).slice(2)).toEqual([[first.page.last,true],["",false]]);
    await reply(3,first);
    async function checkFirst() {
      await checkBoundary("Часть 1");
      await expect(status).toContainText("Отчёт обновлён");
      await expect(button(page,"Обновить")).toBeFocused();
      await expect(save).toBeEnabled();
    }
    await checkFirst();
    await reply(2,last);
    await checkFirst();
    await part.getByRole("button",{name:"Следующая"}).press("Enter");
    await expect.poll(async () => (await reads()).slice(4)).toEqual([[first.page.last,false]]);
    await reply(4,last);
    await checkLast();
  } finally { await restore(); }
  await expect(part.getByRole("button",{name:"Следующая"})).toBeDisabled();
  let request;
  await page.route(endpoint, route => {
    request = route.request().postDataJSON();
    return route.fulfill({json:first});
  },{times:1});
  await save.press("Enter");
  await expect(status).toContainText("неполны");
  assert.deepEqual(request,{actor:"finance",date:null,after:first.page.last});
  await expect(save).toBeDisabled();
  await expect(rows).toHaveCount(0);
  await send(last);
  await button(page,"Повторить").press("Enter");
  await expect(rows).toHaveCount(1);
  await checkReceiptPages(page,first,last);
  await checkReceiptSearch(page,first,last);
  await checkPaymentSearch(page,first,last);
  await button(page,"Весь период").press("Enter");
  await expect(part).toHaveCount(0);
  await expect(button(page,"Скачать CSV")).toBeEnabled();
  console.log("Finance pages: 500+1, late export ignored, cursor rechecked, wrong CSV blocked, retry and week OK");
}

async function checkSearchDate(page, original, changed) {
  const section = page.locator("[data-club-report=cash]");
  const date = page.locator("select[name=date]");
  const {reply,restore} = await deferredReports(page);
  try {
    const reads = () => page.evaluate(() => window.reportReads.map(r =>
      [r.date, r.cashFilter, r.after, r.signal.aborted]));
    const other = changed.days[3];
    const zero = {sale:0,refunds:0,verifiedSale:0,verifiedRefunds:0,confirmed:0,pending:0,unknown:0,declined:0,flagged:0};
    const day = {actor:"finance",date:other,days:changed.days,page:{after:"",last:null,more:false},
      cashFilter:"issues",rows:[],total:zero};
    await button(page,"Сверка чеков").press("Enter");
    await expect.poll(reads).toEqual([[null,undefined,undefined,false]]);
    await page.evaluate(() => window.reportReads[0].resolve(Response.json({error:"limit"},{status:413})));
    await button(page,"Найти чеки к разбору").press("Enter");
    await expect.poll(async () => (await reads()).at(-1)).toEqual([null,"issues","",false]);
    await expect(page.getByRole("status")).toContainText("Ищем чеки");
    await date.focus();
    await date.selectOption(other);
    await expect.poll(async () => (await reads()).slice(1)).toEqual([[null,"issues","",true],[other,"issues","",false]]);
    await reply(2,day);
    await expect(section).toContainText("За выбранный период совпадений нет");
    const row = changed.rows[0], cash = {...zero,sale:row.price,declined:1};
    await reply(1,{...day,date:null,rows:[{...row,cash}],total:cash,
      page:{...day.page,last:row.date+"T"+row.start+"/"+row.number}});
    await expect(date).toBeFocused();
    await expect(date).toHaveValue(other);
    await expect(section).toContainText("За выбранный период совпадений нет");
    await expect(section.locator("tbody")).toHaveCount(0);
    await expect(button(page,"К исходной части")).toHaveCount(0);
    await button(page,"К платежам").press("Enter");
    await expect.poll(async () => (await reads()).at(-1)).toEqual([other,undefined,undefined,false]);
    await reply(3,{...original,date:other});
    await expect(button(page,"Скачать CSV")).toBeEnabled();
    await date.selectOption("");
    await expect.poll(async () => (await reads()).at(-1)).toEqual([null,undefined,undefined,false]);
    await reply(4,original);
    await expect(button(page,"Скачать CSV")).toBeEnabled();
  } finally { await restore(); }
  console.log("Cash search date: limit, cancelled week, empty day and return to unfiltered payments OK");
}

async function checkPaymentSearch(page, first, last) {
  const part = page.getByRole("navigation",{name:"Части отчёта",exact:true});
  const data = page.locator("[data-club-report=discrepancies]");
  const mode = page.locator("select[name=reasonFilter]");
  const open = button(page,"Найти расхождения за период");
  const refresh = button(page,"Обновить");
  const date = page.locator("select[name=date]");
  const {reply,restore} = await deferredReports(page);
  const calls = () => page.evaluate(() => window.reportReads.map(r =>
    [r.date,r.discrepanciesOnly,r.reasonFilter,r.after,r.cashReview]));
  const expected = [];
  async function requested(after,reasonFilter,day=null) {
    expected.push([day,reasonFilter ? true : undefined,reasonFilter,after,undefined]);
    await expect.poll(calls).toEqual(expected);
    return expected.length-1;
  }
  const cursor = first.rows[49].date+"T10:00/"+first.rows[49].number;
  const matches = (items,after,end,more,checkedRows) => ({
    actor:"finance",date:null,days:first.days,page:{after,last:end,more},reasonFilter:"all",
    rows:items.map(({number,date,start,seat,status,payment}) =>
      ({number,date,start,seat,status,payment,reason:"missing_order"})),
    total:{checkedRows,discrepancies:items.length,byReason:{missing_order:items.length}},
  });
  const start = matches(first.rows.slice(0,50),"",cursor,true,50);
  const tail = matches(last.rows,cursor,last.page.last,false,451);
  const next = button(part,"Следующая");
  try {
    // An ordinary part without discrepancies must still let us search the whole period.
    await open.press("Enter");
    await reply(await requested("","all"),start);
    await expect(data.locator("tbody tr")).toHaveCount(50);
    await expect(button(page,"Скачать часть")).toHaveCount(0);
    await next.press("Enter");
    await reply(await requested(cursor,"all"),null);
    await expect(data).toHaveCount(0);
    await expect(button(page,"Повторить")).toBeFocused();
    await button(page,"Повторить").press("Enter");
    await reply(await requested(cursor,"all"),tail);
    await expect(refresh).toBeFocused();
    await expect(data).toContainText("MG-0501");
    await expect(page.getByRole("status")).toContainText(/451.*Совпадений.*1/);
    await button(part,"К исходной части").press("Enter");
    await reply(await requested(first.page.last),last);
    await expect(button(page,"Скачать часть")).toBeEnabled();
    await expect(part.getByRole("heading")).toHaveText("Часть 2 · последняя");
    await expect(refresh).toBeFocused();

    await open.press("Enter");
    await reply(await requested("","all"),start);
    await mode.focus();
    await mode.selectOption("seat_log");
    const late = await requested("","seat_log");
    await date.focus();
    const day = first.days[3];
    await date.selectOption(day);
    const current = await requested("","seat_log",day);
    await expect.poll(() => page.evaluate(i => window.reportReads[i].signal.aborted,late)).toBe(true);
    const empty = {actor:"finance",date:day,days:first.days,reasonFilter:"seat_log",
      page:{after:"",last:null,more:false},total:{checkedRows:1503,discrepancies:0,byReason:{}},rows:[]};
    await reply(current,empty);
    await expect(data).toContainText("По этой причине расхождений нет");
    await reply(late,{...empty,date:null,total:{...empty.total,checkedRows:0}});
    await expect(data).toContainText("По этой причине расхождений нет");
    await expect(date).toBeFocused();
    await expect(mode).toHaveValue("seat_log");
    await expect(button(part,"К исходной части")).toHaveCount(0);
    await date.selectOption("");
    await reply(await requested("","seat_log"),{...empty,date:null});
    await button(part,"К платежам").press("Enter");
    const currentWeek = await requested(undefined,undefined);
    await page.evaluate(i => window.reportReads[i].resolve(Response.json({error:"limit"},{status:413})),currentWeek);
    await expect(open).toBeVisible();
    await button(page,"Открыть по частям").press("Enter");
    await reply(await requested(""),first);
    await expect(button(page,"Скачать часть")).toBeEnabled();
    assert.deepEqual(await calls(),expected);
  } finally { await restore(); }
  console.log("Payment search UI: second-page failure, retry, payment boundary restored and stale week ignored OK");
}

async function checkReceiptSearch(page, first, last) {
  const part = page.getByRole("navigation",{name:"Части отчёта",exact:true});
  const data = page.locator("[data-club-report=cash]");
  const local = data.locator("select[name=receipts]");
  const mode = page.locator("select[name=cashFilter]");
  const date = page.locator("select[name=date]");
  const refresh = button(page,"Обновить");
  const pending = {sale:120000,refunds:0,verifiedSale:0,verifiedRefunds:0,
    confirmed:0,pending:1,unknown:0,declined:0,flagged:0};
  const disputed = {...pending,pending:0,flagged:1};
  const record = last.rows[0];
  const snapshot = (items,cash,page,filter) => ({
    actor:"finance",date:null,days:first.days,page,cashFilter:filter,
    rows:items.map(row=>({...row,cash})),
    total:Object.fromEntries(Object.entries(cash).map(([k,v])=>[k,v*items.length])),
  });
  const start = snapshot(first.rows,pending,first.page);
  const end = snapshot(last.rows,disputed,last.page);
  const found = snapshot(last.rows,disputed,{...last.page,after:""},"issues");
  const {reply,restore} = await deferredReports(page);
  const calls = () => page.evaluate(() => window.reportReads.map(r =>
    [r.date,r.cashReview,r.cashFilter,r.after,r.cashNumber]));
  const expected = [];
  async function requested(after, cashFilter, day=null, cashNumber) {
    expected.push([day,cashNumber ? undefined : true,cashFilter,after,cashNumber]);
    await expect.poll(calls).toEqual(expected);
    return expected.length-1;
  }
  async function card() {
    const toggle = button(page,"Чеки по записи MG-0501");
    await toggle.press("Enter");
    await reply(await requested(undefined,undefined,record.date,record.number),{
      actor:"finance",number:record.number,date:record.date,start:record.start,matched:true,price:120000,payment:"paid",
      documents:[{kind:"sale",amount:120000,status:"confirmed",reason:"conflict"}],
      total:{sale:120000,refunds:0,verifiedSale:0,verifiedRefunds:0},
    });
    await expect(toggle).toHaveAttribute("aria-expanded","true");
    await expect(data.locator("td[colspan]")).toContainText("Получены разные итоговые статусы.");
    await toggle.press("Enter");
    await expect(toggle).toHaveAttribute("aria-expanded","false");
    await expect(data.locator("td[colspan]")).toHaveCount(0);
    await expect(toggle).toBeFocused();
    await expect(date).toHaveValue("");
    await expect(data.locator("dd").first()).toHaveText("1");
    await expect(data.locator("dd").nth(1)).toHaveText("0");
    assert.deepEqual(await calls(),expected);
  }
  try {
    await button(page,"Сверка чеков").press("Enter");
    await reply(await requested(first.page.last),end);
    await local.selectOption("issues");
    await card();
    await expect(local).toHaveValue("issues");
    await expect(part.getByRole("heading")).toHaveText("Часть 2 · последняя");
    await button(part,"Предыдущая").press("Enter");
    await reply(await requested(""),start);
    await expect(data).toContainText("0 из 500");
    await button(page,"Найти за весь период").press("Enter");
    await reply(await requested("","issues"),{...found,cashFilter:"pending"});
    await expect(data).toHaveCount(0);
    await expect(page.getByRole("status")).toContainText("неполны");
    await button(page,"Повторить").press("Enter");
    await reply(await requested("","issues"),found);
    await expect(refresh).toBeFocused();
    await expect(mode).toHaveValue("issues");
    await card();
    await expect(mode).toHaveValue("issues");
    // 50 matches, then a different record. Keep the search boundary out of payments.
    await mode.selectOption("pending");
    const rows = first.rows.slice(0,50);
    const cursor = record.date+"T10:00/"+rows.at(-1).number;
    await reply(await requested("","pending"),snapshot(rows,pending,{after:"",last:cursor,more:true},"pending"));
    await expect(data.locator("tbody")).toHaveCount(50);
    await button(part,"Следующая").press("Enter");
    await reply(await requested(cursor,"pending"),snapshot(last.rows,pending,{...last.page,after:cursor},"pending"));
    await expect(data).toContainText("MG-0501");
    await expect(part.getByRole("heading")).toHaveText("Результаты поиска · часть 2 · последняя");
    await button(part,"К исходной части").press("Enter");
    await reply(await requested(""),start);
    await expect(local).toHaveValue("issues");
    await expect(data).toContainText("0 из 500");
    await button(part,"Следующая").press("Enter");
    await reply(await requested(first.page.last),end);
    await button(page,"К платежам").press("Enter");
    await expect.poll(() => page.evaluate(() => window.reportReads.at(-1).after)).toBe(first.page.last);
    await reply(expected.length,last);
    await expect(button(page,"Скачать часть")).toBeEnabled();
  } finally { await restore(); }
  console.log("Cash search: 500+1, focused details, wrong filter and retry, 50+1 results and original page OK");
}

async function checkReceiptPages(page, first, last) {
  const part = page.getByRole("navigation",{name:"Части отчёта",exact:true});
  const section = page.locator("[data-club-report=cash]");
  const filter = section.locator("select[name=receipts]");
  const reload = button(page,"Обновить");
  const pending = {sale:120000,refunds:0,verifiedSale:0,verifiedRefunds:0,
    confirmed:0,pending:1,unknown:0,declined:0,flagged:0};
  const failed = {...pending,pending:0,declined:1};
  const receipts = ({actor,date,days,page,rows},cash) => ({actor,date,days,page,
    rows:rows.map(row=>({...row,cash})),
    total:{...cash,sale:cash.sale*rows.length,pending:cash.pending*rows.length}});
  const {reply,restore} = await deferredReports(page);
  const reads = () => page.evaluate(() => window.reportReads.map(r => [!!r.cashReview,r.after]));
  try {
    await button(page,"Сверка чеков").press("Enter");
    const requests = [[true,first.page.last]];
    await expect.poll(reads).toEqual(requests);
    await reply(0,receipts(last,failed));
    await filter.selectOption("issues");
    await expect(section.locator("tbody")).toHaveCount(1);
    await expect(section).toContainText("MG-0501");
    await expect(section.locator("dd").first()).toHaveText("1");
    await button(part,"Предыдущая").press("Enter");
    requests.push([true,""]);
    await expect.poll(reads).toEqual(requests);
    await expect(section).toHaveCount(0);
    await reply(1,receipts(first,pending));
    await expect(filter).toHaveValue("issues");
    await expect(section.locator("tbody")).toHaveCount(0);
    await expect(section).toContainText("0 из 500");
    await expect(section.locator("dd").first()).toHaveText("0");
    await expect(section.locator("dd").nth(1)).toHaveText("500");
    await expect(button(page,"Скачать часть")).toHaveCount(0);
    await expect(reload).toBeFocused();
    await button(part,"Следующая").press("Enter");
    requests.push([true,first.page.last]);
    await expect.poll(reads).toEqual(requests);
    await reply(2,receipts(first,pending));
    await expect(section).toHaveCount(0);
    await expect(page.getByRole("status")).toContainText("неполны");
    await button(page,"Повторить").press("Enter");
    requests.push([true,first.page.last]);
    await expect.poll(reads).toEqual(requests);
    await reply(3,receipts(last,failed));
    await expect(filter).toHaveValue("issues");
    await expect(section).toContainText("MG-0501");
    await expect(reload).toBeFocused();
    const open = button(page,"Сверка чеков"), back = button(page,"К платежам");
    const save = button(page,"Скачать часть");
    const payments = page.locator("[data-club-report=finance] tbody tr");
    async function checkPayments() {
      await expect(part.getByRole("heading")).toHaveText("Часть 2 · последняя");
      await expect(payments).toHaveCount(1);
      await expect(payments).toContainText("MG-0501");
      await expect(section).toHaveCount(0);
      await expect(save).toBeEnabled();
      await expect(open).toBeFocused();
      assert.deepEqual(await reads(),requests);
    }
    // Leave the second part during refresh. Its cancelled reply must not
    // replace the payment rows or steal focus from the report switch.
    await reload.press("Enter");
    requests.push([true,first.page.last]);
    await expect.poll(reads).toEqual(requests);
    await back.press("Enter");
    requests.push([false,first.page.last]);
    await expect.poll(reads).toEqual(requests);
    await expect.poll(() => page.evaluate(() => window.reportReads[4].signal.aborted)).toBe(true);
    await reply(5,last);
    await checkPayments();
    await reply(4,receipts(last,failed));
    await checkPayments();

    // Re-enter on the same part with a pending receipt. The previous
    // issues-only filter would hide it if the switch failed to reset it.
    await open.press("Enter");
    requests.push([true,first.page.last]);
    await expect.poll(reads).toEqual(requests);
    await reply(6,receipts(last,pending));
    await expect(part.getByRole("heading")).toHaveText("Часть 2 · последняя");
    await expect(filter).toHaveValue("all");
    await expect(section).toContainText("1 из 1");
    await expect(section.locator("tbody")).toContainText("MG-0501");
    await expect(section.locator("dd").nth(1)).toHaveText("1");
    await expect(back).toBeFocused();
    await expect(save).toHaveCount(0);
    await back.press("Enter");
    requests.push([false,first.page.last]);
    await expect.poll(reads).toEqual(requests);
    await reply(7,last);
    await checkPayments();
  } finally { await restore(); }
  console.log("Cash pages: 500 pending plus 1 declined, empty filter, wrong boundary, retry, late refresh and re-entry OK");
}

async function checkCash(page, report) {
  const endpoint = "**/club/reports/data";
  const send = (json,status=200) => page.route(endpoint, route => route.fulfill({json,status}), {times:1});
  await send(report);
  await button(page,"Обновить").press("Enter");
  const section = page.locator("[data-club-report=finance]");
  const toggle = button(page,"Чеки по записи MG-0001");
  const panel = section.locator("td[colspan]");
  const message = panel.locator("[aria-live]");
  const request = {actor:"finance",date:report.rows[0].date,start:"10:00",cashNumber:"MG-0001",includeRefunds:true};
  const data = {actor:"finance",date:request.date,start:request.start,number:request.cashNumber,matched:true,
    payment:"paid",price:120000,documents:[{kind:"sale",amount:120000,status:"confirmed",reason:null},
      {kind:"refund",amount:35001,status:"unknown",reason:null}],
    total:{sale:120000,verifiedSale:120000,refunds:35001,verifiedRefunds:0}};
  await expect(toggle).toBeVisible();
  await send({error:"unavailable"},503);
  await toggle.press("Enter");
  await expect(message).toHaveText("Не удалось загрузить чеки.");
  await expect(toggle).toBeFocused();
  await page.keyboard.press("Tab");
  const retry = panel.getByRole("button",{name:/Повторить/});
  await expect(retry).toBeFocused();
  await send(data);
  const read = page.waitForRequest(r => r.url().endsWith("/reports/data"));
  await retry.press("Enter");
  assert.deepEqual((await read).postDataJSON(),request);
  await expect(panel.locator("li")).toHaveCount(2);
  await expect(panel).toContainText("350,01");
  await expect(panel).toContainText("Результат неизвестен");
  await expect(message).toBeFocused();
  await toggle.press("Enter");
  await expect(panel).toHaveCount(0);
  await send({...data,number:"OP-0001-1"});
  await toggle.press("Enter");
  await expect(message).toHaveText("Не удалось сверить суммы чеков.");
  await expect(panel.locator("li")).toHaveCount(0);
  await send({error:"denied"},403);
  await retry.press("Enter");
  await expect(section).toHaveCount(0);
  await expect(button(page,"Повторить")).toBeFocused();
  await expect(button(page,"Скачать CSV")).toBeDisabled();
  await send(report);
  await button(page,"Повторить").press("Enter");
  await expect(toggle).toHaveAttribute("aria-expanded","false");
  console.log("Cash UI: keyboard, retry, partial refund, stale response, denied read and focus OK");
}

async function checkCashPair(page, report) {
  const first = report.rows[0];
  const second = {...first, number:"MG-0002", start:"11:00", price:80123};
  const pair = {...report, rows:[first,second], total:{...report.total,collected:200123,net:200123},
    csv:report.csv+"MG-0002;"+second.date+";11:00;80123;Подтверждена;Оплачено;Совпадает;Не выпускался;Симулятор клуба\r\n"};
  await page.route("**/club/reports/data", route => route.fulfill({json:pair}), {times:1});
  await button(page,"Обновить").press("Enter");
  const table = page.locator("[data-club-report=finance]");
  const panel = row => table.locator("tbody").filter({has:page.getByText("№ "+row.number,{exact:true})})
    .locator("td[colspan]");
  const toggle = row => button(page,"Чеки по записи "+row.number);
  const a = panel(first), b = panel(second);
  const focus = b.locator("[aria-live]");
  const money = new Intl.NumberFormat("ru-RU",{style:"currency",currency:"RUB",
    minimumFractionDigits:0,maximumFractionDigits:2});
  const amount = n => money.format(n/100);
  const result = ({number,date,start,price},refund=0) => ({
    actor:"finance",number,date,start,price,payment:"paid",matched:true,
    documents:[{kind:"sale",amount:price,status:"confirmed",reason:null},
      ...(refund ? [{kind:"refund",amount:refund,status:"unknown",reason:null}] : [])],
    total:{sale:price,refunds:refund,verifiedSale:price,verifiedRefunds:0},
  });
  const reads = () => page.evaluate(() => window.reportReads.map(r => [r.actor,r.date,r.start,r.cashNumber]));
  const key = row => ["finance",row.date,row.start,row.number];
  async function checkSecond() {
    await expect(b.locator("ol")).toHaveAccessibleName("Чеки по записи "+second.number);
    await expect(b.locator("li")).toHaveCount(1);
    await expect(b.locator("div > strong")).toHaveText(amount(80123)+" из "+amount(80123));
    await expect(b).not.toContainText(amount(120000));
    await expect(focus).toBeFocused();
  }
  await expect(toggle(second)).toBeVisible();
  const {reply,restore} = await deferredReports(page);
  try {
    await toggle(first).press("Enter");
    await expect(a).toHaveText("Загружаем чеки…");
    await expect(toggle(first)).toBeFocused();
    await expect.poll(reads).toEqual([key(first)]);
    await page.keyboard.press("Tab");
    await expect(toggle(second)).toBeFocused();
    await page.keyboard.press("Enter");
    await expect.poll(reads).toEqual([key(first),key(second)]);
    await reply(1,null);
    await expect(focus).toHaveText("Не удалось загрузить чеки.");
    await expect(a).toHaveText("Загружаем чеки…");
    await expect(toggle(second)).toBeFocused();
    await page.keyboard.press("Tab");
    await expect(b.getByRole("button",{name:/Повторить/})).toBeFocused();
    await page.keyboard.press("Enter");
    const expected = [key(first),key(second),key(second)];
    await expect.poll(reads).toEqual(expected);
    await expect(focus).toBeFocused();
    await reply(2,result(second));
    await checkSecond();
    await expect(a.locator("li")).toHaveCount(0);
    await reply(0,result(first,35001));
    await expect(a.locator("li")).toHaveCount(2);
    await expect(a.locator("li").last()).toContainText("Результат неизвестен");
    await expect(a.locator("div > strong")).toHaveText([
      amount(120000)+" из "+amount(120000),amount(0)+" из "+amount(35001)]);
    await checkSecond();
    for (const row of [first,second]) await expect(toggle(row)).toHaveAttribute("aria-expanded","true");
    assert.deepEqual(await reads(),expected);
  } finally { await restore(); }
  console.log("Cash pair: three reads, second panel retried first, separate totals and keyboard focus OK");
  // Keep the second row open while the first is closed and reopened. A late
  // result from the unmounted panel must never attach to its replacement.
  for (const row of [first,second]) await toggle(row).press("Enter");
  const reopen = await deferredReports(page);
  try {
    await toggle(first).press("Enter");
    await expect(a).toHaveText("Загружаем чеки…");
    await page.keyboard.press("Tab");
    await expect(toggle(second)).toBeFocused();
    await page.keyboard.press("Enter");
    await expect.poll(reads).toEqual([key(first),key(second)]);
    await reopen.reply(1,result(second));
    await expect(b.locator("li")).toHaveCount(1);
    await page.keyboard.press("Shift+Tab");
    await expect(toggle(first)).toBeFocused();
    await page.keyboard.press("Enter");
    await expect(toggle(first)).toHaveAttribute("aria-expanded","false");
    await expect(a).toHaveCount(0);
    await expect(b.locator("div > strong")).toHaveText(amount(80123)+" из "+amount(80123));
    await expect.poll(() => page.evaluate(() => window.reportReads[0].signal.aborted)).toBe(true);
    await page.keyboard.press("Enter");
    const expected = [key(first),key(second),key(first)];
    await expect.poll(reads).toEqual(expected);
    await expect(a).toHaveText("Загружаем чеки…");
    await page.keyboard.press("Tab");
    for (const [index,refund] of [[2,0],[0,35001]]) {
      await reopen.reply(index,result(first,refund));
      await expect(a.locator("li")).toHaveCount(1);
      await expect(a.locator("div > strong")).toHaveText(amount(120000)+" из "+amount(120000));
      await expect(a).not.toContainText(amount(35001));
      await expect(b.locator("li")).toHaveCount(1);
      await expect(b.locator("div > strong")).toHaveText(amount(80123)+" из "+amount(80123));
      for (const row of [first,second]) await expect(toggle(row)).toHaveAttribute("aria-expanded","true");
      await expect(toggle(second)).toBeFocused();
    }
    assert.deepEqual(await reads(),expected);
  } finally { await reopen.restore(); }
  console.log("Cash reopen: late first reply discarded, second panel, totals, focus and three reads OK");
}

async function checkCashReview(page, report) {
  const {actor,date,days} = report;
  const first = report.rows[0];
  const pending = {sale:120000,refunds:0,verifiedSale:0,verifiedRefunds:0,
    confirmed:0,pending:1,unknown:0,declined:0,flagged:0};
  const disputed = {...pending,pending:0,flagged:1};
  const review = {actor,date,days,rows:[{...first,cash:pending},
    {...first,number:"OP-0002-1",seat:true,cash:disputed}],total:{...pending,sale:240000,flagged:1}};
  const open = button(page,"Сверка чеков"), back = button(page,"К платежам");
  const section = page.locator("[data-club-report=cash]");
  const filter = section.locator("select[name=receipts]");
  const payment = page.locator("[data-club-report=finance]");
  const save = button(page,"Скачать CSV");
  const reads = () => page.evaluate(() => window.reportReads.map(r =>
    [r.actor,r.date,r.cashReview ?? false,r.cashNumber ?? null,r.signal.aborted]));
  const {reply,restore} = await deferredReports(page);
  try {
    await open.press("Enter");
    await expect.poll(reads).toEqual([[actor,date,true,null,false]]);
    await expect(back).toBeFocused();
    await expect(save).toHaveCount(0);
    await back.press("Enter");
    const switched = [[actor,date,true,null,true],[actor,date,false,null,false]];
    await expect.poll(reads).toEqual(switched);
    await reply(1,report);
    await expect(save).toBeEnabled();
    await reply(0,review);
    await expect(section).toHaveCount(0);
    await expect(payment.locator("tbody")).toHaveCount(1);
    await expect(open).toBeFocused();
    await open.press("Enter");
    await expect.poll(reads).toHaveLength(3);
    await reply(2,review);
    await expect(section.locator("tbody")).toHaveCount(2);
    await filter.focus();
    await filter.selectOption("issues");
    await expect(filter).toBeFocused();
    await expect(section.locator("tbody")).toHaveCount(1);
    await expect(section.locator("tbody")).toContainText("OP-0002-1");
    await expect(section.locator("dd").first()).toHaveText("1");
    const toggle = button(page,"Чеки по записи OP-0002-1");
    await toggle.press("Enter");
    await expect.poll(reads).toHaveLength(4);
    await filter.selectOption("pending");
    await expect(section.locator("tbody")).toContainText(first.number);
    await filter.selectOption("issues");
    await expect(toggle).toHaveAttribute("aria-expanded","false");
    await toggle.press("Enter");
    const item = [actor,first.date,false,"OP-0002-1"];
    await expect.poll(reads).toEqual([switched[0],[actor,date,false,null,true],
      [actor,date,true,null,false],[...item,true],[...item,false]]);
    const response = {actor,date:first.date,start:first.start,number:"OP-0002-1",price:first.price,
      payment:"paid",matched:true,documents:[{kind:"sale",amount:120000,status:"confirmed",reason:"reused"}],
      total:{sale:120000,refunds:0,verifiedSale:0,verifiedRefunds:0}};
    await reply(4,response);
    await expect(section.locator("li")).toContainText("с одним номером события");
    await reply(3,null);
    await expect(section.locator("li")).toContainText("с одним номером события");
    await expect(toggle).toBeFocused();
    await back.press("Enter");
    await expect.poll(reads).toHaveLength(6);
    await reply(5,report);
    await expect(save).toBeEnabled();
  } finally { await restore(); }
  console.log("Cash review UI: cancelled reads, filters, keyboard focus, reopened seat and separate CSV OK");
}

// Two equal prices must keep their original provider labels across a day change.
async function paymentLabels(page, empty, original) {
  const date = page.locator("select[name=date]");
  const rows = page.locator("[data-club-report=finance] tbody tr");
  const item = original.rows[0];
  const a = item.date, b = original.days[3];
  const second = {...item, number:"MG-0002", start:"11:00", provider:"tbank"};
  const pair = {...original, date:a, rows:[item,second],
    total:{...original.total,collected:240000,net:240000},
    csv:original.csv+original.csv.slice(empty.csv.length).replace(item.number,second.number)
      .replace(item.start,second.start).replace("Симулятор клуба","Т-Банк")};
  const {reply,restore} = await deferredReports(page);
  const reads = () => page.evaluate(() => window.reportReads.map(r=>r.date));
  const expected = [];
  async function pick(value, response) {
    await date.focus();
    await date.selectOption(value ?? "");
    expected.push(value);
    await expect.poll(reads).toEqual(expected);
    await expect(rows).toHaveCount(0);
    await reply(expected.length-1,response);
    await expect(date).toBeFocused();
    await expect(date).toHaveValue(value ?? "");
  }
  async function checkPair() {
    await expect(rows).toHaveCount(2);
    const byId = id => rows.filter({has:page.getByRole("rowheader",{name:"№ "+id,exact:true})});
    const one = byId(item.number), two = byId(second.number);
    await expect(one.locator("small")).toHaveText("· Симулятор клуба");
    await expect(two.locator("small")).toHaveText("· Т-Банк");
    await expect(one).not.toContainText("Т-Банк");
    await expect(two).not.toContainText("Симулятор клуба");
    for (const row of [one,two]) {
      await expect(row.locator("small")).toBeVisible();
      await expect(row.locator("td").nth(3)).toContainText("1 200 ₽",{useInnerText:true});
    }
    await expect(button(page,"Скачать CSV")).toBeEnabled();
  }
  try {
    await pick(a,pair);
    await checkPair();
    await pick(b,{...empty,date:b});
    await expect(page.getByRole("status")).toContainText("За этот период нет записей");
    await expect(rows).toHaveCount(0);
    await pick(a,pair);
    await checkPair();
    await pick(null,original);
    await expect(rows).toHaveCount(1);
    assert.deepEqual(await reads(),[a,b,a,null]);
  } finally { await restore(); }
  console.log("Payment labels: equal amounts, two distinct numbers and providers, empty day and return OK");
}

async function ownerCashDays(page, snapshot) {
  const date = page.locator("select[name=date]");
  const view = page.locator("[data-club-report=owner-summary]");
  const receipts = view.locator('dl[aria-label="Чеки за период"] dd');
  const status = page.getByRole("status");
  const {reply,restore} = await deferredReports(page);
  const reads = () => page.evaluate(() => window.reportReads.map(r=>[r.date,r.signal.aborted]));
  const a = snapshot.date, b = snapshot.days[3];
  const current = {...snapshot, total:{...snapshot.total,checkedBookings:2,checkedSeats:1},
    cash:{documents:3, confirmed:0, pending:1, unknown:0, declined:1, flagged:1}};
  try {
    await date.focus();
    await date.selectOption(b);
    await expect.poll(reads).toEqual([[b,false]]);
    await date.selectOption(a);
    await expect.poll(reads).toEqual([[b,true],[a,false]]);
    await expect(view).toHaveCount(0);
    await reply(1,current);
    await expect(view).toContainText("По платежам расхождений нет.");
    await expect(receipts).toHaveText(["2 из 3","1","0"]);
    await reply(0,{...snapshot,date:b});
    await expect(date).toHaveValue(a);
    await expect(date).toBeFocused();
    await expect(receipts).toHaveText(["2 из 3","1","0"]);
    await expect(status).toContainText("Чеков к разбору");
    await expect(view).toContainText("Спорных чеков — 1, отказов — 1");
    assert.deepEqual((await new AxeBuilder({page}).analyze()).violations.map(v=>v.id),[]);
    await button(page,"Обновить").press("Enter");
    await expect.poll(reads).toHaveLength(3);
    await expect(view).toHaveCount(0);
    await reply(2,{...current,cash:{...current.cash,documents:2}});
    await expect(status).toContainText("Данные отчёта неполны");
    await expect(view).toHaveCount(0);
    await button(page,"Повторить").press("Enter");
    await expect.poll(reads).toHaveLength(4);
    const {cash, ...legacy} = current;
    await reply(3,legacy);
    await expect(view).toContainText("В этой версии клуба сводка по чекам недоступна");
    await expect(receipts).toHaveCount(0);
    await expect(view).not.toContainText("2 из 3");
    await expect(button(page,"Обновить")).toBeFocused();
    await expect(button(page,"Скачать CSV")).toHaveCount(0);
    await expect(status).toContainText("Сводка по чекам недоступна.");

    // Missing data on a legacy site and a day with no documents are distinct.
    await date.focus();
    await date.selectOption(b);
    await expect.poll(reads).toEqual([[b,true],[a,true],[a,true],[a,true],[b,false]]);
    await expect(view).toHaveCount(0);
    await expect(status).toContainText("Загружаем отчёт");
    await reply(4,{...snapshot,date:b});
    await expect(view).toContainText("За этот период чеков нет.");
    await expect(view).not.toContainText("сводка по чекам недоступна");
    await expect(receipts).toHaveCount(0);
    await expect(status).toContainText("Чеков к разбору — 0 из 0");
    await expect(date).toBeFocused();

    await date.selectOption(a);
    const expected = [[b,true],[a,true],[a,true],[a,true],[b,true],[a,false]];
    await expect.poll(reads).toEqual(expected);
    await expect(view).toHaveCount(0);
    await expect(status).not.toContainText("Чеков к разбору");
    await reply(5,current);
    await expect(receipts).toHaveText(["2 из 3","1","0"]);
    await expect(view.locator('dl[aria-label="Платежи за период"] dd')).toHaveText(["0 из 3","0 из 2","0 из 1"]);
    await expect(status).toContainText("Чеков к разбору — 2 из 3");
    await expect(status).toContainText("Ждут ответа — 1");
    await expect(date).toHaveValue(a);
    await expect(date).toBeFocused();
    assert.deepEqual(await reads(),expected);
    console.log("Owner days: legacy to empty to current, counters, focus and live status OK");
  } finally { await restore(); }
  console.log("Owner cash UI: separate payment counts, stale day ignored, totals checked, legacy fallback OK");
}

async function scenario(engine, width) {
  const browser = await engine.launch(engine === chromium ? {channel:"chrome"} : {});
  try {
    const owner = await (await browser.newContext({viewport:{width,height:900},
      reducedMotion:width < 400 ? "reduce" : "no-preference"})).newPage();
    const page = await (await browser.newContext({viewport:{width,height:900},
      reducedMotion:width < 400 ? "reduce" : "no-preference"})).newPage();
    const errors = [];
    const files = [];
    page.on("pageerror", e => errors.push(e.name));
    page.on("download", item => files.push(item));
    for (const [tab,index] of [[owner,0],[page,6]]) {
      tab.setDefaultTimeout(7500);
      await tab.goto(base);
      await tab.getByLabel("Личный код").fill(codes[index]);
      await button(tab,"Войти").press("Enter");
      await button(tab,"Выйти").waitFor();
    }
    const save = button(page,"Скачать CSV");
    const reload = button(page,"Обновить");
    const data = page.locator("[data-club-report=finance]");
    const status = page.getByRole("status");
    const endpoint = "**/club/reports/data";
    const next = () => page.waitForResponse(r => r.url().endsWith("/reports/data"));
    async function audit(label) {
      assert(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth));
      if (process.env.CLUB_SCREENSHOTS)
        await page.screenshot({path:path.join(process.env.CLUB_SCREENSHOTS,"report-"+label+"-"+width+".png")});
      const {violations} = await new AxeBuilder({page}).analyze();
      assert.deepEqual(violations.map(v => [v.id,v.nodes.map(n => n.target)]),[],label);
    }

    const read = next();
    await page.getByRole("link",{name:"Сверка платежей"}).click();
    const original = await (await read).json();
    assert.equal(original.rows.length,0);
    await expect(save).toBeEnabled();
    await audit("empty");
    // On a fresh load with no dates a calendar replaces the week selector.
    const calendar = page.locator("input[name=date]");
    const filter = page.locator("select[name=date]");
    await page.route(endpoint, route => route.fulfill({status:413,json:{error:"limit"}}), {times:1});
    await page.reload();
    await expect(status).toContainText("Больше 500 строк");
    await calendar.focus();
    await calendar.fill(original.days[1]);
    await expect(filter).toHaveValue(original.days[1]);
    await expect(filter).toBeFocused();
    // WebKit can consume Tab while replacing the native date editor.
    // Wait for the focused selector to paint, then require exactly one Tab.
    await page.evaluate(() => new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(resolve))));
    await page.keyboard.press("Tab");
    await expect(page.locator("select[name=start]")).toBeFocused();
    await filter.selectOption("");
    await expect(save).toBeEnabled();
    await expect(page.locator("select[name=start]")).toHaveCount(0);
    for (const value of [undefined,null,"","  ","truncated",{}]) {
      await page.route(endpoint, route => route.fulfill({json:{...original,csv:value}}), {times:1});
      await reload.press("Enter");
      await expect(status).toContainText("CSV недоступен");
      await expect(data).toBeVisible();
      await expect(save).toBeDisabled();
      if (value === null) await audit("incomplete");
      await reload.press("Enter");
      await expect(save).toBeEnabled();
    }
    await page.route(endpoint, route => route.fulfill({json:{...original,csv:null}}), {times:1});
    await save.press("Enter");
    await expect(status).toContainText("CSV недоступен");
    await expect(reload).toBeFocused();
    await reload.press("Enter");
    await expect(save).toBeEnabled();

    for (const [label,reply] of [
      ["offline",{status:503,json:{error:"unavailable"}}],
      ["limit",{status:413,json:{error:"limit"}}],
      ["wrong-role",{json:{...original,actor:"owner"}}],
    ]) {
      await page.route(endpoint, route => route.fulfill(reply), {times:1});
      await save.press("Enter");
      const retry = button(page,"Повторить");
      await expect(retry).toBeFocused();
      await expect(save).toBeDisabled();
      await expect(data).toHaveCount(0);
      assert.equal(files.length,0);
      await audit(label);
      await retry.press("Enter");
      await expect(data).toBeVisible();
      await expect(save).toBeEnabled();
      await expect(reload).toBeFocused();
    }

    // A header with a different meaning still has the same number of columns.
    const wrongHeader = {...original, csv:original.csv.replace("Номер;", "Номер записи;")};
    await page.route(endpoint, route => route.fulfill({json:wrongHeader}), {times:1});
    await save.press("Enter");
    await expect(status).toContainText("CSV недоступен");
    await expect(reload).toBeFocused();
    await expect(save).toBeDisabled();
    await reload.press("Enter");
    await expect(save).toBeEnabled();

    // A changed but complete report requires another explicit confirmation.
    const date = original.days[2];
    const changed = {...original,
      rows:[{number:"MG-0001",date,start:"10:00",price:120000,status:"confirmed",
        payment:"paid",seat:false,matched:true,provider:"local"}],
      total:{...original.total,collected:120000,net:120000},
      csv:original.csv+"MG-0001;"+date+";10:00;120000;Подтверждена;Оплачено;Совпадает;Не выпускался;Симулятор клуба\r\n"};
    await checkPages(page, original, changed, files);
    await checkSearchDate(page, original, changed);
    await checkCash(page, changed);
    await checkCashPair(page, changed);
    await checkCashReview(page, changed);
    await paymentLabels(page,original,changed);
    assert.equal(files.length,0);
    // Load the reasons as an independent snapshot. A partial response must
    // remove both the old rows and the ability to save an unrelated CSV.
    const discrepancy = {...changed, rows:[{...changed.rows[0],matched:false}],
      total:{...changed.total,discrepancies:1},csv:changed.csv.replace(";Совпадает;", ";Расхождение;")};
    const reasons = {actor:"finance",date:null,days:original.days,
      total:{checkedRows:1,discrepancies:1,byReason:{missing_order:1}},
      rows:[{number:"MG-0001",date,start:"10:00",status:"confirmed",payment:"paid",seat:false,reason:"missing_order"}]};
    await page.route(endpoint, route => route.fulfill({json:discrepancy}), {times:1});
    await reload.press("Enter");
    await button(page,"Показать причины").waitFor();
    await expect(save).toBeEnabled();
    await page.route(endpoint, route => route.fulfill({json:{...reasons,rows:[]}}), {times:1});
    await button(page,"Показать причины").press("Enter");
    await expect(status).toContainText("Данные отчёта неполны");
    await expect(data).toHaveCount(0);
    await expect(save).toBeDisabled();
    await expect(button(page,"К полному отчёту")).toBeFocused();
    let requested;
    await page.route(endpoint, route => {
      requested = route.request().postDataJSON();
      return route.fulfill({json:reasons});
    }, {times:1});
    await button(page,"Повторить").press("Enter");
    const diagnostic = page.locator("[data-club-report=discrepancies]");
    await expect(diagnostic).toContainText("Для платежа не найден заказ.");
    assert.deepEqual(requested,{actor:"finance",date:null,discrepanciesOnly:true});
    await expect(reload).toBeFocused();
    await expect(save).toBeDisabled();
    await audit("reasons");
    await button(page,"К полному отчёту").press("Enter");
    await expect(diagnostic).toHaveCount(0);
    await expect(reload).toBeFocused();
    await expect(status).toContainText("За этот период нет записей");
    await expect(save).toBeEnabled();

    // Select a day inside the week. The range includes the same day, so
    // verify the whole caption as well as the request after each switch.
    const title = page.getByRole("heading",{level:1,name:"Сверка платежей",exact:true});
    const period = title.locator("+ p");
    const format = iso => new Intl.DateTimeFormat("ru-RU", {
      day:"numeric",month:"long",timeZone:"UTC"
    }).format(new Date(iso));
    const week = format(original.days[0])+" — "+format(original.days.at(-1))+" · Время клуба";
    const caption = format(date)+" · Время клуба";
    await expect(period).toHaveText(week);
    const dayReads = [];
    const forDay = json => page.route(endpoint, route => {
      dayReads.push(route.request().postDataJSON());
      return route.fulfill({json:{...json,date}});
    }, {times:1});
    await forDay(discrepancy);
    await filter.selectOption(date);
    await expect(button(page,"Показать причины")).toBeVisible();
    await expect(period).toHaveText(caption);
    await forDay(reasons);
    await button(page,"Показать причины").press("Enter");
    await expect(diagnostic).toBeVisible();
    await expect(period).toHaveText(caption);
    const time = diagnostic.locator("tbody time");
    await expect(time).toBeVisible();
    await expect(time).toHaveAttribute("datetime",date+"T10:00");
    await expect(time).toHaveText(format(date)+" · 10:00");
    const label = diagnostic.locator(width < 400 ? "tbody" : "thead").getByText("Что проверить",{exact:true});
    await expect(label).toBeVisible();
    await expect(button(page,"К полному отчёту")).toBeFocused();
    await expect(save).toBeDisabled();
    await audit("reasons-day");
    const issue = {recorded:date+"T09:10:11+07:00",reason:"reused"};
    const disputed = issues => ({...reasons,total:{...reasons.total,byReason:{payment_evidence:1}},
      rows:[{...reasons.rows[0], reason:"payment_evidence", issues}]});
    await forDay(disputed({entries:[issue,{...issue,recorded:date+"T07:01:02+07:00",reason:"mismatch"}],hasEarlier:false}));
    await reload.press("Enter");
    const journal = diagnostic.locator("summary");
    await expect(journal).toHaveAccessibleName(/Журнал платежа.*MG-0001/);
    await journal.press("Enter");
    await expect(journal).toBeFocused();
    await expect(diagnostic.getByRole("listitem")).toHaveCount(2);
    await expect(diagnostic.locator("li").first()).toContainText("09:10:11");
    await expect(diagnostic.locator("li").last()).toContainText("сумма или валюта");
    await audit("journal");
    await journal.press("Space");
    await expect(diagnostic.locator("details[open]")).toHaveCount(0);
    await expect(journal).toBeFocused();
    await journal.press("Enter");
    await expect(diagnostic.locator("li")).toHaveCount(2);
    // Change the day while the journal is open. Reuse the public number,
    // but give the next day a different event, then narrow to its hour.
    const tomorrow = original.days[original.days.indexOf(date)+1];
    const start = page.locator("select[name=start]");
    const nextIssue = {recorded:tomorrow+"T06:07:08+07:00",reason:"late"};
    const other = disputed({entries:[nextIssue],hasEarlier:false});
    other.date = tomorrow;
    other.rows[0] = {...other.rows[0],date:tomorrow,start:"09:00"};
    const scopedReads = [];
    const pending = Promise.withResolvers();
    const once = (json,delay) => page.route(endpoint, async route => {
      scopedReads.push(route.request().postDataJSON());
      if (delay) await pending.promise;
      await route.fulfill({json});
    },{times:1});
    async function adjacent(field, key, previous, target) {
      await expect(field).toBeFocused();
      await page.keyboard.press(key);
      // A native select can defer its change until confirmation.
      if (await field.inputValue() === previous) await page.keyboard.press("Enter");
      await expect(field).toHaveValue(target);
      await expect(field).toBeFocused();
    }
    await once(other,true);
    try {
      for (let i=0;i<10 && !(await filter.evaluate(e => e.ownerDocument.activeElement === e));i++)
        await page.keyboard.press("Shift+Tab");
      await adjacent(filter,"ArrowDown",date,tomorrow);
      await expect(period).toHaveText(format(tomorrow)+" · Время клуба");
      await expect(status).toContainText("Загружаем отчёт");
      await expect(diagnostic).toHaveCount(0);
      await expect(save).toBeDisabled();
      await expect.poll(()=>scopedReads.length).toBe(1);
    } finally { pending.resolve(); }
    await expect(journal).toBeVisible();
    await expect(filter).toBeFocused();
    await expect(diagnostic.locator("details[open]")).toHaveCount(0);
    await journal.press("Enter");
    await expect(diagnostic.locator("li")).toHaveCount(1);
    await expect(diagnostic.locator("li time")).toHaveAttribute("datetime",nextIssue.recorded);
    await expect(diagnostic).not.toContainText("09:10:11");
    await expect(diagnostic).not.toContainText("сумма или валюта");
    await once({...other,start:"09:00"});
    await start.focus();
    await adjacent(start,"ArrowDown","","09:00");
    await expect(journal).toBeVisible();
    await expect(start).toBeFocused();
    await expect(period).toHaveText(format(tomorrow)+" · 09:00 · Время клуба");
    await expect(diagnostic.locator("details[open]")).toHaveCount(0);
    await expect(save).toBeDisabled();
    await audit("reasons-hour");
    await once({...disputed({entries:[issue],hasEarlier:false}),date});
    await page.keyboard.press("Shift+Tab");
    await adjacent(filter,"ArrowUp",tomorrow,date);
    await expect(journal).toBeVisible();
    await expect(start).toHaveValue("");
    await expect(period).toHaveText(caption);
    await journal.press("Enter");
    await expect(diagnostic.locator("li time")).toHaveAttribute("datetime",issue.recorded);
    assert.deepEqual(scopedReads,[
      {actor:"finance",date:tomorrow,discrepanciesOnly:true},
      {actor:"finance",date:tomorrow,start:"09:00",discrepanciesOnly:true},
      {actor:"finance",date,discrepanciesOnly:true},
    ]);
    console.log("Finance hour: keyboard day change, journal closed, same reference, hour and return OK",engine.name(),width);
    await forDay(disputed({entries:[{...issue,reason:"unknown"}],hasEarlier:false}));
    await reload.press("Enter");
    await expect(status).toContainText("Данные отчёта неполны");
    await expect(diagnostic).toHaveCount(0);
    await expect(save).toBeDisabled();
    await expect(button(page,"Повторить")).toBeFocused();
    const preview = Array.from({length:10},()=>({...issue,reason:"refund_conflict"}));
    await forDay(disputed({entries:preview,hasEarlier:true}));
    await button(page,"Повторить").press("Enter");
    await expect(journal).toContainText("Последние 10 событий");
    await expect(reload).toBeFocused();
    await expect(diagnostic.locator("details[open]")).toHaveCount(0);
    await journal.press("Enter");
    await expect(diagnostic.locator("li")).toHaveCount(10);
    await expect(diagnostic).toContainText("есть более ранние события");
    await expect(diagnostic).not.toContainText("сумма или валюта");
    await expect(save).toBeDisabled();
    await expect(filter).toHaveValue(date);
    await audit("journal-limit");
    // Change the date during a journal read. Both days reuse MG-0001.
    // Even a transport that ignores cancellation must not replace the new day.
    const history = {actor:"finance",number:"MG-0001",date,start:reasons.rows[0].start,before:null,next:null,
      entries:[...preview,{...issue,reason:"late"}]};
    const delayed = await deferredReports(page);
    try {
      const reads = () => page.evaluate(() => window.reportReads.map(r => [r.date,r.issueNumber ?? null,r.signal.aborted]));
      const expected = [[date,"MG-0001",true],[tomorrow,null,false]];
      await button(page,"Более ранние").press("Enter");
      const message = diagnostic.locator("details [aria-live]");
      await expect(message).toHaveText("Загружаем события…");
      await expect(message).toBeFocused();
      await expect.poll(reads).toEqual([[date,"MG-0001",false]]);
      for (let i=0;i<20 && !(await filter.evaluate(e => e.ownerDocument.activeElement === e));i++)
        await page.keyboard.press("Shift+Tab");
      await adjacent(filter,"ArrowDown",date,tomorrow);
      await expect.poll(reads).toEqual(expected);
      await expect(diagnostic).toHaveCount(0);
      await delayed.reply(1,other);
      await expect(journal).toBeVisible();
      await expect(filter).toBeFocused();
      await expect(diagnostic.locator("details[open]")).toHaveCount(0);
      await journal.press("Enter");
      async function checkNewDay() {
        await expect(filter).toHaveValue(tomorrow);
        await expect(period).toHaveText(format(tomorrow)+" · Время клуба");
        await expect(diagnostic.locator("li")).toHaveCount(1);
        await expect(diagnostic.locator("li time")).toHaveAttribute("datetime",nextIssue.recorded);
        await expect(diagnostic).not.toContainText("09:10:11");
        await expect(journal).toBeFocused();
        await expect(save).toBeDisabled();
        await expect.poll(reads).toEqual(expected);
      }
      await checkNewDay();
      await delayed.reply(0,history);
      await checkNewDay();
    } finally { await delayed.restore(); }
    console.log("Journal date: delayed earlier events discarded after day change, two requests and focus OK",engine.name(),width);
    await page.route(endpoint,route => route.fulfill({json:{...disputed({entries:preview,hasEarlier:true}),date}}),{times:1});
    await filter.selectOption(date);
    await expect(journal).toContainText("Последние 10 событий");
    await journal.press("Enter");
    await expect(diagnostic.locator("li")).toHaveCount(10);
    const feed = await deferredReports(page);
    try {
      const reads = () => page.evaluate(() => window.reportReads.map(r => r.signal.aborted));
      const older = button(page,"Более ранние");
      const message = diagnostic.locator("details [aria-live]");
      await older.press("Enter");
      await expect.poll(reads).toEqual([false]);
      await journal.press("Enter");
      await expect.poll(reads).toEqual([true]);
      await expect(message).toHaveCount(0);
      await journal.press("Enter");
      await expect(diagnostic.locator("li")).toHaveCount(10);
      await older.press("Enter");
      await expect.poll(reads).toEqual([true,false]);
      await feed.reply(1,history);
      async function checkEarlier() {
        await expect(message).toBeFocused();
        await expect(message).toHaveText("Часть 2 · начало истории");
        await expect(diagnostic.locator("li")).toHaveCount(1);
        await expect(diagnostic.locator("li")).toContainText("по отменённой записи");
        await expect(save).toBeDisabled();
      }
      await checkEarlier();
      await feed.reply(0,{...history,entries:[...history.entries,issue]});
      await checkEarlier();
      await audit("journal-older");
    } finally { await feed.restore(); }
    await journal.press("Enter");
    await expect(diagnostic.locator("li")).toHaveCount(0);
    await journal.press("Enter");
    await expect(diagnostic.locator("li")).toHaveCount(10);
    await page.route(endpoint, route => route.fulfill({status:409,json:{error:"unsupported"}}), {times:1});
    await button(page,"Более ранние").press("Enter");
    await expect(diagnostic.locator("details [aria-live]")).toContainText("доступны только последние 10 событий");
    await expect(diagnostic.locator("li")).toHaveCount(10);
    await expect(button(page,"Более ранние")).toHaveCount(0);
    await expect(save).toBeDisabled();
    console.log("Finance journal: keyboard, ten recent, invalid event, retry and no stale rows OK",engine.name(),width);
    await forDay(discrepancy);
    await button(page,"К полному отчёту").press("Enter");
    await expect(data).toContainText("MG-0001");
    await expect(diagnostic).toHaveCount(0);
    await expect(title).toBeVisible();
    await expect(period).toHaveText(caption);
    await expect(filter).toHaveValue(date);
    await expect(reload).toBeFocused();
    await expect(save).toBeEnabled();
    assert.deepEqual(dayReads,[{actor:"finance",date},
      ...Array.from({length:4},()=>({actor:"finance",date,discrepanciesOnly:true})),{actor:"finance",date}]);
    await filter.selectOption("");
    await expect(status).toContainText("За этот период нет записей");
    await expect(period).toHaveText(week);
    await expect(save).toBeEnabled();
    console.log("Finance: selected day, visible time and reason, full report and week restored",engine.name(),width);

    await page.route(endpoint, route => route.fulfill({json:changed}), {times:1});
    await save.press("Enter");
    await expect(status).toContainText("Отчёт изменился");
    await expect(save).toBeFocused();
    await expect(data).toContainText("MG-0001");
    assert.equal(files.length,0);
    const wrongPrice = {...changed,csv:changed.csv.replace(";120000;", ";220000;")};
    await page.route(endpoint, route => route.fulfill({json:wrongPrice}), {times:1});
    await save.press("Enter");
    await expect(status).toContainText("CSV недоступен");
    await expect(data).toContainText("MG-0001");
    await expect(save).toBeDisabled();
    await expect(reload).toBeFocused();
    assert.equal(files.length,0);
    await audit("price");
    await reload.press("Enter");
    await expect(status).toContainText("За этот период нет записей");
    // Simulate the browser declining the local save after a Blob URL exists.
    await page.evaluate(() => {
      const create = URL.createObjectURL, revoke = URL.revokeObjectURL;
      const click = HTMLAnchorElement.prototype.click;
      const live = new Set();
      window.csvFiles = {created:0, released:0};
      URL.createObjectURL = function(blob) {
        const url = create.call(URL,blob);
        if (blob.type.startsWith("text/csv")) { live.add(url); window.csvFiles.created++; }
        return url;
      };
      URL.revokeObjectURL = function(url) {
        if (live.delete(url)) window.csvFiles.released++;
        return revoke.call(URL,url);
      };
      HTMLAnchorElement.prototype.click = function() {
        if (live.has(this.href)) {
          HTMLAnchorElement.prototype.click = click;
          throw new Error("Local download declined");
        }
        return click.call(this);
      };
    });
    await save.press("Enter");
    await expect(status).toContainText("Не удалось скачать CSV");
    await expect(save).toBeFocused();
    assert.equal(files.length,0);
    const counts = () => page.evaluate(() => window.csvFiles);
    await expect.poll(counts).toEqual({created:1,released:1});
    const downloaded = page.waitForEvent("download");
    await save.press("Enter");
    const item = await downloaded;
    assert.equal(readFileSync(await item.path(),"utf8"),"\uFEFF"+original.csv);
    assert.equal(files.length,1);
    await expect.poll(counts).toEqual({created:2,released:2});

    // A pending export cannot complete for a different date.
    const checks = [];
    const observe = req => { if (req.url().endsWith("/reports/data")) checks.push(req); };
    page.on("request",observe);
    const held = Promise.withResolvers();
    const release = Promise.withResolvers();
    await page.route(endpoint, async route => {
      held.resolve();
      await release.promise;
      await route.fulfill({json:original});
    }, {times:1});
    try {
      await save.press("Enter");
      await expect(status).toContainText("Проверяем доступ");
      await held.promise;
      await expect(save).toHaveAttribute("aria-disabled","true");
      await save.evaluate(button => button.click());
      await page.locator("select[name=date]").selectOption({index:1});
    } finally { release.resolve(); }
    await expect(save).toBeEnabled();
    await expect(status).toContainText("За этот период нет записей");
    page.off("request",observe);
    assert.equal(checks.length,2,"One download check and one read for the new date");
    await button(owner,"Приостановить доступ · Мария Орлова").click();
    await button(owner,"Завершить сеансы").click();
    const restore = button(owner,"Восстановить доступ · Мария Орлова");
    await restore.waitFor();
    const denied = next();
    await save.press("Enter");
    assert.equal((await denied).status(),403);
    await expect(status).toContainText("Доступ к отчёту закрыт");
    await expect(data).toHaveCount(0);
    await expect(save).toBeDisabled();
    await expect(button(page,"Повторить")).toBeFocused();
    await audit("denied");
    assert.equal(files.length,1);
    await restore.click();
    await button(owner,"Вернуть доступ").click();
    await button(owner,"Приостановить доступ · Мария Орлова").waitFor();
    // A changed nonempty owner report requires review before any file is created.
    // Same dimensions, field order and capacity rule as ClubReports.Usage.
    const usage = (booked, attended, maintenance) => {
      const days = Array.from({length:7},(_,i) => "2030-01-0"+(i+2));
      const rows = days.flatMap(date => [1,2,3].map(court =>
        ({date,court,booked:0,capacity:12,attended:0,maintenance:0,cancelled:0})));
      Object.assign(rows[0],{booked,capacity:12-maintenance,attended,maintenance});
      Object.assign(rows[1],{booked:1,capacity:8,maintenance:4,cancelled:1});
      return {actor:"owner",date:null,days,rows,
        total:{booked:booked+1,capacity:248-maintenance,attended,maintenance:maintenance+4,cancelled:1},
        csv:["Дата игры;Корт;Часы брони;Посещения;Часы ремонта;Отмены;Часы без ремонта",
          ...rows.map(r => [r.date,r.court,r.booked,r.attended,r.maintenance,r.cancelled,r.capacity].join(";"))]
          .join("\r\n")+"\r\n"};
    };
    const viewedUsage = usage(2,1,4);
    const changedUsage = usage(4,2,5);
    let ownerReply = viewedUsage, ownerReads = 0;
    const ownerFiles = [];
    owner.on("pageerror", e => errors.push(e.name));
    owner.on("download", item => ownerFiles.push(item));
    await owner.route(endpoint, route => {
      assert.deepEqual(route.request().postDataJSON(),{actor:"owner",date:null});
      ownerReads++;
      return route.fulfill({json:ownerReply});
    });
    try {
      await owner.getByRole("link",{name:"Загрузка кортов"}).click();
      const ownerSave = button(owner,"Скачать CSV");
      const ownerStatus = owner.getByRole("status");
      const usageTable = owner.getByRole("table",{name:"Загрузка по дням и кортам"});
      const court = number => usageTable.getByRole("row").filter({
        has:owner.getByRole("cell",{name:"Корт "+number,exact:true}),
      }).first();
      const total = label => owner.locator("dl > div").filter({
        has:owner.locator("dt").filter({hasText:new RegExp("^"+label+"$")}),
      }).locator("dd");
      await expect(ownerSave).toBeEnabled();
      await expect(usageTable.locator("tbody tr")).toHaveCount(21);
      await expect(court(1)).toContainText("2 из 8");
      await expect(court(1).locator("meter")).toHaveAttribute("value","2");
      await expect(court(1).locator("meter")).toHaveAttribute("max","8");
      await expect(court(1).locator("td").nth(2)).toHaveText(/Посещения\s*1$/);
      await expect(court(1).locator("td").nth(3)).toHaveText(/Ремонт, ч\s*4$/);
      await expect(court(2)).toContainText("1 из 8");
      await expect(total("Занято часов")).toHaveText("3 из 244");
      await expect(total("Посещения")).toHaveText("1");
      await expect(total("Ремонт")).toHaveText("8 ч");
      const refresh = button(owner,"Обновить");
      // Exercise refresh itself for one selected day. A pending reply must not
      // leave the previous table or CSV available, or require a second request.
      const ownerDate = owner.locator("select[name=date]");
      const selectedDate = viewedUsage.days[0];
      const singleDay = report => ({
        ...report,date:selectedDate,rows:report.rows.slice(0,3),
        total:{...report.total,capacity:report.total.capacity-6*36},
        csv:report.csv.split("\r\n").slice(0,4).join("\r\n")+"\r\n",
      });
      const dayRequests = [];
      const heldDay = Promise.withResolvers();
      let attempt = 0;
      const respondDay = async route => {
        const {actor,date} = route.request().postDataJSON();
        if (date === null) return route.fallback();
        dayRequests.push({actor,date});
        attempt++;
        if (attempt === 2) {
          await heldDay.promise;
          return route.fulfill({status:503,json:{error:"unavailable"}});
        }
        return route.fulfill({json:singleDay(attempt===1 ? viewedUsage : changedUsage)});
      };
      await owner.route(endpoint,respondDay);
      try {
        await ownerDate.selectOption(selectedDate);
        await expect(usageTable.locator("tbody tr")).toHaveCount(3);
        await expect(total("Занято часов")).toHaveText("3 из 28");
        await expect(ownerSave).toBeEnabled();
        await refresh.press("Enter");
        await expect.poll(()=>dayRequests.length).toBe(2);
        await expect(ownerStatus).toContainText("Загружаем отчёт");
        await expect(refresh).toBeFocused();
        await expect(refresh).toHaveAttribute("aria-disabled","true");
        await expect(ownerSave).toBeDisabled();
        await expect(usageTable).toHaveCount(0);
        await expect(total("Занято часов")).toHaveCount(0);
        await owner.keyboard.press("Enter");
        heldDay.resolve();
        const retry = button(owner,"Повторить");
        await expect(retry).toBeFocused();
        await expect(retry).toBeInViewport();
        await expect(ownerStatus).toContainText("Не удалось получить отчёт");
        await expect(ownerDate).toHaveValue(selectedDate);
        await expect(ownerSave).toBeDisabled();
        await expect(usageTable).toHaveCount(0);
        await owner.keyboard.press("Enter");
        await expect(usageTable.locator("tbody tr")).toHaveCount(3);
        await expect(total("Занято часов")).toHaveText("5 из 27");
        await expect(refresh).toBeFocused();
        await expect(ownerDate).toHaveValue(selectedDate);
        await expect(ownerSave).toBeEnabled();
        assert.deepEqual(dayRequests,Array(3).fill({actor:"owner",date:selectedDate}));
        assert.equal(ownerFiles.length,0);
        console.log("Usage: pending refresh, one 503 and one explicit retry retained date and focus",engine.name(),width);
      } finally {
        heldDay.resolve();
        await owner.unroute(endpoint,respondDay);
      }
      const entries = viewedUsage.csv.split("\r\n");
      await lateDayReplies(owner,singleDay(viewedUsage),{
        ...viewedUsage,date:viewedUsage.days[1],rows:viewedUsage.rows.slice(3,6),
        total:{booked:0,capacity:36,attended:0,maintenance:0,cancelled:0},
        csv:[entries[0],...entries.slice(4,7),""].join("\r\n"),
      });
      assert.equal(ownerFiles.length,0);
      console.log("Usage: all 8 late previous-day outcomes, cancelled signal, current date, focus and explicit retry OK",engine.name(),width);
      await ownerDate.selectOption({index:0});
      await expect(usageTable.locator("tbody tr")).toHaveCount(21);
      await expect(total("Занято часов")).toHaveText("3 из 244");
      for (const bad of [
        {...viewedUsage,rows:viewedUsage.rows.slice(1)},
        {...viewedUsage,total:{...viewedUsage.total,booked:20}},
        {...viewedUsage,days:viewedUsage.days.slice(0,2)},
      ]) {
        ownerReply = bad;
        await ownerSave.press("Enter");
        await expect(ownerStatus).toContainText("Данные отчёта неполны");
        await expect(usageTable).toHaveCount(0);
        await expect(ownerSave).toBeDisabled();
        const retry = button(owner,"Повторить");
        await expect(retry).toBeFocused();
        assert.equal(ownerFiles.length,0);
        ownerReply = viewedUsage;
        await retry.press("Enter");
        await expect(ownerSave).toBeEnabled();
        await expect(refresh).toBeFocused();
      }
      ownerReply = {...viewedUsage,csv:viewedUsage.csv.replace(";1;2;1;4;0;8", ";1;7;1;4;0;8")};
      assert.notEqual(ownerReply.csv,viewedUsage.csv);
      await ownerSave.press("Enter");
      await expect(ownerStatus).toContainText("CSV недоступен");
      await expect(ownerSave).toBeDisabled();
      await expect(refresh).toBeFocused();
      await expect(court(1)).toContainText("2 из 8");
      assert.equal(ownerFiles.length,0);
      assert(await owner.evaluate(() => document.documentElement.scrollWidth <= innerWidth));
      if (process.env.CLUB_SCREENSHOTS)
        await owner.screenshot({path:path.join(process.env.CLUB_SCREENSHOTS,"report-hours-"+width+".png")});
      assert.deepEqual((await new AxeBuilder({page:owner}).analyze()).violations.map(v=>v.id),[]);
      ownerReply = viewedUsage;
      await refresh.press("Enter");
      await expect(ownerSave).toBeEnabled();
      const initialReads = ownerReads;
      await owner.evaluate(() => {
        const create = URL.createObjectURL;
        window.ownerCsvCount = 0;
        URL.createObjectURL = function(blob) {
          if (blob.type.startsWith("text/csv")) window.ownerCsvCount++;
          return create.call(URL,blob);
        };
      });

      ownerReply = changedUsage;
      await ownerSave.press("Enter");
      await expect(ownerStatus).toContainText("Отчёт изменился");
      await expect(ownerSave).toBeFocused();
      await expect(usageTable.locator("tbody tr")).toHaveCount(21);
      await expect(court(1)).toContainText("4 из 7");
      await expect(court(1).locator("meter")).toHaveAttribute("value","4");
      await expect(court(1).locator("meter")).toHaveAttribute("max","7");
      await expect(court(1).locator("td").nth(2)).toHaveText(/Посещения\s*2$/);
      await expect(court(1).locator("td").nth(3)).toHaveText(/Ремонт, ч\s*5$/);
      await expect(court(2)).toContainText("1 из 8");
      await expect(total("Занято часов")).toHaveText("5 из 243");
      await expect(total("Посещения")).toHaveText("2");
      await expect(total("Ремонт")).toHaveText("9 ч");
      assert.equal(ownerReads,initialReads+1);
      assert.equal(await owner.evaluate(() => window.ownerCsvCount),0);
      assert.equal(ownerFiles.length,0,"Changed utilization must be reviewed before download");

      const confirmed = owner.waitForEvent("download");
      await ownerSave.press("Enter");
      const usageFile = await confirmed;
      assert.equal(usageFile.suggestedFilename(),"MiGO-owner-2030-01-02_week.csv");
      assert.equal(readFileSync(await usageFile.path(),"utf8"),"\uFEFF"+changedUsage.csv);
      assert.equal(ownerReads,initialReads+2);
      assert.equal(await owner.evaluate(() => window.ownerCsvCount),1);
      assert.equal(ownerFiles.length,1,"Only the confirmed current report may be downloaded");
    } finally { await owner.unroute(endpoint); }

    // The owner reads only grouped counts. After a response from the wrong
    // mode, recover using a fresh D2 read, then return to the same date.
    const openSummary = button(owner,"Сводка расхождений");
    const back = button(owner,"К загрузке кортов");
    const overview = owner.locator("[data-club-report=owner-summary]");
    const summaryDate = owner.locator("select[name=date]");
    const waitForRead = () => owner.waitForResponse(r => r.url().endsWith("/reports/data"));
    const real = waitForRead();
    await button(owner,"Обновить").press("Enter");
    const day = (await (await real).json()).days[2];
    await expect(button(owner,"Скачать CSV")).toBeEnabled();
    await summaryDate.selectOption(day);
    await expect(button(owner,"Скачать CSV")).toBeEnabled();
    await owner.route(endpoint, route => route.fulfill({ json:original }), {times:1});
    await openSummary.press("Enter");
    await expect(owner.getByRole("status")).toContainText("Данные отчёта неполны");
    await expect(back).toBeFocused();
    await expect(owner.locator("[data-club-report]")).toHaveCount(0);
    await expect(button(owner,"Скачать CSV")).toHaveCount(0);
    const fresh = waitForRead();
    await button(owner,"Повторить").press("Enter");
    const { decisions, ...snapshot } = await (await fresh).json();
    assert.deepEqual(decisions,{records:0,unreviewed:0,reopened:0,closed:0});
    await expect(overview).toContainText("За этот период нет расхождений для разбора.");
    assert.deepEqual(snapshot,{actor:"owner",date:day,days:original.days,rows:[],
      cash:{documents:0,confirmed:0,pending:0,unknown:0,declined:0,flagged:0},
      total:{checkedBookings:0,checkedSeats:0,bookingDiscrepancies:0,seatDiscrepancies:0}});
    await expect(overview).toContainText("За этот период нет записей");
    await expect(overview).toContainText("За этот период чеков нет.");
    await expect(button(owner,"Обновить")).toBeFocused();
    await ownerCashDays(owner, snapshot);
    await owner.route(endpoint, route => route.fulfill({json:{...snapshot,
      total:{...snapshot.total,checkedBookings:5,checkedSeats:6}}}), {times:1});
    await button(owner,"Обновить").press("Enter");
    await expect(overview).toContainText("По платежам расхождений нет.");
    await expect(overview.locator("dd")).toHaveText(["0 из 11","0 из 5","0 из 6"]);
    await expect(overview.getByRole("table")).toHaveCount(0);
    await owner.route(endpoint, route => route.fulfill({json:{...snapshot,
      rows:[{reason:"missing_order",bookings:2,seats:1}],
      total:{checkedBookings:5,checkedSeats:6,bookingDiscrepancies:2,seatDiscrepancies:1}}}), {times:1});
    await button(owner,"Обновить").press("Enter");
    await expect(overview.locator("dd")).toHaveText(["3 из 11","2 из 5","1 из 6"]);
    await expect(overview.getByRole("rowheader")).toHaveText("Для платежа не найден заказ.");
    await expect(overview.locator("tbody td")).toHaveText([/Брони\s*2$/, /Места в играх\s*1$/]);
    assert.deepEqual((await new AxeBuilder({page:owner}).analyze()).violations.map(v=>v.id),[]);
    // A previous projection can return a 501-row sentinel. Do not treat
    // this as the full count unless the API explicitly confirms completion.
    const large = {...snapshot, total:{...snapshot.total,checkedBookings:250,checkedSeats:251}};
    await owner.route(endpoint, route => route.fulfill({json:large}), {times:1});
    await button(owner,"Обновить").press("Enter");
    await expect(owner.getByRole("status")).toContainText("Данные отчёта неполны");
    await expect(overview).toHaveCount(0);
    await expect(button(owner,"Повторить")).toBeFocused();
    await owner.route(endpoint, route => route.fulfill({json:{...large,complete:true}}), {times:1});
    await button(owner,"Повторить").press("Enter");
    await expect(overview.locator("dd")).toHaveText(["0 из 501","0 из 250","0 из 251"]);
    await expect(button(owner,"Обновить")).toBeFocused();
    await expect(button(owner,"Скачать CSV")).toHaveCount(0);
    await expect(summaryDate).toHaveValue(day);
    // Old installations cannot supply these counts. Never leave the last
    // totals on screen or substitute a successful empty response.
    await owner.route(endpoint, route => route.fulfill({status:409,json:{error:"unsupported"}}), {times:1});
    await button(owner,"Обновить").press("Enter");
    await expect(owner.getByRole("status")).toContainText("В этой версии клуба сводка ещё недоступна");
    await expect(overview).toHaveCount(0);
    await expect(button(owner,"Скачать CSV")).toHaveCount(0);
    await expect(button(owner,"Повторить")).toBeFocused();
    const main = owner.getByRole("main");
    const previous = /0 из 501|0 из 250|0 из 251|3 из 11|2 из 5|1 из 6|За этот период нет записей|По платежам расхождений нет/;
    await expect(summaryDate).toHaveValue(day);
    await expect(main).not.toContainText(previous);
    let retried;
    await owner.route(endpoint, route => {
      retried = route.request().postDataJSON();
      return route.fulfill({json:{...snapshot,rows:[{reason:"seat_log",bookings:0,seats:1}],
        total:{checkedBookings:2,checkedSeats:2,bookingDiscrepancies:0,seatDiscrepancies:1}}});
    }, {times:1});
    await button(owner,"Повторить").press("Enter");
    await expect(overview.locator("dd")).toHaveText(["1 из 4","0 из 2","1 из 2"]);
    await expect(overview.getByRole("rowheader")).toHaveText("В журнале нет записи о вступлении в игру.");
    assert.deepEqual(retried,{actor:"owner",date:day,discrepancySummary:true,completeSummary:true,includeCash:true,includeDecisions:true});
    await expect(summaryDate).toHaveValue(day);
    await expect(main).not.toContainText(previous);
    await expect(main).not.toContainText("В этой версии клуба сводка ещё недоступна");
    await expect(overview).not.toContainText("Для платежа не найден заказ.");
    await expect(button(owner,"Обновить")).toBeFocused();
    await expect(button(owner,"Скачать CSV")).toHaveCount(0);
    console.log("Owner: unsupported summary discarded, selected day and new counts after explicit retry OK",engine.name(),width);
    await back.press("Enter");
    await expect(openSummary).toBeFocused();
    await expect(summaryDate).toHaveValue(day);
    await expect(owner.locator("[data-club-report=owner] tbody tr")).toHaveCount(3);
    await expect(button(owner,"Скачать CSV")).toBeEnabled();
    assert.equal(ownerFiles.length,1);

    assert.deepEqual(errors,[]);
    console.log("CSV: incomplete, changed, retry, header only, owner utilization, date change and revoked assignment OK",engine.name(),width);
  } finally { await browser.close(); }
}

(async()=>{
  await scenario(chromium,1440);
  await scenario(webkit,320);
})().catch(error=>{console.error(error.message.slice(0,600));process.exitCode=1;});
