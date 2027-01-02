// Separate tab, same club and staff assignment as the two manual invitations.
import assert from "node:assert/strict";
import { focused, press } from "./club.mjs";

export async function loseLineCreation({ origin, openPage, signInOn, step, admin, run, partition, date }) {
  const page = await openPage(1280);
  const path = "/club/wait", url = origin + path;
  const ready = "main[data-club-wait] fieldset[data-wait-ready]:enabled";
  const login = () => signInOn(page, admin, "Очередь на корт", path, ready);
  const status = page.locator("main[data-club-wait] > div[role=status]");
  const saved = () => page.evaluate(p => sessionStorage.getItem("migo.wait.decision." + p), partition);
  const calls = [];
  let committed;
  await page.route(url + "/data", async route => {
    const body = route.request().postDataJSON();
    if (body.lookup || body.command) calls.push(body);
    if (!body.command) return route.continue();
    if (calls.length === 1 && body.actor === "admin" && body.run === run && body.command.action === "create" &&
        body.command.coach && body.command.court === 1 && body.command.date === date && body.command.start === "14:00") {
      const response = await route.fetch({ maxRedirects: 0, maxRetries: 0 });
      if (response.status() === 200) committed = await response.json();
      await response.dispose();
    }
    return route.abort();
  });
  await login();
  step("create one coached queue for the occupied court and drop the reply");
  await page.locator("select[name=target]").selectOption([date, "14:00", 1, true].join("/"));
  await page.locator("select[name=order]").selectOption("manual");
  await page.locator("input[name=minutes]").fill("25");
  await page.locator("input[name=rejoin]").uncheck();
  await press(page, "Открыть очередь");
  await focused(status.filter({ hasText: "Ответ не получен" }));
  const { command } = calls[0];
  assert.ok(committed?.key === command.key && committed.changed && committed.run === run);
  const id = committed.changed, line = committed.board.find(r => r.id === id);
  assert.ok(line.coach && line.court === 1 && line.date === date && line.start === "14:00" && line.revision === 1);
  assert.deepEqual(line.policy, { order: "manual", minutes: 25, rejoin: false });
  assert.deepEqual(JSON.parse(await saved()), { actor: "admin", run, command });
  assert.equal(calls.length, 1);
  return { command, id, async check(newRun) {
    await login();
    step("check the original coached queue after restart");
    await focused(status.filter({ hasText: "Клуб открыл очередь на корт с тренером" }));
    const current = page.getByRole("article").filter({ hasText: "Корт 1 с тренером" });
    assert.match(await current.innerText(), /25 мин/);
    assert.equal(await page.getByRole("article").count(), 2);
    assert.equal(await saved(), null);
    assert.equal(calls.length, 2);
    assert.deepEqual(calls[1], { actor: "admin", run: newRun, lookup: command });
    console.log("D2 court queue creation in Chrome: original bundle and manual policy, single lookup, no second write.");
  } };
}
