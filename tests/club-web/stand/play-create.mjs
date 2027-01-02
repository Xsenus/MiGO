// Start on the same D2 stand as the cancellation, but in a separate tab with its own storage.
import assert from "node:assert/strict";
import { focused, press } from "./club.mjs";

export async function loseCreation({ origin, openPage, signInOn, step, admin, run, partition, target }) {
  const page = await openPage(1280);
  const path = "/club/play", url = origin + path, endpoint = url + "/data";
  const ready = "main[data-club-play] fieldset[data-play-ready]:enabled";
  const login = () => signInOn(page, admin, "Открытые игры", path, ready);
  const status = page.locator("main[data-club-play] > div[role=status]");
  const saved = () => page.evaluate(p => sessionStorage.getItem("migo.play.decision." + p), partition);
  const calls = [];
  let committed;
  await page.route(endpoint, async route => {
    const body = route.request().postDataJSON();
    if (body.lookup || body.command || body.from) calls.push(body);
    if (!body.command) return route.continue();
    if (calls.length === 1 && body.actor === "admin" && body.run === run && body.command.action === "create" &&
        body.command.coachId === 6 && body.command.court === 1 && body.command.date === target) {
      const response = await route.fetch({ maxRedirects: 0, maxRetries: 0 });
      if (response.status() === 200) committed = await response.json();
      await response.dispose();
    }
    return route.abort();
  });
  await login();
  step("create one game with the second coach and lose the reply");
  const coach = page.locator("select[name=coachId]");
  const trainer = (await coach.locator("option[value='6']").innerText()).trim();
  assert.ok(trainer.length > 0);
  await page.locator("select[name=date]").selectOption(target);
  await coach.selectOption("6");
  await page.locator("select[name=start]").selectOption("13:00");
  await page.locator("input[name=rubles]").fill("750");
  await page.locator("select[name=order]").selectOption("manual");
  await page.locator("input[name=rejoin]").uncheck();
  await press(page, "Создать игру");
  await focused(status.filter({ hasText: "Ответ не получен" }));
  const { command } = calls[0];
  assert.ok(committed?.key === command.key && committed.changed && committed.run === run);
  const game = committed.changed, row = committed.board.find(r => r.id === game);
  assert.ok(row.coachId === 6 && row.date === target && row.start === "13:00" && row.terms.fee === 75000);
  assert.deepEqual(JSON.parse(await saved()), { actor: "admin", run, command });
  assert.equal(calls.length, 1);

  return async newRun => {
    await login();
    step("check the new game and named coach from the original tab");
    await focused(status.filter({ hasText: "Клуб создал игру" }));
    const first = page.getByRole("article").first();
    assert.ok((await first.innerText()).includes(trainer));
    await first.getByText("Набор открыт", { exact: true }).waitFor();
    assert.equal(await saved(), null);
    assert.equal(page.url(), url);
    assert.notEqual(newRun, run);
    assert.deepEqual(calls, [
      { actor: "admin", run, command },
      { actor: "admin", run: newRun, lookup: command },
      { actor: "admin", run: newRun, from: game },
    ]);
    console.log("D2 creation in Chrome: committed once, lost reply, signed read and exact coach on the same game after restart.");
  };
}
