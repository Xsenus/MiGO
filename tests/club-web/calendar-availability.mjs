// A changing local calendar. Only the server fixture decides whether an hour has elapsed.
import assert from "node:assert/strict";

export const requiredStates = ["elapsed", "trainer", "available", "ended", "rolled"];
const fixture = new WeakMap();
const days = ["2028-02-29", "2028-03-01", "2028-03-02"];
const run = "9ac82650-d2bc-42ec-b63b-d0f08cd9b510";
const trainer = "Александра Константинова-Разумовская";

function calendar(state) {
  const dates = state.rolled ? days.slice(2) : days;
  const slots = dates.flatMap(date => ["14:00", "15:00"].flatMap(start => [1, 2].map(court => {
    const elapsed = date === days[0] && (state.writes.length === 2 || state.started && start === "14:00");
    const withCoach = !elapsed && !(state.writes.length && date === days[0] && start === "15:00");
    const price = state.writes.length === 2 ? 150000 : 120000;
    return { date, start, court, price, coachedPrice: price + 80000, available: !elapsed, withCoach, elapsed,
      availableCoaches: withCoach ? [5] : [] };
  })));
  return { days: dates, slots, providers: ["local"], zone: "Asia/Novosibirsk", coachName: trainer,
    coaches: [{ id: 5, name: trainer, enabled: true, hours: Array(7).fill([9, 21]).flat() }], bookings: [] };
}

export async function prepare(page) {
  const state = { started: false, rolled: false, writes: [] };
  fixture.set(page, state);
  await page.route("**/club/gateway", async route => {
    const { actor, command, lookup } = route.request().postDataJSON();
    if (actor !== "player" || lookup) return route.abort();
    if (command) state.writes.push(command);
    const error = command && (state.writes.length === 1 ? "busy" : "stale");
    await route.fulfill({ status: command ? 409 : 200,
      json: { run, key: command?.key ?? null, lookup: false, result: null, error, calendar: calendar(state) } });
  });
}

export async function inspectStates(page, capture) {
  assert.equal(page.url(), new URL("/club", page.url()).href);
  const state = fixture.get(page);
  const button = name => page.getByRole("button", { name, exact: true });
  const review = button("К проверке");
  const coach = page.locator("select[name=coach]");
  const date = page.locator('input[name=date]:checked');
  const chosen = page.locator('input[name=slot]:checked');
  const hour = time => page.locator('input[name=slot][value="' + time + '-1"]');
  const feedback = page.getByRole("status").filter({ has: button("Обновить расписание") });
  async function check(reason, day, id) {
    await feedback.waitFor();
    await page.waitForFunction(node => document.activeElement === node, await feedback.elementHandle());
    assert.ok((await feedback.innerText()).includes(reason), id);
    assert.equal(await date.inputValue(), day);
    assert.equal(await chosen.count(), 0);
    assert.ok(await review.isDisabled());
    assert.equal(await button("Проверить новую цену").count(), 0);
    assert.equal(await button("Проверить новые условия").count(), 0);
    await capture(id);
  }
  async function confirm(coached) {
    await review.press("Enter");
    const reply = page.waitForResponse(r => r.url() === new URL("/club/gateway", page.url()).href);
    await button("Забронировать корт").press("Enter");
    assert.equal((await reply).status(), 409);
    const { key, ...command } = state.writes.at(-1);
    assert.ok(key);
    assert.deepEqual(command, { action: "book", date: days[0], start: "15:00", court: 1, coach: coached,
      ...(coached ? { price: 200000, coachId: 5, expectedCourtPrice: 120000 } : { price: 120000 }) });
  }

  await coach.selectOption("5");
  await hour("14:00").press("Space");
  state.started = true;
  await button("Обновить").press("Enter");
  const elapsed = "Это время уже прошло. Выберите другой час.";
  await check(elapsed, days[0], "elapsed");
  assert.equal(await hour("14:00").count(), 0);
  assert.equal(await coach.inputValue(), "5");
  assert.equal(state.writes.length, 0);

  await hour("15:00").press("Space");
  await confirm(true);
  await check("В этот час тренер недоступен. Измените выбор тренера или времени.", days[0], "trainer");
  assert.equal(await coach.inputValue(), "5");
  assert.equal(await hour("15:00").count(), 0);

  await coach.selectOption("none");
  assert.equal(await feedback.count(), 0);
  await hour("15:00").press("Space");
  assert.equal(await feedback.count(), 0);
  assert.equal(await chosen.inputValue(), "15:00-1");
  assert.ok(await review.isEnabled());
  assert.equal(state.writes.length, 1);
  await capture("available");

  await confirm(false);
  await check(elapsed, days[0], "ended");
  assert.equal(await page.getByText("День завершён", { exact: true }).count(), 1);
  await page.locator('input[name=date][value="' + days[1] + '"]').press("Space");
  await hour("14:00").press("Space");
  state.rolled = true;
  await button("Обновить").press("Enter");
  await check("Выбранный день больше не входит в расписание. Выберите время заново.", days[2], "rolled");
  await hour("14:00").press("Space");
  assert.equal(await feedback.count(), 0);
  assert.equal(await chosen.inputValue(), "14:00-1");
  assert.equal(state.writes.length, 2);
  assert.notEqual(state.writes[0].key, state.writes[1].key);
}
