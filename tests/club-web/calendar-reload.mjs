// An isolated page and tab store per browser profile, with a synthetic D2 gateway.
import assert from "node:assert/strict";

export const requiredStates = ["offline", "reconnected", "split", "retry", "new-price", "review",
  "receipt", "paid-move", "reset", "trainer"];
const fixtures = new WeakMap();
const days = ["2028-02-28", "2028-02-29", "2028-03-01"];
const trainer = "Александра Константинова-Разумовская";
const result = { id: "c35aaa82-5d78-4d15-b866-822d68d02e46", number: "MG-0071", version: 1 };

function calendar(state) {
  const [price, coachedPrice] = state.prices;
  const slots = days.flatMap(date => ["14:00", "15:00"].flatMap(start => [1, 2, 3].map(court => {
    const available = !state.booking || date !== days[1] || start !== "14:00" || court !== 1;
    const withCoach = available && !state.unavailable;
    return { date, start, court, price, coachedPrice, available, withCoach, elapsed: false,
      availableCoaches: withCoach ? [5] : [] };
  })));
  return { days, slots, providers: ["local"], zone: "Asia/Novosibirsk", coachName: trainer,
    coaches: [{ id: 5, name: trainer, enabled: true, hours: Array(7).fill([9, 21]).flat() }],
    bookings: state.booking ? [state.booking] : [] };
}

export async function prepare(page) {
  const state = { run: "58b70e95-7c09-486e-b8bb-5f24bec78b2f", prices: [160000, 210000], operations: [] };
  fixtures.set(page, state);
  await page.route("**/club/gateway", async route => {
    const body = route.request().postDataJSON();
    if (body.command || body.lookup) state.operations.push(body);
    if (body.actor !== "player") return route.abort();
    if (body.command) {
      // The write succeeded but the browser never received the reply.
      state.booking = { ...result, date: days[1], court: 1, start: "14:00", player: "Саша",
        coach: true, coachId: 5, price: 230864, status: "confirmed", payment: "paid", game: false,
        canAttend: false, canChange: true, fullRefund: true };
      return route.fulfill({ status: 503, json: {} });
    }
    if (state.failRead) {
      state.failRead = false;
      return route.fulfill({ status: 503, json: {} });
    }
    const receipt = body.lookup ? { key: body.lookup.key, lookup: true, result,
      receiptPrice: { currency: "RUB", court: 187654, coach: 43210, total: 230864 } }
      : { key: null, lookup: false, result: null };
    await route.fulfill({ json: { ...receipt, run: state.run, calendar: calendar(state) } });
  });
}

