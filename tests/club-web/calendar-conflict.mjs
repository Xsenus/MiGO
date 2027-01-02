// Local browser fixture. Calendar reads and booking attempts stay on this page.
import assert from "node:assert/strict";

export const requiredStates = ["same-total", "repriced", "occupied", "reselected", "lost", "confirmed", "retry",
  "move-split", "move-blocked", "move-refresh"];
const scenarios = new WeakMap();
const days = ["2028-02-28", "2028-02-29", "2028-03-01"];
const run = "58b70e95-7c09-486e-b8bb-5f24bec78b2f";
const trainer = "Александра Константинова-Разумовская";
const prices = [[160000, 210000], [170000, 210000], [187654, 230864]];

function calendar(state) {
  const [price, coachedPrice] = state.writes.length === 6 ? [190000, 230864] :
    state.writes.length === 7 ? [190000, state.repriced ? 260000 : 190000] : prices[Math.min(state.writes.length, 2)];
  const slots = days.flatMap(date => ["14:00", "15:00"].flatMap(start => [1, 2, 3].map(court => {
    const available = date !== days[1] || (court === 1
      ? state.writes.length < (start === "14:00" ? 3 : 4)
      : !(court === 2 && start === "15:00" && state.booking));
    return { date, start, court, price, coachedPrice, available, withCoach: available, elapsed: false,
      availableCoaches: available ? [5] : [] };
  })));
  return { days, slots, providers: ["local"], zone: "Asia/Novosibirsk", coachName: trainer,
    coaches: [{ id: 5, name: trainer, enabled: true, hours: Array(7).fill([9, 21]).flat() }],
    bookings: state.booking ? [state.booking] : [] };
}

export async function prepare(page) {
  const state = { writes: [], reads: 0, failRead: false };
  scenarios.set(page, state);
  await page.route("**/club/gateway", async route => {
    const { actor, command, lookup } = route.request().postDataJSON();
    if (actor !== "player" || lookup) return route.abort();
    const reply = { run, key: command?.key ?? null, lookup: false, result: null };
    if (!command) {
      state.reads++;
      if (state.failRead) {
        state.failRead = false;
        return route.fulfill({ status: 503, json: {} });
      }
    } else {
      state.writes.push(command);
      if (state.writes.length <= 4 || (command.action === "move" && [6, 7].includes(state.writes.length))) {
        const error = state.writes.length === 3 ? "busy" : "stale";
        return route.fulfill({ status: 409, json: { ...reply, calendar: calendar(state), error } });
      }
      if (state.writes.length !== 5) return route.abort();
      reply.result = { id: "c35aaa82-5d78-4d15-b866-822d68d02e46", number: "MG-0071", version: 1 };
      reply.receiptPrice = { currency: "RUB", court: 187654, coach: 43210, total: 230864 };
      state.booking = { ...reply.result, date: days[1], court: 2, start: "15:00", player: "Саша",
        coach: true, coachId: 5, price: 230864, status: "confirmed", payment: "unpaid", game: false,
        canAttend: false, canChange: true, fullRefund: true };
    }
    await route.fulfill({ json: { ...reply, calendar: calendar(state) } });
  });
}

