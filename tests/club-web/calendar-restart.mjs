// Loopback-only D2 staff calendar. A new process may read a receipt, never replay the old write.
import assert from "node:assert/strict";
import { paintedFocus } from "./stand/painted-focus.mjs";

export const requiredStates = ["lost", "failed", "denied", "recovered", "absent", "late", "closed"];
const sessions = new WeakMap();
const guid = n => "43000000-0000-0000-0000-" + String(n).padStart(12, "0");
const partition = guid(1);
const slot = "migo.local-club.v2." + partition + ".admin.pending";
const days = ["2044-01-15", "2044-01-16"];
const name = "Александра Константинова-Разумовская";
const result = { id: guid(2), number: "MG-0042", version: 1 };
const receiptPrice = { currency: "RUB", court: 187654, coach: 43210, total: 230864 };

function calendar(found) {
  const slots = days.flatMap(date => ["14:00", "16:00"].flatMap(start => [1, 2, 3].map(court => {
    const available = !found || date !== days[1] || start !== "16:00" || court !== 3;
    return { date, start, court, available, withCoach: available, availableCoaches: available ? [5] : [],
      price: 187654, coachedPrice: 230864, elapsed: false };
  })));
  const booking = { ...result, date: days[1], start: "16:00", court: 3, version: 2, game: false,
    price: 210000, coach: true, coachId: 5, player: "Саша", payment: "unpaid", status: "confirmed",
    canAttend: false, canChange: true, fullRefund: true };
  return { days, slots, providers: ["local"], zone: "Asia/Novosibirsk", coachName: name, players: ["player"],
    bookings: found ? [booking] : [], coaches: [{ id: 5, name, enabled: true, hours: Array(7).fill([9, 21]).flat() }] };
}

export async function prepare(page) {
  const state = { run: guid(3), calls: [], mode: "lost" };
  sessions.set(page, state);
  await page.route("**/club/staff/data", route => route.fulfill({ json: {
    actor: "admin", name, view: "a".repeat(32), calendarPartition: partition } }));
  await page.route("**/club/gateway", route => {
    const body = route.request().postDataJSON();
    const cmd = body.command ?? body.lookup;
    if (cmd) state.calls.push(body);
    const reply = { run: state.run, key: cmd?.key ?? null, lookup: !!body.lookup, result: null, calendar: calendar(false) };
    if (!cmd) return route.fulfill({ json: reply });
    if (body.run !== state.run || state.mode === "again") {
      if (body.run === state.run) state.run = guid(5);
      return route.fulfill({ status: 409, json: { ...reply, run: state.run, error: "reset" } });
    }
    if (state.mode === "lost") return route.fulfill({ status: 503, json: {} });
    if (state.mode === "denied") return route.fulfill({ status: 403, json: { error: "denied" } });
    if (state.mode === "absent") return route.fulfill({ json: reply });
    const price = state.mode === "wrong" ? { ...receiptPrice, court: 180000, coach: 50864 } : receiptPrice;
    return route.fulfill({ json: { ...reply, calendar: calendar(true), receiptPrice: price, result } });
  });
}

