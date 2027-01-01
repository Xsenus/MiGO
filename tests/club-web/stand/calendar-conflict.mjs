// Last phase of scripts/check_notice_web.py, after the read-only comparisons.
// Each browser has a separate profile. Drop a repair and a grouped tariff reply only after commit.
import assert from "node:assert/strict";
import { button, exercise, focused, loseReply, press } from "./club.mjs";

await exercise(async ({ owner, admin, origin, step, signIn, signInOn, openPage, day }) => {
  const rates = await signIn(owner, 1440, "Тарифы кортов", "/club/tariffs", "main#rates [data-rates-ready]");
  const calendar = "main#club [data-club-calendar]";
  const desk = await signIn(admin, 768, "Расписание", "/club", calendar);
  const player = await openPage(390);
  const commandLog = [];
  player.on("request", r => {
    if (r.url() === origin + "/club/gateway" && r.method() === "POST") {
      const { command } = r.postDataJSON();
      if (command) commandLog.push(command);
    }
  });
  const date = page => page.locator('input[name=date][value="' + day + '"]');
  const hour = (page, time) => page.locator('input[name=slot][value="' + time + '-2"]');
  const coach = player.locator("select[name=coach]");
  const status = (page, hasText) => page.getByRole("status").filter({ hasText });
  const next = "Проверить новую цену";
  const dialog = player.getByRole("dialog");
  const check = "К проверке";
  async function review(label, amounts) {
    await press(player, label);
    const cost = dialog.locator('dl[aria-label="Стоимость занятия"]');
    await cost.waitFor();
    assert.deepEqual((await cost.locator("dd").allInnerTexts()).map(s => s.replace(/[\s₽]/g, "")), amounts);
  }
  async function submit(index, time, court, total, error) {
    const reply = player.waitForResponse(r => r.url() === origin + "/club/gateway" &&
      r.request().postDataJSON().command?.action === "book");
    await press(dialog, "Забронировать корт");
    const response = await reply;
    assert.equal(response.status(), error ? 409 : 200);
    const data = await response.json();
    assert.equal(commandLog.length, index + 1);
    const { key, ...command } = commandLog[index];
    assert.deepEqual(command, { action: "book", date: day, start: time, court: 2, coach: true,
      coachId: 5, expectedCourtPrice: court, price: total });
    assert.equal(data.key, key);
    assert.equal(new Set(commandLog.map(c => c.key)).size, commandLog.length);
    if (error) {
      assert.equal(data.error, error);
      assert.ok(!data.result && !data.receiptPrice && !data.calendar.bookings.length);
    } else {
      assert.deepEqual(data.receiptPrice, { currency: "RUB", court, coach: total - court, total });
      assert.equal(data.calendar.bookings.length, 1);
      assert.equal(data.calendar.bookings[0].id, data.result.id);
    }
  }

  step("player reviews the base price");
  await player.goto(origin + "/club");
  await player.locator(calendar).waitFor();
  assert.equal(player.url(), origin + "/club");
  await date(player).press("Space");
  await coach.selectOption("5");
  await hour(player, "14:00").press("Space");
  await review(check, ["1200", "800", "2000"]);

  step("another player tab keeps the same choice without sending a command");
  const returning = await openPage(320);
  const tabRequests = [];
  returning.on("request", r => {
    if (r.url() === origin + "/club/gateway" && r.method() === "POST") tabRequests.push(r.postDataJSON());
  });
  await returning.goto(origin + "/club");
  await returning.locator(calendar).waitFor();
  await date(returning).press("Space");
  await returning.locator("select[name=coach]").selectOption("5");
  await hour(returning, "14:00").press("Space");
  await press(returning, check);
  const submitBooking = button(returning.getByRole("dialog"), "Забронировать корт");
  await submitBooking.focus();
  try {
    await returning.context().setOffline(true);
    await focused(status(returning, "Нет сети."));
    assert.equal(await submitBooking.count(), 0);
  } finally { await returning.context().setOffline(false); }
  await focused(status(returning, "Связь восстановлена."));
  assert.ok(await button(returning, check).isDisabled());
  await press(returning, "Сверить расписание");
  await focused(date(returning));
  assert.ok(await button(returning, check).isEnabled() && await hour(returning, "14:00").isChecked());
  assert.equal(tabRequests.length, 2);
  console.log("D2 calendar offline: dismissed review, one fresh read, selection retained.");
  async function reopen(message) {
    const count = tabRequests.length;
    await returning.reload();
    assert.equal(returning.url(), origin + "/club");
    const notice = status(returning, message);
    await focused(notice);
    assert.equal(tabRequests.length, count + 1);
    assert.ok(tabRequests.every(request => Object.keys(request).length === 1 && request.actor === "player"));
    return notice.innerText();
  }

  step("first refusal with the same total");
  const add = rates.locator("form").filter({ has: rates.getByRole("heading", { name: "Новый тариф" }) });
  await add.locator("[name=court]").selectOption("2");
  await add.locator("[name=from]").fill(day);
  await add.locator("[name=through]").fill(day);
  await add.locator("[name=amount]").fill("1400");
  await add.locator("[name=coach]").fill("600");
  step("preview changes in both components before publishing the single rate");
  const tariffPath = origin + "/club/tariffs/data";
  const singleRequests = [];
  function collectSingle(r) {
    if (r.url()===tariffPath && r.method()==="POST") singleRequests.push(r.postDataJSON());
  }
  rates.on("request",collectSingle);
  const pendingSingle = rates.waitForResponse(r=>r.url()===tariffPath && r.request().postDataJSON().action==="preview");
  await press(add,"Проверить тариф");
  const single = await (await pendingSingle).json();
  assert.equal(single.revision,7);
  assert.equal(single.conflict,null);
  assert.ok(!("saved" in single));
  assert.deepEqual(single.prices,[{row:1,start:9,end:17,current:{court:120000,coach:80000,total:200000},
    proposed:{court:140000,coach:60000,total:200000}}]);
  await focused(add.getByRole("heading",{name:"Проверьте тариф",exact:true}));
  const numbers = async root=>(await root.locator("dd").allTextContents()).map(s=>s.replace(/[^\d,]/g,""));
  assert.deepEqual(await numbers(add),["1200","1400","800","600","2000","2000"]);
  assert.equal(singleRequests.length,1);
  assert.ok(singleRequests[0].compare && !("key" in singleRequests[0]));
  await press(add,"Сохранить тариф");
  await focused(status(rates, "Тариф добавлен · версия 8"));
  rates.off("request",collectSingle);
  assert.equal(singleRequests.length,2);
  const {compare,...draft} = singleRequests[0];
  const {key:singleKey,...published} = singleRequests[1];
  assert.ok(singleKey && compare);
  assert.deepEqual(published,{...draft,action:"add"});
  console.log("D2 single tariff preview: 1200 + 800 to 1400 + 600, same total, one explicit publication.");
  step("reloaded draft catches a split-only change before any write");
  const firstReload = await reopen("Итого без изменений");
  assert.match(firstReload, /Корт · было 1\s?200\s?₽, теперь 1\s?400\s?₽/);
  assert.match(firstReload, /Тренер · было 800\s?₽, теперь 600\s?₽/);
  const terms = button(returning, "Проверить новые условия");
  await terms.press("Enter");
  const cost = returning.getByRole("dialog").locator('dl[aria-label="Стоимость занятия"]');
  await cost.waitFor();
  assert.deepEqual(await numbers(cost), ["1400", "600", "2000"]);
  await returning.keyboard.press("Escape");
  await focused(terms);
  step("player confirms the first stale dialog");
  await submit(0, "14:00", 120000, 200000, "stale");
  const split = status(player, "Изменились цена корта и доплата за тренера. Бронь не создана.");
  await focused(split);
  assert.match(await split.innerText(), /Итого без изменений · 2\s?000\s?₽/);
  assert.equal(await button(player, next).count(), 0);
  await review("Проверить новые условия", ["1400", "600", "2000"]);

  step("second refusal while the revised dialog is open");
  await press(rates.getByRole("listitem").filter({ hasText: "Корт 2 ·" }), "Изменить цену");
  const edit = rates.getByRole("form", { name: "Изменить цену" });
  await edit.locator("[name=amount]").fill("1575,50");
  await edit.locator("[name=coach]").fill("625");
  await press(edit, "Сохранить цену");
  await focused(status(rates, "Цена изменена · версия 9"));
  step("the same draft still compares with the original choice after a second revision");
  const secondReload = await reopen("Цена изменилась.");
  assert.match(secondReload, /Корт · было 1\s?200\s?₽, теперь 1\s?575,5\s?₽/);
  assert.match(secondReload, /Тренер · было 800\s?₽, теперь 625\s?₽/);
  assert.match(secondReload, /Итого · было 2\s?000\s?₽, теперь 2\s?200,5\s?₽/);
  assert.doesNotMatch(secondReload, /Бронь не создана/);
  step("player confirms the second stale dialog");
  await submit(1, "14:00", 140000, 200000, "stale");
  const repriced = status(player, "Цена изменилась. Бронь не создана.");
  await focused(repriced);
  assert.match(await repriced.innerText(), /Корт · было 1\s?400\s?₽, теперь 1\s?575,5\s?₽/);
  assert.match(await repriced.innerText(), /Тренер · было 600\s?₽, теперь 625\s?₽/);
  assert.match(await repriced.innerText(), /Итого · было 2\s?000\s?₽, теперь 2\s?200,5\s?₽/);
  await review(next, ["1575,5", "625", "2200,5"]);

  step("administrator closes the court during the last review");
  await date(desk).press("Space");
  await press(desk, "Ремонт");
  await hour(desk, "14:00").press("Space");
  await press(desk, check);
  const gateway = origin + "/club/gateway";
  const operations = [];
  let number;
  await desk.route(gateway, async route => {
    const body = route.request().postDataJSON();
    if (body.command || body.lookup) operations.push(body);
    if (!body.command) return route.continue();
    if (operations.length === 1 && body.command.action === "repair") {
      const response = await route.fetch({ maxRedirects: 0, maxRetries: 0 });
      if (response.status() === 200) number = (await response.json()).result?.number;
      await response.dispose();
    }
    return route.abort();
  });
  await press(desk.getByRole("dialog"), "Закрыть на ремонт");
  await focused(status(desk, "Ответ не получен"));
  assert.ok(number);
  assert.equal(operations.length, 1);
  step("administrator signs out with the repair reply missing");
  await desk.goto(origin + "/club/staff");
  await press(desk, "Выйти");
  await desk.getByLabel("Личный код").waitFor();
  await signInOn(desk, admin, "Расписание", "/club", calendar);
  step("same administrator receives the original repair receipt by lookup");
  await focused(status(desk, "Корт закрыт на ремонт · № " + number));
  const [repairRequest, repairLookup] = operations;
  assert.equal(operations.length, 2);
  assert.deepEqual(repairLookup, { actor: "admin", run: repairRequest.run, lookup: repairRequest.command });
  await desk.unroute(gateway);
  console.log("D2 calendar browser: one repair, lost reply, new login, one exact lookup, original receipt.");
  step("another page without the old tab reads the same personal receipt twice");
  const separate = await desk.context().newPage();
  try {
    await separate.goto(origin + "/club");
    const panel = separate.locator("[data-receipt-finder]");
    await panel.locator("summary").press("Enter");
    const byNumber = panel.locator("#receipt-ref");
    await byNumber.fill(number);
    const queries = [];
    separate.on("request", r => {
      if (r.url() === origin + "/club/staff/receipt" || r.url() === gateway) queries.push(r.postDataJSON());
    });
    await byNumber.press("Enter");
    const result = status(panel, "Ремонт № " + number);
    await focused(result);
    assert.match(await result.innerText(), /14:00–15:00 · Корт 2/);
    await press(panel, "По времени");
    await panel.locator("#receipt-date").fill(day);
    await panel.locator("select[name=original-time]").selectOption("14:00");
    await panel.locator("select[name=original-court]").selectOption("2");
    await press(panel, "Найти квитанцию");
    await focused(result);
    assert.deepEqual(queries, [{ run: repairRequest.run, number },
      { run: repairRequest.run, date: day, start: "14:00", court: 2 }]);
    await result.getByRole("link", { name: "Открыть текущую запись" }).press("Enter");
    await focused(separate.getByRole("article").filter({ hasText: number }));
    await panel.locator("summary").press("Enter");
    await panel.locator("summary").press("Enter");
    await byNumber.waitFor();
    assert.equal(await byNumber.inputValue(), "");
    assert.equal(await panel.getByRole("status").count(), 0);
    console.log("D2 original receipt browser: separate page, number and original court time, one card, no commands.");
  } finally { await separate.close(); }
  step("repair supersedes comparison when reopening the player draft");
  await reopen("Это время уже заняли.");
  assert.equal(await returning.locator("input[name=slot]:checked").count(), 0);
  assert.ok(await button(returning, check).isDisabled());
  assert.equal(await button(returning, next).count() + await terms.count(), 0);
  console.log("D2 calendar reload: original split, two tariff revisions, repair, reads only.");
  step("player confirms the dialog after repair");
  await submit(2, "14:00", 157550, 220050, "busy");
  const conflict = status(player, "Это время уже заняли.");
  await focused(conflict);
  assert.ok(await button(player, check).isDisabled());
  assert.equal(await button(player, next).count(), 0);
  assert.equal(await hour(player, "14:00").count(), 0);
  assert.ok(await date(player).isChecked());
  assert.equal(await coach.inputValue(), "5");

  step("administrator reviews the same coach on an independent court");
  await press(desk, "Ручная бронь");
  const customer = desk.locator("select[name=customer]");
  const staffCoach = desk.locator("select[name=coach]");
  const otherCourt = desk.locator('input[name=slot][value="15:00-3"]');
  // The earlier inbox exercise archived the guest. Keep the active player in both views.
  assert.equal(await customer.inputValue(), "player");
  assert.equal(await customer.locator('option[value="guest"]').count(), 0);
  await staffCoach.selectOption("5");
  await otherCourt.press("Space");
  await press(desk, check);
  const confirm = button(desk.getByRole("dialog"), "Забронировать корт");
  await confirm.waitFor();

  step("replacement hour and exact price receipt");
  const replacement = hour(player, "15:00");
  const chooser = player.locator("[data-coach-options]");
  assert.equal(await desk.locator("[data-coach-options]").count(), 0);
  const trainerName = await coach.locator('option[value="5"]').innerText();
  await chooser.locator("summary").press("Enter");
  const lessonTime = chooser.locator('select[name="lesson-time"]');
  assert.equal(await lessonTime.inputValue(), "14:00");
  assert.equal(await chooser.getByRole("button", { name: /Корт 2 ·/ }).count(), 0);
  assert.ok(await button(player, check).isDisabled());
  await lessonTime.selectOption("15:00");
  const trainerGroup = chooser.getByRole("group", { name: trainerName, exact: true });
  const courtChoice = trainerGroup.getByRole("button", { name: /15:00 · Корт 2 ·/ });
  assert.match(await courtChoice.innerText(), /2\s?200,5\s?₽/);
  await courtChoice.press("Enter");
  await focused(replacement);
  assert.ok(await replacement.isChecked() && await date(player).isChecked());
  assert.equal(await coach.inputValue(), "5");
  assert.equal(commandLog.length, 3);
  assert.equal(await conflict.count(), 0);
  await review(check, ["1575,5", "625", "2200,5"]);
  assert.ok((await dialog.innerText()).includes(trainerName));
  await submit(3, "15:00", 157550, 220050);
  await focused(status(player, "Бронь подтверждена"));
  await player.reload();
  const booking = player.getByRole("article").filter({ hasText: "15:00–16:00" });
  await booking.waitFor();
  assert.match(await booking.innerText(), /2\s?200,5\s?₽/);
  assert.equal(commandLog.length, 4);
  console.log("D2 trainer selection: busy court excluded, same hour retained for comparison, exact new time, coach and court price after reload.");

  step("busy coach does not imply a busy court");
  const rejected = desk.waitForResponse(r => r.url() === origin + "/club/gateway" &&
    r.request().postDataJSON().command?.action === "book");
  await confirm.press("Enter");
  const reply = await rejected;
  assert.equal(reply.status(), 409);
  const data = await reply.json();
  assert.equal(data.error, "busy");
  assert.ok(!data.result && !data.receiptPrice);
  const free = data.calendar.slots.find(s => s.date === day && s.start === "15:00" && s.court === 3);
  assert.ok(free?.available && !free.availableCoaches.includes(5));
  const warning = status(desk, "В этот час тренер недоступен. Измените выбор тренера или времени.");
  await focused(warning);
  assert.equal(await status(desk, "Это время уже заняли.").count(), 0);
  assert.equal(await customer.inputValue(), "player");
  assert.equal(await staffCoach.inputValue(), "5");
  assert.ok(await button(desk, check).isDisabled());
  assert.equal(await otherCourt.count(), 0);
  await staffCoach.selectOption("none");
  await otherCourt.press("Space");
  await focused(otherCourt);
  assert.ok(await otherCourt.isChecked() && await button(desk, check).isEnabled());
  assert.equal(await warning.count(), 0);
  console.log("D2 coach conflict: court three still free, active player retained, no automatic booking.");
  console.log("D2 booking conflict: two stale prices, busy court, replacement hour, one priced booking after reload.");

  step("player reviews an unpaid move before another rate change");
  await press(booking, "Перенести");
  const transfer = player.getByRole("group", { name: /^Перенос № / });
  await transfer.waitFor();
  const candidate = hour(player, "16:00");
  await candidate.press("Space");
  await review(check, ["1575,5", "625", "2200,5"]);
  await press(rates.getByRole("listitem").filter({ hasText: "Корт 2 ·" }), "Изменить цену");
  await edit.locator("[name=coach]").fill("425");
  await press(edit, "Сохранить цену");
  await focused(status(rates, "Цена изменена · версия 10"));

  step("stale move keeps the original booking and both times");
  const moveReply = player.waitForResponse(r => r.url() === origin + "/club/gateway" &&
    r.request().postDataJSON().command?.action === "move");
  await press(dialog, "Подтвердить перенос");
  const move = await moveReply;
  assert.equal(move.status(), 409);
  const refused = await move.json();
  assert.equal(refused.error, "stale");
  assert.ok(!refused.result && !refused.receiptPrice);
  assert.equal(refused.calendar.bookings.length, 1);
  const original = refused.calendar.bookings[0];
  assert.equal(original.start, "15:00");
  assert.equal(original.price, 220050);
  assert.equal(original.payment, "unpaid");
  const { key, ...sent } = commandLog[4];
  assert.equal(refused.key, key);
  assert.ok(key && commandLog.slice(0, 4).every(previous => previous.key !== key));
  assert.deepEqual(sent, { action: "move", id: original.id, version: original.version,
    date: day, start: "16:00", court: 2, coach: true, coachId: 5, expectedCourtPrice: 157550, price: 220050 });
  const declined = status(player, "Цена изменилась. Перенос не выполнен.");
  await focused(declined);
  const text = await declined.innerText();
  const dateLabel = new Intl.DateTimeFormat("ru-RU", { day: "numeric", month: "long", timeZone: "UTC" })
    .format(new Date(day));
  assert.ok(text.includes("Текущая бронь · " + dateLabel + " · 15:00–16:00 · Корт 2"));
  assert.ok(text.includes("Новое время · " + dateLabel + " · 16:00–17:00 · Корт 2"));
  assert.doesNotMatch(text, /Сумма должна совпадать с оплатой/);
  assert.ok(await candidate.isChecked());

  step("a new review and escape do not move the booking");
  await review(next, ["1575,5", "425", "2000,5"]);
  await player.keyboard.press("Escape");
  await focused(button(player, next));
  await press(transfer, "Оставить как есть");
  await focused(date(player));
  assert.equal(await declined.count(), 0);
  await player.reload();
  await booking.waitFor();
  assert.match(await booking.innerText(), /2\s?200,5\s?₽/);
  assert.equal(commandLog.length, 5);
  console.log("D2 move conflict: both hours shown, new price reviewed, one unpaid booking at its original price after reload.");

  step("owner reviews two evening rates in one draft");
  await add.locator("[name=court]").selectOption("2");
  await add.locator("[name=from]").fill(day);
  await add.locator("[name=through]").fill(day);
  await add.locator("[name=start]").selectOption("17");
  await add.locator("[name=end]").selectOption("19");
  await add.locator("[name=amount]").fill("1750,25");
  await add.locator("[name=coach]").fill("0");
  await press(add, "Добавить интервал");
  const second = add.getByRole("group", { name: "Интервал 2", exact: true });
  await focused(second.locator("[name=start]"));
  assert.equal(await second.locator("[name=start]").inputValue(), "19");
  assert.equal(await second.locator("[name=end]").inputValue(), "21");
  await second.locator("[name=amount]").fill("2150");
  await second.locator("[name=coach]").fill("625");
  step("preview identifies an existing court rate without publishing");
  const path = origin + "/club/tariffs/data";
  const writes = [];
  rates.on("request", r => {
    if (r.url() === path && r.method() === "POST") writes.push(r.postDataJSON());
  });
  async function checkGroup(expected) {
    const pending = rates.waitForResponse(r => r.url() === path && r.request().postDataJSON().action === "preview");
    await press(add, "Проверить тарифы");
    const response = await pending;
    assert.equal(response.status(), 200);
    const result = await response.json();
    assert.equal(result.revision, 10);
    assert.deepEqual(result.conflict, expected);
    assert.ok(!("saved" in result));
    if (expected) assert.ok(!("prices" in result));
    else {
      const current = {court:180000,coach:80000,total:260000};
      assert.deepEqual(result.prices,[
        {row:1,start:17,end:19,current,proposed:{court:175025,coach:0,total:175025}},
        {row:2,start:19,end:21,current,proposed:{court:215000,coach:62500,total:277500}}
      ]);
    }
  }
  await second.locator("[name=start]").selectOption("16");
  await second.locator("[name=end]").selectOption("17");
  await checkGroup({ row: 2, date: day, court: 2, start: 16, end: 17, ruleStart: 9, ruleEnd: 17 });
  await focused(second.getByRole("alert").filter({ hasText: /Интервал 2.*16:00–17:00.*Корт 2/ }));
  assert.equal(await button(add, "Сохранить тарифы").count(), 0);
  await press(second, "К интервалу 2");
  await focused(second.locator("[name=start]"));
  await second.locator("[name=start]").selectOption("19");
  await second.locator("[name=end]").selectOption("21");
  await checkGroup(null);
  await focused(add.getByRole("heading", { name: "Проверьте интервалы" }));
  assert.deepEqual(await numbers(add),["1800","1750,25","800","0","2600","1750,25",
    "1800","2150","800","625","2600","2775"]);
  assert.deepEqual(writes.map(r => r.action), ["preview", "preview"]);
  assert.ok(writes.every(r => !("key" in r)));
  assert.deepEqual(writes[0].bands[0], writes[1].bands[0]);
  assert.deepEqual({ ...writes[0].bands[1], start: 19, end: 21 }, writes[1].bands[1]);
  writes.length = 0;
  console.log("D2 tariff preview: only row two overlaps, corrected without a write, still version 10.");
  step("lose grouped tariff response after commit");
  const verify = await loseReply(rates, path, "add", data =>
    data.saved === 11 && data.revision === 11 && data.history[0].added.length === 2);
  await press(add, "Сохранить тарифы");
  await focused(status(rates, "Ответ не получен"));
  verify();
  await rates.unroute(path);
  step("same grouped request restores original receipt");
  await press(rates, "Повторить");
  await focused(status(rates, "Тарифы добавлены · версия 11"));
  assert.equal(writes.length, 2);
  assert.deepEqual(writes[0], writes[1]);
  assert.ok(writes[0].key && writes[0].revision === 10);
  await rates.getByText("История изменений", { exact: true }).press("Enter");
  const latest = rates.locator("details li").first();
  const snapshot = latest.locator("summary");
  assert.equal(await snapshot.innerText(), "Версия 11 · 2 интервала");
  await snapshot.press("Enter");
  await focused(snapshot);
  assert.match(await latest.innerText(), /Условия на момент сохранения/);
  assert.match(await latest.innerText(), /17:00–19:00/);
  assert.match(await latest.innerText(), /19:00–21:00/);
  console.log("D2 grouped tariffs: two evening intervals, lost response, identical retry, one version.");
});
