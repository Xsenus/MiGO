// Leave this tab open while the runner changes the tariff and restarts the entire D2 stand.
import assert from "node:assert/strict";
import { existsSync, writeFileSync } from "node:fs";
import { join } from "node:path";
import { setTimeout as pause } from "node:timers/promises";
import { button, exercise, focused, press } from "./club.mjs";
import { losePaidSeat } from "./paid-seat.mjs";

await exercise(async ({ origin, openPage, signInClient, markers, step, date, start, court, price, courtPrice, requests, paid }) => {
  const page = await openPage(390);
  const wait = origin + "/club/wait";
  const gateway = origin + "/club/gateway";
  const calendar = "main#club [data-club-calendar]";
  const ready = "main[data-club-wait] [data-wait-ready]";
  const status = page.locator("main[data-club-wait] > div[role=status]");
  const amounts = async area => (await area.locator('dl[aria-label="Стоимость занятия"] dd').allInnerTexts())
    .map(value => value.replace(/[\s₽]/g, ""));
  const lesson = [courtPrice, price - courtPrice, price].map(value =>
    new Intl.NumberFormat("ru-RU", { maximumFractionDigits: 2 }).format(value / 100).replace(/\s/g, ""));
  const calls = [];
  let accepted;
  await page.route(gateway, async route => {
    const body = route.request().postDataJSON();
    if (body.lookup || body.command) calls.push(body);
    if (!body.command) return route.continue();
    if (calls.length === 1 && body.requireClient === true && body.actor === "player") {
      const response = await route.fetch({ maxRedirects: 0, maxRetries: 0 });
      if (response.status() === 200) accepted = await response.json();
      await response.dispose();
    }
    return route.abort();
  });
  await signInClient(page, "player");
  await page.locator(calendar).waitFor();
  step("review coached invitation");
  await page.goto(wait);
  await press(page, "Принять приглашение");
  const dialog = page.getByRole("dialog");
  await dialog.waitFor();
  assert.equal(page.url(), wait);
  assert.deepEqual(await amounts(dialog), lesson);
  step("commit once and drop the invitation reply");
  await press(dialog, "Подтвердить бронь");
  await focused(status.filter({ hasText: "Ответ не получен" }));
  const { command, run } = calls[0];
  assert.ok(accepted?.result && accepted.run === run && accepted.key === command.key);
  assert.ok(command.invitation && command.key);
  assert.deepEqual(command, { action: "book", date, start, court, coach: true, price, expectedCourtPrice: courtPrice,
    invitation: command.invitation, key: command.key });
  assert.deepEqual(accepted.receiptPrice, { currency: "RUB", total: price, court: courtPrice, coach: price - courtPrice });
  const partition = accepted.calendar.clientPartition;
  assert.ok(partition);
  const saved = () => page.evaluate(p => sessionStorage.getItem("migo.wait.pending.player." + p), partition);
  const raw = await saved();
  assert.deepEqual(JSON.parse(raw), { actor: "player", command, run, clientPartition: partition });
  const seat = await losePaidSeat(page, origin, step, paid, run, partition);

  step("wait for a new tariff and a new process");
  writeFileSync(join(markers, "submitted"), "", { flag: "wx" });
  const deadline = Date.now() + 90000;
  while (!existsSync(join(markers, "ready"))) {
    if (existsSync(join(markers, "stop")) || Date.now() > deadline) throw new Error("Restart not available");
    await pause(100);
  }
  await seat.checkPublic();
  step("skip signed invitation in public mode");
  await page.reload();
  await page.locator(ready).waitFor();
  assert.equal(await button(page, "Проверить бронь").count(), 0);
  assert.equal(await saved(), raw);
  assert.equal(calls.length, 1);

  await signInClient(page, "player");
  await page.locator(calendar).waitFor();
  step("read original invitation price after sign-in");
  await page.goto(wait);
  await focused(status.filter({ hasText: "После перезапуска найдена квитанция" }));
  await page.locator(ready).waitFor();
  assert.equal(page.url(), wait);
  assert.ok((await status.innerText()).includes("Бронь подтверждена · № " + accepted.result.number));
  assert.deepEqual(await amounts(status), lesson);
  assert.equal(await saved(), null);
  assert.equal(calls.length, 2);
  assert.ok(calls[1].run && calls[1].run !== run);
  assert.deepEqual(calls[1], { actor: "player", run: calls[1].run, lookup: command, requireClient: true });

  const guest = await openPage(768);
  await signInClient(guest, "guest");
  await guest.locator(calendar).waitFor();
  await seat.recover(calls[1].run, guest);
  step("isolate guest and reject a different split");
  const read = (tab, data) => tab.request.post(gateway, { headers: { Origin: origin }, data, maxRedirects: 0 });
  const other = await read(guest, { ...calls[1], actor: "guest" });
  assert.equal(other.status(), 200);
  const reply = await other.json();
  assert.ok(reply.lookup && !reply.result && !reply.receiptPrice);
  const changed = await read(page, { ...calls[1], lookup: { ...command, expectedCourtPrice: price } });
  assert.equal(changed.status(), 400);
  assert.equal(calls.length, 2);
  console.log("D2 invitation tab: lost reply, public skipped, one signed lookup, original split, guest isolated, changed split refused.");

  // Model the original tab state for two additional commands already committed by the HTTP fixture.
  // The earlier wait succeeded even though that player has since accepted the invitation.
  for (const [path, [actor, lookup]] of Object.entries(requests)) {
    const section = path === "/lines" ? "wait" : "play";
    const tab = actor === "player" ? page : guest;
    const clientPartition = actor === "player" ? partition : reply.calendar.clientPartition;
    assert.ok(clientPartition);
    step("signed journal after restart on " + section);
    const key = "migo." + section + ".pending." + actor + "." + clientPartition;
    const pending = { actor, run, clientPartition, command: lookup };
    await tab.evaluate(([k, row]) => sessionStorage.setItem(k, JSON.stringify(row)), [key, pending]);
    const url = origin + "/club/" + section;
    const checks = [];
    await tab.route(url + "/data", route => {
      const body = route.request().postDataJSON();
      if (body.lookup || body.command) checks.push(body);
      return body.command ? route.abort() : route.continue();
    });
    await tab.goto(url);
    const root = "main[data-club-" + section + "]";
    await focused(tab.locator(root + " > div[role=status]").filter({ hasText: "Клуб выполнил заявку" }));
    await tab.locator(root).getByText(section === "wait" ? "Ваша бронь" : "Вы в игре", { exact: true }).waitFor();
    assert.equal(tab.url(), url);
    assert.deepEqual(checks, [{ actor, lookup, run: calls[1].run, requireClient: true }]);
    assert.equal(await tab.evaluate(k => sessionStorage.getItem(k), key), null);
  }
  console.log("D2 signed journals in Chrome: past court wait and current game seat, one read per tab and no writes.");
});