export async function inspectStates(page, capture) {
  const state = sessions.get(page);
  assert.equal(page.url(), new URL("/club", page.url()).href);
  const calendar = page.locator("main#club [data-club-calendar]");
  assert.equal(await calendar.count(), 1);
  const hour = calendar.locator('input[name=slot][value="14:00-1"]');
  const button = name => page.getByRole("button", { name, exact: true });
  const check = button("Проверить результат");
  const finish = button("Завершить сверку");
  const saved = () => page.evaluate(key => sessionStorage.getItem(key), slot);
  async function focused(node) {
    await node.waitFor();
    await page.waitForFunction(el => document.activeElement === el, await node.elementHandle());
  }
  async function feedback(text, id, hidden = false) {
    const status = page.locator("main#club > div[role=status]").filter({ hasText: text });
    await focused(status);
    assert.equal(await calendar.count(), hidden ? 0 : 1);
    assert.equal(await button("Повторить запрос").count(), 0);
    if (id) {
      await paintedFocus(status);
      await capture(id, hidden ? { url: "/club", ready: "main#club > div[role=status]" } : undefined);
    }
    return status;
  }
  async function submit() {
    await page.locator('input[name=date][value="' + days[1] + '"]').press("Space");
    await page.locator("select[name=coach]").selectOption("5");
    await hour.press("Space");
    await button("К проверке").press("Enter");
    await button("Забронировать корт").press("Enter");
  }

  await submit();
  await feedback("Ответ не получен", "lost");
  const raw = await saved();
  const { command, run } = JSON.parse(raw);
  assert.ok(command.key && command.expectedCourtPrice === 187654 && command.price === 230864);
  assert.deepEqual(state.calls, [{ actor: "admin", command, run }]);
  const read = run => ({ actor: "admin", lookup: command, run });
  state.run = guid(4);
  await page.reload();
  await feedback("Не удалось сверить", "failed", true);
  assert.deepEqual(state.calls.slice(1), [read(run), read(state.run)]);
  for (const mode of ["wrong", "again", "denied"]) {
    state.mode = mode;
    const before = state.run;
    await check.press("Enter");
    await feedback(mode === "denied" ? "Доступ ограничен" : "Не удалось сверить", mode === "denied" ? mode : null, true);
    assert.deepEqual(state.calls.slice(-2), [read(run), read(before)]);
    assert.equal(await saved(), raw);
    assert.equal(await finish.count(), 0);
  }
  state.mode = "found";
  await page.keyboard.press("Tab");
  await focused(check);
  await page.keyboard.press("Enter");
  const receipt = await feedback("После перезапуска найдена квитанция", "recovered");
  const text = (await receipt.innerText()).replace(/\s+/g, " ");
  assert.match(text, /MG-0042.*1 876,54 ₽.*432,1 ₽.*2 308,64 ₽.*16:00–17:00 · Корт 3/);
  assert.equal(await saved(), null);
  assert.deepEqual(state.calls.slice(1), [4, 4, 4, 5, 5].flatMap(n => [read(run), read(guid(n))]));

  // The process may also change just before submit. An empty lookup is not permission to resend.
  for (const late of [true, false]) {
    const previous = state.run;
    state.run = guid(late ? 6 : 8);
    state.mode = "absent";
    const start = state.calls.length;
    await submit();
    await feedback("После перезапуска квитанция не найдена", late ? "absent" : null);
    const pending = await saved();
    const operation = JSON.parse(pending);
    assert.equal(operation.run, previous);
    const lookup = run => ({ actor: "admin", lookup: operation.command, run });
    assert.deepEqual(state.calls.slice(start), [{ actor: "admin", ...operation }, lookup(state.run)]);
    assert.ok(await hour.isDisabled());
    assert.ok(await button("К проверке").isDisabled());
    await page.keyboard.press("Tab");
    await focused(check);
    await page.keyboard.press("Tab");
    await focused(finish);
    if (late) state.mode = "found";
    else state.run = guid(9);
    await page.keyboard.press("Enter");
    if (late) await feedback("После перезапуска найдена квитанция", "late");
    else {
      await feedback("После перезапуска квитанция не найдена");
      assert.equal(await saved(), pending);
      await finish.press("Enter");
      await feedback("Сверка завершена", "closed");
      assert.equal(await page.locator("input[name=slot]:checked").count(), 0);
    }
    const pair = [lookup(previous), lookup(state.run)];
    assert.deepEqual(state.calls.slice(start + 2), late ? pair : [...pair, ...pair]);
    assert.equal(await saved(), null);
    assert.ok(await hour.isEnabled());
  }
  assert.equal(state.calls.filter(body => body.command).length, 3);
}
