// Two independent staff sessions, no intercepted responses. Both reviews are open
// before the first change. The second round reverses who wins the version check.
import assert from "node:assert/strict";
import { exercise, focused, press } from "./club.mjs";

await exercise(async ({ origin, step, signIn, signInOn, openPage, admin, peer, original, proposed, first, last }) => {
  const ready = "main#club [data-club-calendar]";
  const desk = await signIn(admin, 768, "Расписание", "/club", ready);
  const other = await openPage(390, { separateBrowser: true });
  await signInOn(other, peer, "Расписание", "/club", ready);
  assert.notEqual(desk.context().browser(), other.context().browser());
  const { id, number } = original;
  const gateway = origin + "/club/gateway";
  const writes = [], keys = new Set();
  const day = (page, date) => page.locator('input[name=date][value="' + date + '"]');
  const row = page => page.locator("#booking-" + id);
  const notice = page => page.locator("main#club > div[role=status]");
  const payment = desk.locator("#records [name=record-payment]");
  const court = desk.locator("#records [name=record-court]");
  for (const page of [desk, other]) {
    await day(page, original.date).press("Space");
    await row(page).waitFor();
    assert.ok((await row(page).innerText()).includes(number));
    page.on("request", r => {
      if (r.url() !== gateway) return;
      const body = r.postDataJSON();
      if (body.command || body.lookup) writes.push(body);
    });
  }

  async function review(page, target) {
    await press(row(page), "Перенести");
    if (!await day(page, target.date).isChecked()) await day(page, target.date).press("Space");
    await page.locator('input[name=slot][value="' + target.start + '-' + target.court + '"]').press("Space");
    await press(page, "К проверке");
    const dialog = page.getByRole("dialog");
    await dialog.waitFor();
    assert.ok((await dialog.innerText()).includes(number));
  }

  async function submit(page, version, selection, supersededBy) {
    const accepted = supersededBy ?? selection;
    const [response] = await Promise.all([
      page.waitForResponse(r => r.url() === gateway && r.request().postDataJSON().command),
      press(page.getByRole("dialog"), selection ? "Подтвердить перенос" : "Отменить бронь"),
    ]);
    const { actor, command, lookup, run } = response.request().postDataJSON();
    assert.ok(!lookup && actor === "admin" && command.key && !keys.has(command.key));
    keys.add(command.key);
    assert.deepEqual(command, { key: command.key, id, version, action: selection ? "move" : "cancel", ...selection });
    const data = await response.json();
    assert.ok(run && run === data.run && command.key === data.key && !data.calendar.clientPartition);
    if (!supersededBy) {
      assert.equal(response.status(), 200);
      assert.deepEqual(data.result, { id, number, version: version + 1 });
      assert.equal(data.receiptPrice.total, accepted.price);
      await focused(notice(page).filter({ hasText: "Бронь перенесена" }));
    } else {
      assert.equal(response.status(), 409);
      assert.ok(data.error === "stale" && !data.result && !data.receiptPrice);
      const warning = notice(page).filter({ hasText: selection ? "Перенос не выполнен." : "Отмена не выполнена." });
      await focused(warning);
      assert.ok((await warning.innerText()).includes(number));
      const times = warning.locator('dl[aria-label="Сравнение времени записи"]');
      const expected = selection ? [original, selection, accepted] : [first, accepted];
      assert.deepEqual(await times.locator("dt").allInnerTexts(),
        selection ? ["Было", "Вы выбрали", "Сейчас"] : ["Было", "Сейчас"]);
      const values = await times.locator("dd").allInnerTexts();
      assert.equal(values.length, expected.length);
      expected.forEach((time, i) => assert.ok(values[i].includes(time.start) && values[i].includes("Корт " + time.court)));
      assert.equal(await warning.getByRole("link").getAttribute("href"), "#booking-" + id);
    }
    const matches = data.calendar.bookings.filter(b => b.id === id);
    assert.equal(matches.length, 1);
    const current = matches[0];
    assert.ok(current.number === number && current.version === version + 1 && current.status === "confirmed");
    for (const field of Object.keys(accepted)) assert.equal(current[field], accepted[field]);
  }

  step("staff transfer reviews of version one");
  await court.selectOption(String(original.court));
  await payment.selectOption("unpaid");
  await review(desk, proposed);
  await review(other, first);
  assert.equal(writes.length, 0);
  step("peer moves first");
  await submit(other, 1, first);
  step("stale move compared to peer move");
  await submit(desk, 1, proposed, first);
  assert.equal(await row(desk).count(), 0);
  assert.equal(await court.inputValue(), String(original.court));
  await notice(desk).getByRole("link").press("Enter");
  await focused(row(desk));
  assert.equal(desk.url(), origin + "/club#booking-" + id);
  assert.ok(await day(desk, first.date).isChecked());
  assert.equal(await court.inputValue(), "");
  assert.equal(await payment.inputValue(), "unpaid");
  assert.equal(writes.length, 2);

  step("peer cancellation and renewed move reviews of version two");
  await press(row(other), "Отменить");
  await other.getByRole("dialog").waitFor();
  await review(desk, last);
  assert.equal(writes.length, 2);
  step("new explicit transfer from latest version");
  await submit(desk, 2, last);
  step("outdated cancellation leaves new court intact");
  await submit(other, 2, null, last);
  for (const page of [desk, other]) {
    assert.ok((await row(page).innerText()).includes("Корт " + last.court));
    assert.ok(await day(page, last.date).isChecked());
  }
  assert.equal(writes.length, 4);
  assert.equal(keys.size, 4);
});