export async function inspectStates(page, capture) {
  const state = scenarios.get(page);
  assert.equal(page.url(), new URL("/club", page.url()).href);
  const button = name => page.getByRole("button", { name, exact: true });
  const status = hasText => page.getByRole("status").filter({ hasText });
  const at = time => page.locator('input[name=slot][value="' + time + '-1"]');
  const date = page.locator('input[name=date][value="' + days[1] + '"]');
  const coach = page.locator("select[name=coach]");
  const review = "Проверить новую цену";
  const terms = "Проверить новые условия";
  const sameTotal = "Изменились цена корта и доплата за тренера.";
  const check = "К проверке";
  async function focused(node) {
    await node.waitFor();
    await page.waitForFunction(element => document.activeElement === element, await node.elementHandle());
  }
  async function submit(label, index, time, courtId = 1) {
    await button(label).press("Enter");
    const dialog = page.getByRole("dialog");
    await dialog.waitFor();
    assert.equal(state.writes.length, index);
    const [court, total] = prices[Math.min(index, 2)];
    const cost = await dialog.locator('dl[aria-label="Стоимость занятия"] dd').allInnerTexts();
    assert.deepEqual(cost.map(text => text.replace(/[\s₽]/g, "")), [
      ["1600", "500", "2100"], ["1700", "400", "2100"], ["1876,54", "432,1", "2308,64"],
    ][Math.min(index, 2)]);
    const response = page.waitForResponse(r => r.url() === new URL("/club/gateway", page.url()).href);
    await button("Забронировать корт").press("Enter");
    assert.equal((await response).status(), index < 4 ? 409 : 200);
    const { key, ...sent } = state.writes[index];
    assert.ok(key && state.writes.every((w, i) => i === index || w.key !== key));
    assert.deepEqual(sent, { action: "book", date: days[1], start: time, court: courtId, coach: true, coachId: 5,
      expectedCourtPrice: court, price: total });
  }

  await date.press("Space");
  await coach.selectOption("5");
  await at("14:00").press("Space");
  await submit(check, 0, "14:00");
  const split = status("Итого без изменений");
  await focused(split);
  assert.equal(await split.locator("strong").innerText(), sameTotal + " Бронь не создана.");
  assert.doesNotMatch(await split.innerText(), /Текущая бронь|Новое время/);
  assert.match(await split.innerText(), /Корт · было 1\s?600\s?₽, теперь 1\s?700\s?₽/);
  assert.match(await split.innerText(), /Тренер · было 500\s?₽, теперь 400\s?₽/);
  assert.match(await split.innerText(), /Итого без изменений · 2\s?100\s?₽/);
  assert.equal(await button(review).count(), 0);
  await capture("same-total");
  await submit(terms, 1, "14:00");
  const changed = status("Цена изменилась. Бронь не создана.");
  await focused(changed);
  assert.match(await changed.innerText(), /Корт · было 1\s?700\s?₽, теперь 1\s?876,54\s?₽/);
  assert.match(await changed.innerText(), /Тренер · было 400\s?₽, теперь 432,1\s?₽/);
  assert.match(await changed.innerText(), /Итого · было 2\s?100\s?₽, теперь 2\s?308,64\s?₽/);
  assert.equal(await button(terms).count(), 0);
  await capture("repriced");
  await submit(review, 2, "14:00");
  const busy = status("Это время уже заняли.");
  await focused(busy);
  assert.ok(await button(check).isDisabled());
  assert.equal(await button(review).count(), 0);
  assert.equal(await page.locator('input[name=slot]:checked').count(), 0);
  assert.ok(await date.isChecked());
  assert.equal(await coach.inputValue(), "5");
  await capture("occupied");
  await at("15:00").press("Space");
  await focused(at("15:00"));
  assert.ok(await at("15:00").isChecked() && await button(check).isEnabled());
  assert.equal(await busy.count(), 0, "The old conflict still labels the newly selected free hour as occupied");
  await capture("reselected");
  await submit(check, 3, "15:00");
  // The tariff check can return stale before the availability check for the same slot.
  await focused(busy);
  assert.ok(await button(check).isDisabled());
  assert.equal(await button(review).count(), 0);
  assert.equal(await at("15:00").count(), 0);
  await capture("lost");
  await page.locator('input[name=slot][value="15:00-2"]').press("Space");
  assert.equal(await busy.count(), 0);
  await submit(check, 4, "15:00", 2);
  await focused(status("Бронь подтверждена"));
  const record = page.getByRole("article").filter({ hasText: "MG-0071" });
  await record.waitFor();
  assert.match(await record.innerText(), /15:00–16:00/);
  await capture("confirmed");

  state.failRead = true;
  await button("Обновить").press("Enter");
  await focused(status("Не удалось обновить расписание."));
  await capture("retry");
  const reads = state.reads;
  await button("Обновить расписание").press("Enter");
  await focused(date);
  assert.equal(state.reads, reads + 1);
  assert.equal(await record.count(), 1);
  assert.equal(state.writes.length, 5);

  // The next calendar read returns a paid fixture. No payment is submitted.
  state.booking = { ...state.booking, payment: "paid", version: 2 };
  await button("Обновить").press("Enter");
  await record.getByRole("button", { name: "Оплатить", exact: true }).waitFor({ state: "detached" });
  await record.getByRole("button", { name: "Перенести", exact: true }).press("Enter");
  const transfer = page.getByRole("group", { name: "Перенос № MG-0071", exact: true });
  await transfer.waitFor();
  assert.match(await transfer.innerText(), /15:00–16:00 · Корт 2/);
  const candidate = page.locator('input[name=slot][value="14:00-2"]');
  await candidate.press("Space");
  async function move(label, courtPrice) {
    const index = state.writes.length;
    await button(label).press("Enter");
    const dialog = page.getByRole("dialog");
    await dialog.waitFor();
    assert.match(await dialog.innerText(), /15:00–16:00, корт 2/);
    const amounts = await dialog.locator('dl[aria-label="Стоимость занятия"] dd').allInnerTexts();
    assert.deepEqual(amounts.map(t => t.replace(/[\s₽]/g, "")), index === 5 ?
      ["1876,54", "432,1", "2308,64"] : ["1900", "408,64", "2308,64"]);
    const response = page.waitForResponse(r => r.url() === new URL("/club/gateway", page.url()).href);
    await button("Подтвердить перенос").press("Enter");
    assert.equal((await response).status(), 409);
    const { key, ...sent } = state.writes[index];
    assert.ok(key && state.writes.every((w, i) => i === index || w.key !== key));
    assert.deepEqual(sent, { action: "move", id: state.booking.id, version: 2, date: days[1],
      start: "14:00", court: 2, coach: true, coachId: 5, expectedCourtPrice: courtPrice, price: 230864 });
  }
  await move(check, 187654);
  async function compareMove(notice, proposedDay, proposedHour) {
    // A soft line break before the inline time can change innerText on narrow screens.
    // Require two complete, visible rows and check their individual time ranges as well.
    for (const [label, date, timeAndCourt, suffix] of [
      ["Текущая бронь", "29 февраля", "15:00–16:00 · Корт 2", ""],
      ["Новое время", proposedDay, proposedHour, " · " + trainer],
    ]) {
      const expected = [label, date, timeAndCourt].join(" · ") + suffix;
      const row = notice.getByText(expected, { exact: true });
      assert.ok(await row.isVisible(), expected);
      assert.ok(await row.getByText(label, { exact: true }).isVisible());
      assert.ok(await row.getByText(timeAndCourt, { exact: true }).isVisible());
    }
  }
  const revised = status(sameTotal + " Перенос не выполнен.");
  await focused(revised);
  await compareMove(revised, "29 февраля", "14:00–15:00 · Корт 2");
  assert.doesNotMatch(await revised.innerText(), /Сумма должна совпадать/);
  assert.match(await revised.innerText(), /Тренер · было 432,1\s?₽, теперь 408,64\s?₽/);
  assert.match(await revised.innerText(), /Итого без изменений · 2\s?308,64\s?₽/);
  assert.ok(await candidate.isChecked());
  await capture("move-split");
  await page.keyboard.press("Tab");
  await focused(button(terms));
  await page.keyboard.press("Enter");
  await page.getByRole("dialog").waitFor();
  await page.keyboard.press("Escape");
  await focused(button(terms));
  assert.equal(state.writes.length, 6);
  await move(terms, 190000);
  const blocked = status("Цена изменилась. Перенос не выполнен.");
  await focused(blocked);
  const message = await blocked.innerText();
  await compareMove(blocked, "29 февраля", "14:00–15:00 · Корт 2");
  assert.match(message, /Сумма должна совпадать с оплатой/);
  assert.match(message, /Корт без изменений · 1\s?900\s?₽/);
  assert.match(message, /Тренер · было 408,64\s?₽, теперь без доплаты/);
  assert.match(message, /Итого · было 2\s?308,64\s?₽, теперь 1\s?900\s?₽/);
  assert.match(message, /Для переноса выберите время за 2\s?308,64\s?₽/);
  assert.equal(await button(terms).count() + await button(review).count(), 0);
  assert.ok(await button(check).isDisabled());
  await capture("move-blocked");
  await button("Оставить как есть").press("Enter");
  await focused(date);
  assert.equal(await transfer.count() + await blocked.count(), 0);
  assert.equal(state.writes.length, 7);

  // A refresh on another day is not a rejected command. Keep the actual booking in view.
  await record.getByRole("button", { name: "Перенести", exact: true }).press("Enter");
  await transfer.waitFor();
  const tomorrow = page.locator('input[name=date][value="' + days[2] + '"]');
  await tomorrow.press("Space");
  assert.equal(await blocked.count(), 0);
  const anotherCourt = page.locator('input[name=slot][value="15:00-3"]');
  await anotherCourt.press("Space");
  assert.ok(await anotherCourt.isChecked());
  state.repriced = true;
  await button("Обновить").press("Enter");
  const refreshed = status("Цена изменилась.");
  await focused(refreshed);
  const newTerms = await refreshed.innerText();
  await compareMove(refreshed, "1 марта", "15:00–16:00 · Корт 3");
  assert.doesNotMatch(newTerms, /Перенос не выполнен|Бронь не создана/);
  assert.match(newTerms, /Итого · было 1\s?900\s?₽, теперь 2\s?600\s?₽/);
  assert.match(newTerms, /Сумма должна совпадать с оплатой/);
  assert.match(newTerms, /Для переноса выберите время за 2\s?308,64\s?₽/);
  assert.ok(await anotherCourt.isChecked() && await button(check).isDisabled());
  assert.equal(state.writes.length, 7);
  await capture("move-refresh");
  await button("Оставить как есть").press("Enter");
  await focused(tomorrow);
  assert.equal(await transfer.count() + await refreshed.count(), 0);
  assert.match(await record.innerText(), /15:00–16:00/);
  assert.match(await record.innerText(), /2\s?308,64\s?₽/);
  assert.equal(await record.count(), 1);
  assert.equal(state.writes.length, 7);
}
