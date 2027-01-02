// Keep a real staff tab through the API, Web and PostgreSQL restart. No storage injection.
import assert from "node:assert/strict";
import { existsSync, writeFileSync } from "node:fs";
import { join } from "node:path";
import { setTimeout as pause } from "node:timers/promises";
import { exercise, focused, press } from "./club.mjs";
import { loseCreation } from "./play-create.mjs";

await exercise(async ({ origin, openPage, signInOn, markers, step, admin, peer, game, revision, run, partition, target }) => {
  const page = await openPage(390);
  const path = "/club/play", url = origin + path, endpoint = url + "/data";
  const ready = "main[data-club-play] fieldset[data-play-ready]:enabled";
  const status = page.locator("main[data-club-play] > div[role=status]");
  const saved = () => page.evaluate(p => sessionStorage.getItem("migo.play.decision." + p), partition);
  const login = code => signInOn(page, code, "Открытые игры", path, ready);
  const calls = [];
  let committed;
  await page.route(endpoint, async route => {
    const body = route.request().postDataJSON();
    if (body.lookup || body.command) calls.push(body);
    if (!body.command) return route.continue();
    if (calls.length === 1 && body.actor === "admin" && body.run === run && body.command.action === "cancel" &&
        body.command.id === game && body.command.revision === revision) {
      const response = await route.fetch({ maxRedirects: 0, maxRetries: 0 });
      if (response.status() === 200) committed = await response.json();
      await response.dispose();
    }
    return route.abort();
  });

  await login(admin);
  step("confirm one underfilled game cancellation and drop the committed reply");
  await press(page, "Отменить игру");
  await press(page.getByRole("dialog"), "Подтвердить отмену");
  await focused(status.filter({ hasText: "Ответ не получен" }));
  const { command } = calls[0];
  assert.ok(committed?.key === command.key && committed.changed === game && committed.run === run);
  const row = committed.board.find(r => r.id === game);
  assert.ok(row.phase === "cancelled" && row.revision === revision + 1 && row.count === 0);
  const raw = await saved();
  assert.deepEqual(JSON.parse(raw), { actor: "admin", run, command,
    slot: { date: row.date, court: row.court, start: row.start } });
  assert.equal(calls.length, 1);
  const checkCreation = await loseCreation({ origin, openPage, signInOn, step, admin, run, partition, target });
  step("wait for the refund, restart and sign-in");
  writeFileSync(join(markers, "submitted"), "", { flag: "wx" });
  const deadline = Date.now() + 90000;
  while (!existsSync(join(markers, "ready"))) {
    if (existsSync(join(markers, "stop")) || Date.now() > deadline) throw new Error("Restart unavailable");
    await pause(100);
  }

  await login(peer);
  step("peer sees the game but cannot resume the decision");
  await page.getByText("Отменена", { exact: true }).waitFor();
  assert.equal(await status.count(), 0);
  assert.equal(await saved(), raw);
  assert.equal(calls.length, 1);
  await page.goto(origin + "/club/staff");
  await press(page, "Выйти");
  await page.getByLabel("Личный код").waitFor();

  await login(admin);
  step("author checks the original decision and current refund once");
  await focused(status.filter({ hasText: "Клуб принял ваше решение отменить игру" }));
  await page.getByText(/Возвращено.*470/).waitFor();
  assert.equal(await saved(), null);
  assert.equal(page.url(), url);
  assert.equal(calls.length, 2);
  assert.ok(calls[1].run && calls[1].run !== run);
  assert.deepEqual(calls[1], { actor: "admin", run: calls[1].run, lookup: command });
  console.log("D2 administrator in Chrome: one cancellation, lost reply, peer isolated, author read once and saw the refund.");
  await checkCreation(calls[1].run);
});
