// Run only through scripts/check_coach_statement.py --browser.
// The original posting on one day is off by one kopeck behind a later correction.
import assert from "node:assert/strict";
import { button, exercise, focused, press } from "./club.mjs";

await exercise(async ({ owner, bad, good, ruleKey, origin, step, signIn }) => {
  const page = await signIn(owner, 390, "Начисления тренерам", "/club/coach-pay", "main[data-coach-pay] #lessons");
  const desk = page.locator("main[data-coach-pay]");
  const date = desk.getByLabel("День занятий", { exact: true });
  const other = desk.getByLabel("Другой день занятий", { exact: true });
  const alert = desk.getByRole("alert");
  const endpoint = origin + "/club/coach-pay/data";
  let run, partition;
  const reads = [];
  await page.route(endpoint, route => {
    const { actor, action, day } = route.request().postDataJSON();
    reads.push(day);
    if (actor !== "owner" || action !== "read") return route.abort();
    return route.continue();
  });

  async function load(label, expected) {
    const [response] = await Promise.all([
      page.waitForResponse(endpoint), press(desk, label),
    ]);
    assert.equal(response.status(), expected);
    if (expected === 409) {
      assert.deepEqual(await response.json(), { error: "inconsistent" });
      await focused(alert);
      assert.equal(await alert.locator("time").getAttribute("datetime"), bad);
      assert.equal(await desk.locator("#lessons, #rules, article, dl").count(), 0);
      assert.equal(await button(desk, "Ведомость за период").count(), 0);
      assert.equal(await other.inputValue(), bad);
      return;
    }
    const snapshot = await response.json();
    run = snapshot.run;
    partition = snapshot.coachPayPartition;
    await desk.locator("article").first().waitFor();
    await focused(desk.getByRole("status"));
    assert.equal(await alert.count(), 0);
    assert.equal(await date.inputValue(), good);
    assert.equal(await desk.locator("article").count(), 250);
    const amounts = await desk.locator("dl dd").allTextContents();
    assert.deepEqual(amounts.map(value => value.replace(/\s/g, "")), ["38250₽", "31250₽"]);
  }

  step("coach day with corrected amounts");
  await date.fill(good);
  await load("Показать", 200);

  step("coach day inconsistent original");
  await date.fill(bad);
  await load("Показать", 409);

  step("coach day retry pinned to failed date");
  await other.fill(good);
  await load("Повторить загрузку", 409);

  step("coach day intact despite adjacent error");
  await other.fill(good);
  await load("Показать", 200);
  assert.deepEqual(reads, [good, bad, bad, good]);
  console.log("D2 browser coach day: 250 corrections, two refusals on the same day, intact totals restored.");

  // Model the exact reference left behind by a discarded rule reply.
  // The outer fixture checks the entire ledger before and after the browser.
  step("coach rule after reload");
  assert.ok(partition && run && ruleKey);
  const ref = {lookup:"set", key:ruleKey, revision:0};
  const slot = "migo.coach-pay.pending." + partition;
  await page.evaluate(([slot,ref])=>sessionStorage.setItem(slot, JSON.stringify(ref)), [slot,ref]);
  await page.unroute(endpoint);
  const calls = [];
  await page.route(endpoint, route => {
    const cmd = route.request().postDataJSON();
    calls.push(cmd);
    if (cmd.actor !== "owner" || !["read","lookup"].includes(cmd.action)) return route.abort();
    return route.continue();
  });
  await page.reload();
  await focused(desk.getByRole("status").filter({hasText:"Правило сохранено. Редакция правила 1."}));
  assert.deepEqual(calls, [{actor:"owner",action:"read"},{actor:"owner",action:"lookup",run,...ref}]);
  assert.equal(await page.evaluate(k=>sessionStorage.getItem(k),slot), null);
  console.log("D2 browser coach receipt: existing rule found after reload with one read and one lookup, no write.");
});
