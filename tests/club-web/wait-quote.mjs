// A coached offer changes split after review without changing the amount due.
import assert from "node:assert/strict";
import { paintedFocus } from "./stand/painted-focus.mjs";

export const requiredStates = ["original", "changed", "missing", "large", "new-price", "unverified", "verified"];
const pages = new WeakMap();
const guid = n => "86000000-0000-4000-8000-" + String(n).padStart(12, "0");
const run = guid(1), id = guid(2), invitation = guid(3), clientPartition = guid(4);
const date = "2028-02-29", start = "14:00", court = 2, price = 200000;
const number = "MG-1234567890123456789";
const result = { id: guid(5), number, version: 1 };

export async function prepare(page) {
  const state = { rent: 120000, calls: [], stored: null };
  pages.set(page, state);
  await page.route("**/club/staff/data", route => route.fulfill({ status: 403, json: { error: "denied" } }));
  await page.route("**/club/wait/data", route => {
    const row = { id, revision: 1, date, start, court, coach: true, waitingCount: 0,
      waiting: false, canRejoin: true, policy: { order: "fifo", rejoin: true, minutes: 15 },
      free: !state.stored, booked: !!state.stored, reserved: !state.stored, price: state.total ?? price,
      courtPrice: state.missing ? undefined : state.rent,
      offer: state.stored ? null : { id: invitation, until: date + "T13:30:00+07:00" } };
    return route.fulfill({ json: { run, clientPartition, board: [row], key: null, changed: null } });
  });
  await page.route("**/club/gateway", route => {
    const body = route.request().postDataJSON();
    state.calls.push(body);
    const cmd = body.command ?? body.lookup;
    const stale = body.command && cmd.expectedCourtPrice !== undefined && cmd.expectedCourtPrice !== state.rent;
    if (body.command && !stale) state.stored = cmd;
    const calendar = { clientPartition, days: [date], slots: [], zone: "Asia/Novosibirsk",
      coachName: "Александра Константинова-Разумовская",
      bookings: state.stored ? [{ ...result, date, start, court, price, version: 1, status: "confirmed",
        coach: true, payment: "unpaid", player: "Саша", game: false, canChange: true, canAttend: false, fullRefund: true }] : [] };
    const reply = { run, key: cmd.key, lookup: !!body.lookup, calendar, result: null };
    if (stale) return route.fulfill({ status: 409, json: { ...reply, error: "stale" } });
    // The first acknowledgement echoes the obsolete split. Only lookup provides the right one.
    const rent = body.lookup ? state.rent : 120000;
    return route.fulfill({ json: { ...reply, result, receiptPrice: {
      currency: "RUB", total: price, court: rent, coach: price - rent } } });
  });
}

export async function inspectStates(page, capture) {
  const state = pages.get(page);
  const url = "/club/wait";
  assert.equal(page.url(), new URL(url, page.url()).href);
  const ready = "main[data-club-wait] [data-wait-ready]";
  const status = "main[data-club-wait] > div[role=status]";
  const message = page.locator(status);
  const dialog = page.getByRole("dialog");
  const button = name => page.getByRole("button", { name, exact: true });
  const review = "Принять приглашение";
  const send = async () => {
    const [response] = await Promise.all([page.waitForResponse(r => r.url().endsWith("/club/gateway")),
      button("Подтвердить бронь").press("Enter")]);
    return response.status();
  };
  const costs = async root => (await root.locator("dl").innerText()).replace(/\s/g, "");
  const refresh = async () => {
    const [response] = await Promise.all([page.waitForResponse(r => r.url().endsWith("/club/wait/data")),
      button("Обновить").press("Enter")]);
    assert.equal(response.status(), 200);
    await page.locator(ready + ":enabled button:enabled").filter({ hasText: review }).waitFor();
    await button(review).press("Enter");
    await dialog.waitFor();
  };
  await button(review).press("Enter");
  await dialog.waitFor();
  assert.equal(await costs(dialog), "Арендакорта1200₽Тренер800₽Итого2000₽");
  await capture("original");
  state.rent = price;
  assert.equal(await send(), 409, "The total stayed the same but the reviewed court price changed");
  assert.equal(state.stored, null);
  const original = state.calls[0].command;
  assert.equal(original.expectedCourtPrice, 120000);
  assert.equal(original.price, price);
  await button("Обновить список").waitFor();
  await paintedFocus(message);
  await capture("changed", { url, ready: status });

  state.missing = true;
  await button("Обновить список").press("Enter");
  await button("Отказаться").waitFor();
  assert.ok(await button(review).isDisabled());
  assert.equal(state.calls.length, 1);
  await capture("missing", { url, ready });
  state.missing = false;
  state.rent = 99999999;
  state.total = 199999998;
  await refresh();
  assert.equal(await costs(dialog), "Арендакорта999999,99₽Тренер999999,99₽Итого1999999,98₽");
  await capture("large");
  await page.keyboard.press("Escape");
  await dialog.waitFor({ state: "hidden" });
  assert.equal(await button(review).evaluate(n => n === document.activeElement), true);
  assert.equal(state.calls.length, 1);
  state.rent = state.total = price;
  await refresh();
  const expected = "Арендакорта2000₽ТренерБездоплатыИтого2000₽";
  assert.equal(await costs(dialog), expected);
  await capture("new-price");
  assert.equal(await send(), 200);
  const command = state.stored;
  assert.deepEqual(command, { ...original, key: command.key, expectedCourtPrice: price });
  assert.notEqual(command.key, original.key);
  assert.equal(command.invitation, invitation);
  await button("Проверить бронь").waitFor();
  assert.equal(await costs(message), expected);
  assert.ok(!(await message.innerText()).includes(number));
  assert.equal(await button("Повторить запрос").count(), 0);
  await paintedFocus(message);
  await capture("unverified", { url, ready: status });

  await page.reload();
  await message.getByText(/Бронь подтверждена/).waitFor();
  assert.ok((await message.innerText()).includes(number));
  assert.equal(state.calls.length, 3);
  assert.deepEqual(state.calls[2], { actor: "player", requireClient: true, run, lookup: command });
  await paintedFocus(message);
  await capture("verified", { url, ready });
}
