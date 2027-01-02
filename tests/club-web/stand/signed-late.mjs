// Delay delivery of a genuine success to one browser. Another administrator
// completes the next transfer in the meantime. Never replay a command.
import assert from "node:assert/strict";
import { exercise, focused, press } from "./club.mjs";
import { returnToDesk } from "./tab-visibility.mjs";

await exercise(async ({ origin, step, signIn, signInOn, openPage, admin, peer, id, number, delayed, latest }) => {
  const ready = "main#club [data-club-calendar]";
  const desk = await signIn(admin, 390, "Расписание", "/club", ready);
  const other = await openPage(768, { separateBrowser: true });
  await signInOn(other, peer, "Расписание", "/club", ready);
  assert.notEqual(desk.context().browser(), other.context().browser());
  const gateway = origin + "/club/gateway";
  const day = (page, date) => page.locator('input[name=date][value="' + date + '"]');
  const row = page => page.locator("#booking-" + id);
  const notice = page => page.locator("main#club > div[role=status]");
  const calls = [];
  for (const page of [desk, other]) {
    await day(page, delayed.date).press("Space");
    await row(page).waitFor();
    assert.ok((await row(page).innerText()).includes(number));
    page.on("request", r => {
      if (r.url() === gateway) calls.push(r.postDataJSON());
    });
  }
  async function review(page, target) {
    await press(row(page), "Перенести");
    await page.getByRole("group", { name: "Перенос № " + number, exact: true }).waitFor();
    if (!await day(page, target.date).isChecked()) await day(page, target.date).press("Space");
    const choice = page.locator('input[name=slot][value="' + target.start + '-' + target.court + '"]');
    await choice.press("Space");
    assert.ok(await choice.isChecked());
    await press(page, "К проверке");
    await page.getByRole("dialog").waitFor();
  }
  async function send(page, target, version) {
    const [response] = await Promise.all([
      page.waitForResponse(r => r.url() === gateway),
      press(page.getByRole("dialog"), "Подтвердить перенос"),
    ]);
    const { command, actor, run } = response.request().postDataJSON();
    assert.equal(response.status(), 200);
    const data = await response.json();
    assert.ok(run && run === data.run && actor === "admin" && command.key && command.key === data.key);
    assert.deepEqual(command, { key: command.key, id, version, action: "move", ...target });
    assert.deepEqual(data.result, { id, number, version: version + 1 });
    assert.equal(data.receiptPrice.total, target.price);
    await focused(notice(page).filter({ hasText: "Бронь перенесена" }));
  }

  step("hold the committed fourth version");
  await review(desk, delayed);
  const committed = Promise.withResolvers(), release = Promise.withResolvers();
  await desk.route(gateway, async route => {
    const response = await route.fetch({ maxRedirects: 0, maxRetries: 0 });
    try {
      committed.resolve(response.status() === 200 && (await response.json()).result?.version === 4);
      await release.promise;
      await route.fulfill({ response });
    } finally { await response.dispose(); }
  }, { times: 1 });
  const held = send(desk, delayed, 3);
  try {
    assert.ok(await Promise.race([committed.promise, held.then(() => false)]));
    step("return during a staff write must leave the held request alone");
    await returnToDesk(desk);
    step("peer returns to the new hour before the first browser receives it");
    const [refresh] = await Promise.all([
      other.waitForResponse(r => r.url() === gateway),
      returnToDesk(other),
    ]);
    assert.equal(refresh.status(), 200);
    assert.deepEqual(refresh.request().postDataJSON(), { actor: "admin" });
    const refreshed = (await refresh.json()).calendar.bookings.filter(b => b.id === id);
    assert.equal(refreshed.length, 1);
    assert.equal(refreshed[0].version, 4);
    for (const field of Object.keys(delayed)) assert.equal(refreshed[0][field], delayed[field]);
    step("peer sees the fourth version and the new start");
    // The old interval ends at 13:00, which is also the new starting time.
    await row(other).getByRole("heading").filter({ hasText: delayed.start + "–" }).waitFor();
    assert.ok((await row(other).innerText()).includes("Корт " + delayed.court));
    step("peer reviews the target day and rate");
    await review(other, latest);
    step("peer commits the fifth version while the first is waiting");
    await send(other, latest, 4);
    assert.ok(await desk.locator(ready + "[aria-busy=true]").isVisible());
    assert.equal(await notice(desk).count(), 0);
    step("release the original response without changing it");
  } finally {
    release.resolve();
    await held;
  }
  assert.equal(calls.length, 3);
  assert.deepEqual(calls[1], { actor: "admin" });
  assert.notEqual(calls[0].command.key, calls[2].command.key);
  const result = notice(desk).filter({ hasText: "После этого запись изменили." });
  for (const automatic of [true, false]) {
    step(automatic ? "reconcile the late reply on tab return" : "manual recheck after returning");
    const [read] = await Promise.all([
      desk.waitForResponse(r => r.url() === gateway),
      automatic ? returnToDesk(desk) : press(notice(desk), "Сверить запись"),
    ]);
    assert.equal(read.status(), 200);
    assert.deepEqual(read.request().postDataJSON(), { actor: "admin" });
    const data = await read.json();
    assert.ok(!data.key && !data.result && !data.lookup && !data.receiptPrice);
    const current = data.calendar.bookings.filter(b => b.id === id);
    assert.equal(current.length, 1);
    assert.equal(current[0].version, 5);
    for (const field of Object.keys(latest)) assert.equal(current[0][field], latest[field]);
    await focused(result);
    const text = (await result.innerText()).replace(/\s/g, "");
    assert.ok(text.includes(number) && text.includes(latest.start + "–") && text.includes("Корт" + latest.court));
    assert.ok(text.includes(delayed.price / 100 + "₽") && !text.includes(latest.price / 100 + "₽"));
    assert.equal(await row(desk).count(), 0);
    assert.equal(calls.length, automatic ? 4 : 5);
  }
  await result.getByRole("link").press("Enter");
  await focused(row(desk));
  assert.equal(desk.url(), origin + "/club#booking-" + id);
  assert.ok(await day(desk, latest.date).isChecked());
  assert.ok((await row(desk).innerText()).replace(/\s/g, "").includes(latest.price / 100 + "₽"));
  assert.equal(calls.length, 5);
  assert.deepEqual(calls[3], { actor: "admin" });
  assert.deepEqual(calls[4], { actor: "admin" });
});