export async function inspectStates(page, capture) {
  const state = fixtures.get(page);
  assert.equal(page.url(), new URL("/club", page.url()).href);
  assert.equal(await page.locator("main#club [data-club-calendar]:visible").count(), 1);
  const button = name => page.getByRole("button", { name, exact: true });
  const status = hasText => page.getByRole("status").filter({ hasText });
  const date = page.locator('input[name=date][value="' + days[1] + '"]');
  const hour = time => page.locator('input[name=slot][value="' + time + '-1"]');
  const coach = page.locator("select[name=coach]");
  const terms = button("Проверить новые условия");
  const price = button("Проверить новую цену");
  const dialog = page.getByRole("dialog");
  async function focused(node) {
    await node.waitFor();
    await page.waitForFunction(element => document.activeElement === element, await node.elementHandle());
  }
  async function review(amounts) {
    await page.keyboard.press("Enter");
    await dialog.waitFor();
    const cost = await dialog.locator('dl[aria-label="Стоимость занятия"] dd').allInnerTexts();
    assert.deepEqual(cost.map(text => text.replace(/[\s₽]/g, "")), amounts);
    assert.deepEqual(state.operations, []);
  }
  async function cleared(reason, id) {
    await focused(status(reason));
    assert.equal(await page.locator("input[name=slot]:checked").count(), 0);
    assert.ok(await button("К проверке").isDisabled());
    assert.equal(await terms.count() + await price.count(), 0);
    await capture(id);
  }

  await date.press("Space");
  await coach.selectOption("5");
  await hour("14:00").press("Space");
  const check = button("К проверке");
  await check.press("Enter");
  await dialog.waitFor();
  await button("Забронировать корт").focus();
  try {
    await page.context().setOffline(true);
    await focused(status("Нет сети."));
    assert.equal(await dialog.count(), 0);
    assert.ok(await check.isDisabled() && await hour("14:00").isChecked());
    await capture("offline");
  } finally { await page.context().setOffline(false); }
  await focused(status("Связь восстановлена."));
  assert.ok(await check.isDisabled());
  await capture("reconnected");
  state.failRead = true;
  await page.keyboard.press("Tab");
  await focused(button("Сверить расписание"));
  await page.keyboard.press("Enter");
  await focused(status("Не удалось обновить расписание."));
  assert.ok(await check.isDisabled());
  await button("Обновить расписание").press("Enter");
  await focused(date);
  assert.ok(await check.isEnabled() && await hour("14:00").isChecked());
  assert.deepEqual(state.operations, []);

  state.prices = [170000, 210000];
  await page.reload();
  const split = status("Итого без изменений");
  await focused(split);
  assert.ok(await hour("14:00").isChecked());
  assert.equal(await coach.inputValue(), "5");
  assert.match(await split.innerText(), /Корт · было 1\s?600\s?₽, теперь 1\s?700\s?₽/);
  assert.match(await split.innerText(), /Тренер · было 500\s?₽, теперь 400\s?₽/);
  await capture("split");
  await page.keyboard.press("Tab");
  await focused(terms);
  await review(["1700", "400", "2100"]);
  await page.keyboard.press("Escape");
  await focused(terms);

  // After a price alert the existing refresh action must remain reachable by keyboard.
  await terms.press("Enter");
  await dialog.waitFor();
  try {
    await page.context().setOffline(true);
    await focused(status("Нет сети."));
  } finally { await page.context().setOffline(false); }
  await focused(split);
  assert.ok(await terms.isDisabled() && await check.isDisabled());
  await page.keyboard.press("Tab");
  await focused(button("Обновить расписание"));
  await page.keyboard.press("Enter");
  await focused(split);
  assert.ok(await terms.isEnabled());
  assert.deepEqual(state.operations, []);

  state.prices = [187654, 230864];
  state.failRead = true;
  await page.reload();
  await focused(status("Не удалось обновить расписание."));
  assert.equal(await page.locator("[data-club-calendar]").count(), 0);
  await capture("retry", { url: "/club", ready: "main#club > div[role=status]" });
  await button("Обновить расписание").press("Enter");
  const changed = status("Цена изменилась.");
  await focused(changed);
  assert.match(await changed.innerText(), /Корт · было 1\s?600\s?₽, теперь 1\s?876,54\s?₽/);
  assert.match(await changed.innerText(), /Итого · было 2\s?100\s?₽, теперь 2\s?308,64\s?₽/);
  assert.doesNotMatch(await changed.innerText(), /Бронь не создана|Перенос не выполнен/);
  await capture("new-price");
  // Two explicit refreshes in an open calendar must compare consecutive editions.
  for (const [prices, before, now] of [
    [[190000, 240000], "1 876,54", "1 900"], [[187654, 230864], "1 900", "1 876,54"],
  ]) {
    state.prices = prices;
    await button("Обновить").press("Enter");
    await focused(changed);
    assert.ok((await changed.innerText()).replace(/\s+/g, " ").includes("Корт · было " + before + " ₽, теперь " + now + " ₽"));
  }
  await page.keyboard.press("Tab");
  await focused(price);
  await review(["1876,54", "432,1", "2308,64"]);
  await capture("review");
  await button("Забронировать корт").press("Enter");
  await focused(status("Ответ не получен"));
  assert.equal(state.operations.length, 1);
  const { key, ...sent } = state.operations[0].command;
  assert.ok(key);
  assert.deepEqual(sent, { action: "book", date: days[1], start: "14:00", court: 1, coach: true, coachId: 5,
    expectedCourtPrice: 187654, price: 230864 });
  await page.reload();
  await focused(status("Бронь подтверждена · № MG-0071"));
  assert.deepEqual(state.operations, [{ actor: "player", requirePublic: true, run: state.run, command: { key, ...sent } },
    { actor: "player", requirePublic: true, run: state.run, lookup: { key, ...sent } }]);
  assert.equal(await changed.count(), 0);
  await capture("receipt");

  await button("Перенести").press("Enter");
  await hour("15:00").press("Space");
  state.prices = [190000, 240000];
  await page.reload();
  await focused(status("Сумма должна совпадать с оплатой."));
  assert.equal(await price.count() + await terms.count(), 0);
  assert.ok(await button("К проверке").isDisabled());
  await capture("paid-move");
  state.run = "d712def7-8fa4-49e3-880a-79d28cd3e562";
  state.booking = undefined;
  await page.reload();
  await cleared("Тестовый клуб перезапущен.", "reset");
  await coach.selectOption("5");
  await hour("14:00").press("Space");
  state.unavailable = true;
  state.prices = [191000, 240000];
  await page.reload();
  await cleared("В этот час тренер недоступен.", "trainer");
  assert.equal(state.operations.length, 2);
}
