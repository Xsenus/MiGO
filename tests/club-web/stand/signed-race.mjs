// Real D2 gateway and two Chrome processes. Only hold racing requests before dispatch.
// No response substitution, resubmission or login data in the logs.
import assert from "node:assert/strict";
import { button, exercise, focused, press } from "./club.mjs";
import { returnToDesk } from "./tab-visibility.mjs";

await exercise(async ({ origin, step, signIn, signInClient, openPage, admin, day, court, hours }) => {
  const ready = "main#club [data-club-calendar]";
  const desk = await signIn(admin, 768, "Расписание", "/club", ready);
  const player = await openPage(390, { separateBrowser: true });
  assert.notEqual(player.context().browser(), desk.context().browser());
  const pages = [desk, player];
  const gateway = origin + "/club/gateway";
  const date = 'input[name=date][value="' + day + '"]';
  const filter = desk.locator("#records [name=record-payment]");
  const customer = desk.locator("select[name=customer]");
  const status = "main#club > div[role=status]";
  const errors = [];

  // A tab without BroadcastChannel misses the sign-in notification but shares the HttpOnly cookie.
  // Its reviewed hour must remain available for the first real race.
  step("open a public confirmation before login");
  const demo = await player.context().newPage();
  demo.setDefaultTimeout(7500);
  demo.on("pageerror", () => errors.push("browser exception"));
  await demo.addInitScript(() => { Reflect.deleteProperty(window, "BroadcastChannel"); });
  const prior = [];
  demo.on("request", r => {
    if (r.url() === gateway) prior.push(r.postDataJSON());
  });
  const [discovery] = await Promise.all([
    demo.waitForResponse(r => r.url() === gateway), demo.goto(origin + "/club"),
  ]);
  const opened = await discovery.json();
  assert.ok(opened.run && !opened.calendar.clientPartition && demo.url() === origin + "/club");
  await demo.locator(date).press("Space");
  const first = hours[0];
  await demo.locator('input[name=slot][value="' + first.start + '-' + court + '"]').press("Space");
  await press(demo, "К проверке");
  const dialog = demo.getByRole("dialog");
  await dialog.waitFor();
  assert.ok((await dialog.innerText()).includes(first.start));
  await signInClient(player, "player");
  await player.locator(ready).waitFor();
  step("reject the old public confirmation after login");
  const saved = () => demo.evaluate(() => sessionStorage.getItem("migo.local-club.v1.player.pending"));
  async function refused(root, label) {
    const [response] = await Promise.all([
      demo.waitForResponse(r => r.url() === gateway), press(root, label),
    ]);
    assert.equal(response.status(), 403);
    assert.deepEqual(await response.json(), { error: "denied" });
    await focused(demo.locator(status).filter({ hasText: "Заявка создана без входа" }));
    assert.equal(await demo.locator(ready).count() + await demo.getByRole("article").count(), 0);
    assert.equal(await button(demo, "Повторить запрос").count(), 0);
  }
  await refused(dialog, "Забронировать корт");
  const { command, run } = JSON.parse(await saved());
  assert.ok(run === opened.run && command.key);
  assert.deepEqual(command, { key: command.key, action: "book", date: day, start: first.start,
    court, price: first.price, coach: false });
  step("reject the public receipt lookup under the same personal login");
  await refused(demo, "Проверить результат");
  assert.deepEqual(JSON.parse(await saved()), { command, run });
  assert.deepEqual(prior, [{ actor: "player" }, { actor: "player", requirePublic: true, command, run },
    { actor: "player", requirePublic: true, lookup: command, run }]);
  assert.ok(await demo.evaluate(() => document.documentElement.scrollWidth <= innerWidth));
  await demo.close();
  console.log("D2 public confirmation: login in another tab, 403 on command and lookup, retained request, no retry.");

  const keys = new Set(), numbers = new Set();
  const writes = [[], []];
  for (const [i, page] of pages.entries()) {
    assert.equal(page.url(), origin + "/club");
    await page.locator(date).press("Space");
    page.on("request", r => {
      if (r.url() !== gateway) return;
      const body = r.postDataJSON();
      if (body.command || body.lookup) writes[i].push(body);
    });
  }

  // A second tab shares the signed player's cookie, but has its own unsent draft.
  step("open independent client draft");
  const observer = await player.context().newPage();
  observer.setDefaultTimeout(7500);
  const reads = [];
  observer.on("pageerror", () => errors.push("browser exception"));
  observer.on("request", r => {
    if (r.url() === gateway) reads.push(r.postDataJSON());
  });
  const [initial] = await Promise.all([
    observer.waitForResponse(r => r.url() === gateway), observer.goto(origin + "/club"),
  ]);
  const personal = (await initial.json()).calendar;
  const binding = personal.clientPartition;
  assert.equal(personal.slots.find(s => s.date === day && s.start === first.start && s.court === court).available, true);
  assert.ok(binding && observer.url() === origin + "/club");
  await observer.locator(date).press("Space");
  assert.deepEqual(reads, [{ actor: "player" }]);

  async function checkReturn(tab, version, number, id, mine, start) {
    const [response] = await Promise.all([
      tab.waitForResponse(r => r.url() === gateway), returnToDesk(tab),
    ]);
    assert.equal(response.status(), 200);
    assert.deepEqual(response.request().postDataJSON(), { actor: "player", requireClient: true });
    const data = await response.json();
    assert.ok(!data.key && !data.result && !data.lookup && !data.receiptPrice);
    assert.equal(data.calendar.clientPartition, binding);
    const match = row => row.date === day && row.start === start && row.court === court;
    assert.equal(data.calendar.slots.find(match).available, false);
    const rows = data.calendar.bookings.filter(match);
    if (mine) {
      assert.equal(rows.length, 1);
      assert.ok(rows[0].number === number && rows[0].id === id && rows[0].version === version);
    } else {
      assert.equal(rows.length, 0);
      assert.ok(!JSON.stringify(data).includes(id) && !JSON.stringify(data).includes(number));
    }
  }

  async function round(index, priority) {
    const { start, price } = hours[index];
    const repair = index === 2;
    const target = { date: day, start, court };
    const hour = 'input[name=slot][value="' + start + '-' + court + '"]';
    step("signed race " + index + " select the same court");
    if (index < 2) {
      await observer.locator(hour).press("Space");
      assert.ok(await observer.locator(hour).isChecked());
    }
    if (repair) await press(desk, "Ремонт");
    else await customer.selectOption("guest");
    await filter.selectOption("paid");
    for (const page of pages) {
      await page.locator(hour).press("Space");
      assert.ok(await page.locator(hour).isChecked());
      await press(page, "К проверке");
      const review = page.getByRole("dialog");
      await review.waitFor();
      assert.ok((await review.innerText()).includes(start));
      if (page === desk && !repair) assert.match(await review.innerText(), /Женя/);
    }

    // Both dialogs are open before either write. In the middle round the former
    // loser takes the new hour first so both users exercise conflict recovery.
    const gate = Promise.withResolvers();
    const arrived = new Set();
    async function hold(route) {
      const body = route.request().postDataJSON();
      if (!body.command || body.lookup || arrived.has(body.actor)) return route.abort();
      arrived.add(body.actor);
      if (arrived.size === 2 || priority != null) gate.resolve(true);
      if (await gate.promise) return route.continue();
      return route.abort();
    }
    async function submit(page) {
      const label = page === desk && repair ? "Закрыть на ремонт" : "Забронировать корт";
      const [response] = await Promise.all([
        page.waitForResponse(r => r.url() === gateway && r.request().postDataJSON().command),
        press(page.getByRole("dialog"), label),
      ]);
      return { status: response.status(), data: await response.json() };
    }
    step("signed race " + index + " dispatch");
    const replies = [];
    for (const page of pages) await page.route(gateway, hold);
    try {
      if (priority == null) replies.push(...await Promise.all(pages.map(submit)));
      else {
        replies[priority] = await submit(pages[priority]);
        replies[1 - priority] = await submit(pages[1 - priority]);
      }
    } finally {
      gate.resolve(false);
      for (const page of pages) await page.unroute(gateway, hold);
    }

    step("signed race " + index + " check actors and binding");
    assert.deepEqual(arrived, new Set(["admin", "player"]));
    for (const [i, calls] of writes.entries()) {
      assert.equal(calls.length, index + 1);
      const { actor, command, run, requireClient } = calls[index];
      const { data } = replies[i];
      assert.equal(actor, i === 0 ? "admin" : "player");
      assert.equal(requireClient, i === 0 ? undefined : true);
      assert.equal(!!data.calendar.clientPartition, i === 1);
      assert.ok(run && run === data.run && run === replies[0].data.run);
      const { key, ...fields } = command;
      assert.ok(key && key === data.key && !keys.has(key));
      keys.add(key);
      assert.deepEqual(fields, i === 0 && repair ? { action: "repair", ...target } :
        { action: "book", ...target, price, coach: false, ...(i === 0 && { customer: "guest" }) });
    }
    step("signed race " + index + " one receipt and one private conflict");
    assert.deepEqual(replies.map(r => r.status).sort(), [200, 409]);
    const winner = replies.findIndex(r => r.status === 200), loser = 1 - winner;
    if (priority != null) assert.equal(winner, priority);
    const success = replies[winner].data, failure = replies[loser].data;
    const { id, number, version } = success.result;
    assert.ok(id && number && !numbers.has(number));
    numbers.add(number);
    assert.equal(version, 1);
    const maintenance = winner === 0 && repair;
    assert.deepEqual(success.receiptPrice, maintenance ? undefined : { currency: "RUB", court: price, coach: null, total: price });
    assert.ok(failure.error === "busy" && !failure.result && !failure.receiptPrice);
    for (const [i, { data }] of replies.entries()) {
      const match = row => row.date === day && row.start === start && row.court === court;
      const [slot] = data.calendar.slots.filter(match);
      assert.equal(slot.available, false);
      const rows = data.calendar.bookings.filter(match);
      if (i === 1 && winner === 0) {
        assert.equal(rows.length, 0);
        assert.ok(!JSON.stringify(data).includes(id) && !JSON.stringify(data).includes(number));
      } else {
        assert.equal(rows.length, 1);
        assert.ok(rows[0].id === id && rows[0].number === number && rows[0].repair === maintenance);
      }
    }

    step("signed race " + index + " keyboard recovery");
    const accepted = pages[winner].locator(status).filter({ hasText: number });
    const refused = pages[loser].locator(status).filter({ hasText: "заня" });
    await focused(accepted);
    await focused(refused);
    assert.equal(await pages[loser].locator("input[name=slot]:checked").count(), 0);
    assert.ok(await button(pages[loser], "К проверке").isDisabled());
    if (loser === 1) {
      assert.equal(await refused.getByRole("link").count(), 0);
      assert.ok(!(await player.locator("main#club").innerText()).includes(number));
    } else {
      assert.match(await refused.innerText(), repair ? /Ремонт не назначен/ : /Бронь не создана/);
      if (!repair) assert.equal(await customer.inputValue(), "guest");
    }
    const link = (winner === 0 ? accepted : refused).getByRole("link");
    assert.equal(await link.getAttribute("href"), "#booking-" + id);
    assert.equal(await filter.inputValue(), "paid");
    await link.press("Enter");
    await focused(desk.locator("#booking-" + id));
    assert.equal(await filter.inputValue(), "");
    assert.equal(desk.url(), origin + "/club#booking-" + id);
    if (index < 2) {
      step("recheck the independent draft on tab return " + index);
      await checkReturn(observer, version, number, id, winner === 1, start);
      await focused(observer.locator(status).filter({ hasText: "Это время уже заняли" }));
      assert.equal(await observer.locator("input[name=slot]:checked").count(), 0);
      assert.ok(await button(observer, "К проверке").isDisabled());
      assert.equal((await observer.locator("main#club").innerText()).includes(number), winner === 1);
      assert.equal(reads.length, index + 2);
      if (winner === 1) {
        step("recheck the matching personal receipt");
        await checkReturn(player, version, number, id, true, start);
        const same = player.locator(status).filter({ hasText: "Запись не изменилась." });
        await focused(same);
        assert.ok((await same.innerText()).includes(number));
        assert.equal(await same.getByRole("link").getAttribute("href"), "#booking-" + id);
      }
    }
    assert.deepEqual(writes.map(calls => calls.length), [index + 1, index + 1]);
    return loser;
  }

  const loser = await round(0);
  await round(1, loser);
  assert.deepEqual(errors, []);
  assert.ok(await observer.evaluate(() => document.documentElement.scrollWidth <= innerWidth));
  await observer.close();
  console.log("D2 client return: two occupied drafts, one own receipt, private competitor details hidden. Three simulated tab returns, reads only.");
  await round(2);
  assert.equal(keys.size, 6);
  assert.equal(numbers.size, 3);
  console.log("D2 signed competition: two Chrome processes, six distinct submissions, three occupied hours, both roles recovered from a conflict.");
});
