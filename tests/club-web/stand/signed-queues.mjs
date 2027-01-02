// Real D2 boards in two public tabs. Their shared login changes in a third tab.
import assert from "node:assert/strict";
import { button, exercise, focused, press } from "./club.mjs";

await exercise(async ({ origin, step, signInClient, openPage, game, line }) => {
  const login = await openPage(390);
  const tabs = [];
  const errors = [];
  for (const [section, id] of [["play", game], ["wait", line]]) {
    step("open unsigned " + section);
    const page = await login.context().newPage();
    page.setDefaultTimeout(7500);
    page.on("pageerror", () => errors.push(section));
    await page.addInitScript(() => { Reflect.deleteProperty(window, "BroadcastChannel"); });
    const url = origin + "/club/" + section;
    const endpoint = url + "/data";
    const requests = [];
    page.on("request", r => { if (r.url() === endpoint) requests.push(r.postDataJSON()); });
    const response = () => page.waitForResponse(r => r.url() === endpoint);
    const [opened] = await Promise.all([response(), page.goto(url)]);
    const board = await opened.json();
    assert.equal(page.url(), url);
    assert.ok(!board.clientPartition && board.board.length === 1 && board.board[0].id === id);
    await button(page, "Встать в очередь").waitFor();
    tabs.push({ page, section, requests, response, board, id });
  }

  await signInClient(login, "player");
  await login.locator("main#club [data-club-calendar]").waitFor();
  let partition;
  for (const { page, section, requests, response, board, id } of tabs) {
    step("refuse " + section + " public wait and recheck");
    const status = page.locator("main[data-club-" + section + "] > div[role=status]");
    const saved = () => page.evaluate(s => sessionStorage.getItem("migo." + s + ".pending.player"), section);
    for (const label of ["Встать в очередь", "Проверить вход"]) {
      const [denied] = await Promise.all([response(), press(page, label)]);
      assert.equal(denied.status(), 403);
      assert.deepEqual(await denied.json(), { error: "denied" });
      await focused(status.filter({ hasText: "Проверить вход" }));
      assert.equal(await page.getByRole("article").count() + await button(page, "Повторить запрос").count(), 0);
    }
    const raw = await saved();
    const { command, run } = JSON.parse(raw);
    assert.ok(command.key && command.id === id && command.action === "wait" && run === board.run);
    assert.deepEqual(requests, [{ actor: "player" }, { actor: "player", requirePublic: true, run, command },
      { actor: "player", requirePublic: true }]);

    step("reload " + section + " with personal login");
    const [discovery] = await Promise.all([response(), page.reload()]);
    const personal = await discovery.json();
    partition ??= personal.clientPartition;
    assert.ok(partition && partition === personal.clientPartition);
    assert.ok(!personal.board[0].waiting && personal.board[0].waitingCount === 0);
    assert.equal(personal.board[0].revision, command.revision);
    await button(page, "Встать в очередь").waitFor();
    assert.equal(await button(page, "Повторить запрос").count(), 0);

    step("accept only a fresh signed " + section + " request");
    const [joined] = await Promise.all([response(), press(page, "Встать в очередь")]);
    assert.equal(joined.status(), 200);
    const result = await joined.json();
    assert.equal(result.clientPartition, partition);
    assert.equal(result.changed, id);
    await button(page, "Выйти из очереди").waitFor();
    assert.equal(requests.length, 5);
    assert.notEqual(result.key, command.key);
    assert.deepEqual(requests[4], { actor: "player", run, requireClient: true, command: { ...command, key: result.key } });
    assert.equal(await saved(), raw);
    assert.ok(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth));
    await page.close();
  }
  assert.deepEqual(errors, []);
  console.log("D2 queues: two public tabs, third-tab login, 403 on both writes and checks, only fresh signed requests accepted.");
});
