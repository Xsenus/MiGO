// Use a second tab of the same signed browser. The runner changes payment options before restart.
import assert from "node:assert/strict";
import { focused, press } from "./club.mjs";

export async function losePaidSeat(page, origin, step, paid, run, partition) {
  const seat = await page.context().newPage();
  const url = origin + "/club/play";
  const endpoint = url + "/data";
  const calls = [], errors = [];
  let committed;
  seat.setDefaultTimeout(7500);
  seat.on("pageerror", () => errors.push("browser exception"));
  await seat.route(endpoint, async route => {
    const body = route.request().postDataJSON();
    if (body.lookup || body.command) calls.push(body);
    if (!body.command) return route.continue();
    // Only the original acceptance may reach D2, and only with this offer and its advertised fee.
    const cmd = body.command;
    if (calls.length === 1 && body.actor === "player" && body.requireClient === true && body.run === run &&
        cmd.action === "accept" && cmd.id === paid.game && cmd.offer === paid.offer &&
        cmd.revision === 4 && cmd.fee === paid.fee && cmd.provider === "tbank") {
      const response = await route.fetch({ maxRedirects: 0, maxRetries: 0 });
      if (response.status() === 200) committed = await response.json();
      await response.dispose();
    }
    return route.abort();
  });
  const status = seat.locator("main[data-club-play] > div[role=status]");
  const ready = seat.locator("main[data-club-play] [data-play-ready]");
  const saved = () => seat.evaluate(p => sessionStorage.getItem("migo.play.pending.player." + p), partition);
  step("choose the T-Bank simulator for the offered seat");
  await seat.goto(url);
  await ready.waitFor();
  assert.equal(seat.url(), url);
  const card = seat.getByRole("article").filter({ hasText: "Ваше место до" });
  await card.getByLabel("Тестовая оплата").selectOption("tbank");
  step("lose the accepted seat reply after commit");
  await press(card, "Принять приглашение");
  await focused(status.filter({ hasText: "Ответ не получен" }));
  const { command } = calls[0];
  assert.ok(committed?.key === command.key && committed.changed === paid.game && committed.run === run);
  assert.equal(committed.clientPartition, partition);
  const current = committed.board.find(row => row.id === paid.game);
  assert.ok(current.registered && current.revision === 5 && current.count === 1);
  const raw = await saved();
  assert.deepEqual(JSON.parse(raw), { actor: "player", run, command, clientPartition: partition,
    slot: { date: paid.date, start: paid.start, court: paid.court } });

  return {
    async checkPublic() {
      step("skip the personal seat in public mode");
      await seat.reload();
      await ready.waitFor();
      assert.equal(calls.length, 1);
      assert.equal(await saved(), raw);
      assert.doesNotMatch((await status.allInnerTexts()).join(" "), /Т-Банк|Клуб выполнил заявку/);
    },
    async recover(currentRun, guest) {
      step("confirm the original seat price after disabling both previous simulators");
      const reply = seat.waitForResponse(r => r.url() === endpoint && !!r.request().postDataJSON().lookup);
      const [response] = await Promise.all([reply, seat.reload()]);
      const receipt = await response.json();
      assert.deepEqual(receipt, { run: currentRun, clientPartition: partition, key: command.key, lookup: true,
        confirmed: paid.game, seatCharge: { amount: paid.fee, currency: "RUB", provider: "tbank" } });
      await focused(status.filter({ hasText: "Клуб выполнил заявку" }));
      await ready.waitFor();
      assert.equal(seat.url(), url);
      const amount = new Intl.NumberFormat("ru-RU", { maximumFractionDigits: 2 }).format(paid.fee / 100);
      assert.ok((await status.innerText()).replace(/\s/g, "").includes(amount.replace(/\s/g, "") + "₽"));
      assert.match(await status.innerText(), /Т-Банк/);
      await seat.getByText("Вы в игре", { exact: true }).waitFor();
      assert.equal(await saved(), null);
      const body = { actor: "player", requireClient: true, run: currentRun, lookup: command };
      assert.deepEqual(calls, [{ actor: "player", requireClient: true, run, command }, body]);

      step("deny modified paid seat terms and isolate a different customer");
      const read = (tab, data) => tab.request.post(endpoint, { headers: { Origin: origin }, data, maxRedirects: 0 });
      for (const change of [{ fee: paid.fee - 50 }, { provider: "local" }]) {
        const altered = await read(seat, { ...body, lookup: { ...command, ...change } });
        assert.equal(altered.status(), 400);
        assert.deepEqual(await altered.json(), { error: "invalid" });
      }
      const other = await read(guest, { ...body, actor: "guest" });
      assert.equal(other.status(), 200);
      const empty = await other.json();
      assert.ok(empty.clientPartition && empty.clientPartition !== partition);
      assert.deepEqual(empty, { run: currentRun, key: command.key, lookup: true, confirmed: null,
        clientPartition: empty.clientPartition });
      assert.equal(calls.length, 2);
      assert.deepEqual(errors, []);
      assert.ok(await seat.evaluate(() => document.documentElement.scrollWidth <= innerWidth));
      await seat.close();
      console.log("D2 paid seat in Chrome: committed once, reply lost, two routes disabled, original T-Bank fee recovered, altered and guest reads rejected.");
    },
  };
}
