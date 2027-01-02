// Real D2 API after restart. Run only through scripts/check_notice_web.py.
import assert from "node:assert/strict";
import { button, exercise, focused } from "./club.mjs";

await exercise(async ({ owner, admin, origin, step, signIn }) => {
  for (const [role, code, width] of [["owner", owner, 1440], ["admin", admin, 320]]) {
    const page = await signIn(code, width, "Тарифы кортов", "/club/tariffs", "main#rates [data-rates-ready]");
    step(role + " tariff history on the newest page");
    const requests = [];
    page.on("request", r => {
      if (r.url() === origin + "/club/tariffs/data" && r.method() === "POST") {
        const { action, actor, revision, historyThrough } = r.postDataJSON();
        requests.push([action, actor, revision, historyThrough]);
      }
    });
    const main = page.locator("main#rates");
    const amount = main.locator("form [name=amount]");
    if (role === "owner") await amount.fill("1834,56");
    else assert.equal(await amount.count(), 0);

    const summary = page.getByText("История изменений", { exact: true });
    const history = main.locator("details").filter({ has: summary });
    const rows = history.locator("ol > li");
    const range = text => focused(history.getByRole("status").filter({ hasText: text }));
    async function checkRows(start, count) {
      const labels = await history.locator("ol > li > b").allTextContents();
      assert.deepEqual(labels.map(t => Number(t.match(/^№ (\d+)/)[1])),
        Array.from({ length: count }, (_, i) => start - i));
    }
    await summary.press("Enter");
    await checkRows(23, 12);
    assert.ok(await button(history, "Новее").first().isDisabled());

    step(role + " original grouped tariff and reprice");
    await button(history, "Ранее").last().press("Enter");
    await range("Записи 13–22 из 22");
    await checkRows(11, 10);
    assert.ok(await button(history, "Ранее").last().isDisabled());
    await rows.first().getByText("Версия 11 · 2 интервала", { exact: true }).press("Enter");
    const terms = (await rows.first().innerText()).replace(/\s+/g, " ");
    assert.match(terms, /17:00–19:00.*1 750,25 ₽.*19:00–21:00.*2 150 ₽/);
    const change = (await rows.nth(5).innerText()).replace(/\s+/g, " ");
    assert.match(change, /№ 6 · .+ · Администратор.*Было 1 700 ₽.*1 876,54 ₽/);

    step(role + " return to recent tariffs without a write");
    await button(history, "Новее").first().press("Enter");
    await range("Записи 1–12 из 22");
    await checkRows(23, 12);
    if (role === "owner") assert.equal(await amount.inputValue(), "1834,56");
    else assert.equal(await amount.count(), 0);
    assert.deepEqual(requests, [["history", role, 23, 11], ["history", role, 23, 23]]);
  }
  console.log("D2 tariff pages: original grouped terms, admin reprice, owner draft and read-only admin.");
});
