// Two outstanding invitations in one real administrator tab across an API, Web and PG18 restart.
import assert from "node:assert/strict";
import { existsSync, writeFileSync } from "node:fs";
import { join } from "node:path";
import { setTimeout as pause } from "node:timers/promises";
import { exercise, focused, press } from "./club.mjs";
import { loseLineCreation } from "./wait-create.mjs";

await exercise(async ({ origin, openPage, signInOn, markers, step, admin, peer, run, partition, targets }) => {
  const page = await openPage(390);
  const title = { play: "Открытые игры", wait: "Очередь на корт" };
  const path = section => "/club/" + section;
  const ready = section => "main[data-club-" + section + "] fieldset[data-" + section + "-ready]:enabled";
  const status = page.locator("main > div[role=status]");
  const saved = section => page.evaluate(k => sessionStorage.getItem(k), "migo." + section + ".decision." + partition);
  const calls = { play: [], wait: [] }, pending = {}, commands = {}, committed = {};
  async function visit(section, code) {
    if (section === "play") return signInOn(page, code, title.play, path(section), ready(section));
    await page.goto(origin + "/club/staff");
    await page.getByRole("link", { name: title.wait, exact: true }).press("Enter");
    await page.locator(ready(section)).waitFor();
    assert.equal(page.url(), origin + path(section));
  }
  for (const section of ["play", "wait"]) {
    const { id, revision, queue } = targets[section];
    await page.route(origin + path(section) + "/data", async route => {
      const body = route.request().postDataJSON();
      if (body.lookup || body.command) calls[section].push(body);
      if (!body.command) return route.continue();
      if (calls[section].length === 1 && body.actor === "admin" && body.run === run &&
          body.command.action === "invite" && body.command.id === id && body.command.revision === revision &&
          body.command.nominee === "guest") {
        const response = await route.fetch({ maxRedirects: 0, maxRetries: 0 });
        if (response.status() === 200) committed[section] = await response.json();
        await response.dispose();
      }
      return route.abort();
    });
    await visit(section, admin);
    step(section + " lose one committed invitation");
    await press(page, "Пригласить · Женя");
    await focused(status.filter({ hasText: "Ответ не получен" }));
    const { command } = calls[section][0];
    const reply = committed[section];
    assert.ok(reply?.key === command.key && reply.changed === id && reply.run === run);
    const row = reply.board.find(r => r.id === id);
    assert.ok(row.reserved && !row.offer && row.revision === revision + 1);
    pending[section] = await saved(section);
    assert.deepEqual(JSON.parse(pending[section]), { actor: "admin", run, command, queue,
      slot: { date: row.date, court: row.court, start: row.start } });
    commands[section] = command;
  }
  const creation = await loseLineCreation({ origin, openPage, signInOn, step, admin, run, partition,
    date: JSON.parse(pending.play).slot.date });
  commands.creation = { command: creation.command, id: creation.id };
  step("wait for the player response and restart");
  assert.equal(await saved("play"), pending.play);
  writeFileSync(join(markers, "commands.json"), JSON.stringify(commands), { flag: "wx" });
  writeFileSync(join(markers, "submitted"), "", { flag: "wx" });
  const deadline = Date.now() + 90000;
  while (!existsSync(join(markers, "ready"))) {
    if (existsSync(join(markers, "stop")) || Date.now() > deadline) throw new Error("Restart unavailable");
    await pause(100);
  }

  for (const section of ["play", "wait"]) {
    await visit(section, peer);
    step(section + " peer isolation");
    assert.equal(await status.count(), 0);
    assert.equal(await saved(section), pending[section]);
    assert.equal(calls[section].length, 1);
  }
  await page.goto(origin + "/club/staff");
  await press(page, "Выйти");
  await page.getByLabel("Личный код").waitFor();
  for (const section of ["play", "wait"]) {
    await visit(section, admin);
    step(section + " author checks an invitation after restart");
    const what = section === "play" ? "на место в игре" : "на корт";
    await focused(status.filter({ hasText: "Клуб оформил приглашение " + what }));
    assert.match(await status.innerText(), /Женя/);
    const live = section === "play" ? "Играют Женя" : "Ждём ответа";
    await page.getByText(live, { exact: true }).waitFor();
    assert.equal(await saved(section), null);
    if (section === "play") assert.equal(await saved("wait"), pending.wait);
    assert.equal(calls[section].length, 2);
    const current = calls[section][1].run;
    assert.ok(current && current !== run);
    assert.deepEqual(calls[section][1], { actor: "admin", run: current, lookup: commands[section] });
  }
  console.log("D2 invitation recovery in Chrome: two queues in one tab, two lost replies, peer isolated, one read per offer.");
  await creation.check(calls.wait[1].run);
});
