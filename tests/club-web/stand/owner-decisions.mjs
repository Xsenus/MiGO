// Run only through scripts/check_decision_web.py.
import assert from "node:assert/strict";
import { button, exercise, focused, loseReply, press } from "./club.mjs";

const dialog = page => page.getByRole("dialog", { name: "Разбор расхождений" });

await exercise(async ({ owner, finance, day, quiet, targets, origin, step, signIn }) => {
  const desk = await signIn(owner, 1440, "Загрузка кортов", "/club/reports", '[data-club-report="owner"]');
  const accounts = await signIn(finance, 390, "Сверка платежей", "/club/reports", '[data-club-report="finance"]');
  const summary = desk.locator('[data-club-report="owner-summary"]');
  const period = desk.locator("select[name=date]");
  const review = dialog(desk), row = dialog(accounts);
  const seat = "Решение по записи " + targets["14:00"];
  const another = "Решение по записи " + targets["10:00"];
  async function counts(waiting, closed) {
    const values = summary.locator('dl[aria-label="Решения за период"] dd');
    await values.filter({ hasText: waiting + " из 3" }).waitFor();
    assert.deepEqual(await values.allTextContents(), [waiting + " из 3", "0", String(closed)]);
    assert.equal(await period.inputValue(), day);
    assert.equal(await button(desk, "Скачать CSV").count(), 0);
  }

  step("incomplete court week");
  const usage = desk.locator('[data-club-report="owner"]');
  const save = button(desk, "Скачать CSV");
  assert.equal(await usage.locator("tbody tr").count(), 21);
  // Drop one occupied court from a single authorized reply, keeping the
  // original totals and file. Subsequent requests go to D2 unmodified.
  let dropped = false;
  await desk.route(origin + "/club/reports/data", async route => {
    const response = await route.fetch({ maxRedirects:0, maxRetries:0 });
    try {
      if (response.status() !== 200) return await route.fulfill({ response });
      const report = await response.json();
      const index = report.rows.findIndex(row => row.date === day && row.booked > 0);
      if (report.actor === "owner" && report.date === null && report.rows.length === 21 && index >= 0) {
        report.rows.splice(index, 1);
        dropped = true;
      }
      await route.fulfill({ status:200, json:report });
    } finally { await response.dispose(); }
  }, { times:1 });
  await desk.reload();
  await desk.getByRole("status").getByText(/Выберите один день/).waitFor();
  assert.equal(dropped, true);
  assert.equal(await usage.count(), 0);
  assert.ok(await save.isDisabled());
  assert.equal(await period.locator("option").count(), 8);
  step("fresh owner day after missing court");
  await period.focus();
  await period.selectOption(day);
  await usage.waitFor();
  await focused(period);
  assert.equal(await usage.locator("tbody tr").count(), 3);
  assert.deepEqual(await usage.locator("time").evaluateAll(items=>items.map(item=>item.dateTime)), [day,day,day]);
  assert.deepEqual(await usage.locator("dl dd").allTextContents(), ["3 из 36","0","0 ч","0"]);
  assert.ok(await save.isEnabled());
  await period.selectOption("");
  await usage.locator("tbody tr").nth(20).waitFor();
  assert.ok(await save.isEnabled());
  console.log("D2 court week: missing occupied court, CSV blocked, fresh day and 21 rows restored.");

  step("day selection");
  await press(desk, "Сводка расхождений");
  await summary.waitFor();
  await period.selectOption(quiet);
  await summary.getByText(/нет расхождений для разбора/).waitFor();
  await period.selectOption(day);
  await counts(3, 0);

  step("default owner-only policy");
  await press(accounts, seat);
  await focused(row.getByText(/только владелец/));
  assert.equal(await button(row, "Закрыть расхождение").count(), 0);
  await accounts.keyboard.press("Escape");
  await focused(button(accounts, seat));

  step("owner inspection");
  await press(desk, "Разбор расхождений");
  const grant = review.getByRole("checkbox");
  await grant.waitFor();
  assert.equal(await grant.isChecked(), false);
  assert.equal(await review.locator("[name=gameDate]").inputValue(), day);
  await review.locator("[name=bookingNumber]").fill(targets["11:00"]);
  await review.locator("[name=gameStart]").selectOption("11:00");
  await press(review, "Проверить запись");
  await focused(review.getByText("Расхождение открыто"));
  step("owner queue from a selected day");
  await press(review, "Выбрать из списка");
  await focused(review.getByText(/Ждут решения · часть 1 · записей 3/));
  assert.equal(await review.getByRole("listitem").count(), 3);
  assert.equal(await review.locator("[name=resolution]").count(), 0);
  await press(review, "Проверить запись " + targets["14:00"]);
  await focused(review.getByText("Расхождение открыто"));
  await review.getByText("№ " + targets["14:00"], { exact:true }).waitFor();
  await press(review, "К списку");
  await focused(review.getByText(/Ждут решения · часть 1 · записей 3/));
  await press(review, "Проверить запись " + targets["11:00"]);
  await focused(review.getByText("Расхождение открыто"));
  await review.getByText("№ " + targets["11:00"], { exact:true }).waitFor();
  await review.locator("[name=resolution]").selectOption("reconciled");

  step("response loss after commit");
  const verifyWrite = await loseReply(desk, origin + "/club/reports/dispute", "close",
    reply => reply.closed === true);
  await press(review, "Закрыть расхождение");
  await focused(review.getByText(/Не удалось подтвердить сохранение/));
  verifyWrite();
  assert.equal(await button(review, "Закрыть расхождение").count(), 0);
  step("recover committed decision after reload");
  await desk.reload();
  await press(desk, "Сводка расхождений");
  await summary.waitFor();
  await period.selectOption(day);
  await counts(2, 1);
  await press(desk, "Разбор расхождений");
  await focused(review.getByText(/В этой вкладке осталось/));
  await press(review, "Проверить моё решение");
  await focused(review.getByText("Ваше решение по " + targets["11:00"] + " сохранено в журнале под № 1.", {exact:false}));
  assert.equal(await button(review,"Проверить моё решение").count(),0);
  verifyWrite();
  console.log("D2 owner decision: exact journal entry after reload, one write.");
  await press(review, "Выбрать из списка");
  await focused(review.getByText(/Ждут решения · часть 1 · записей 2/));
  await review.locator("[name=decisionFilter]").selectOption("closed");
  await press(review, "Показать");
  await focused(review.getByText(/Закрыты · часть 1 · записей 1/));
  await press(review, "Проверить запись " + targets["11:00"]);
  await focused(review.getByText("Расхождение закрыто"));
  await review.getByText("Данные сверены").waitFor();
  await press(review, "История решений");
  await focused(review.getByText("История решений по записи " + targets["11:00"]));
  assert.equal(await review.getByText("Данные сверены").count(), 1);
  await press(review, "К списку");
  await focused(review.getByText(/Закрыты · часть 1 · записей 1/));
  await review.locator("[name=decisionFilter]").selectOption("waiting");
  await press(review, "Показать");
  await focused(review.getByText(/Ждут решения · часть 1 · записей 2/));
  assert.equal(await review.getByText("№ " + targets["11:00"]).count(), 0);
  await review.locator("[name=decisionFilter]").selectOption("closed");
  await press(review, "Показать");
  await focused(review.getByText(/Закрыты · часть 1 · записей 1/));
  await review.getByText("№ " + targets["11:00"], { exact:true }).waitFor();
  verifyWrite();
  await desk.keyboard.press("Escape");
  await counts(2, 1);
  await focused(button(desk, "Обновить"));

  step("grant and close Open Play seat");
  await press(desk, "Разбор расхождений");
  await grant.check();
  await press(review, "Разрешить доступ");
  await focused(review.getByText("Финансисты теперь могут закрывать расхождения."));
  await press(accounts, seat);
  await focused(row.getByText("Расхождение открыто"));
  await row.locator("[name=resolution]").selectOption("duplicate");
  await press(row, "Закрыть расхождение");
  await focused(row.getByText("Расхождение закрыто"));
  await row.getByText("Дубль подтверждён").waitFor();
  await accounts.keyboard.press("Escape");
  await focused(button(accounts, seat));

  step("revoke while a different booking is open");
  await press(accounts, another);
  await focused(row.getByText("Расхождение открыто"));
  await row.locator("[name=resolution]").selectOption("reconciled");
  await grant.uncheck();
  await press(review, "Отозвать доступ");
  await focused(review.getByText("Доступ оставлен только владельцу."));
  const [denial] = await Promise.all([
    accounts.waitForResponse(response => response.url() === origin + "/club/reports/dispute"
      && response.request().postDataJSON().action === "close"),
    press(row, "Закрыть расхождение"),
  ]);
  assert.equal(denial.status(), 403);
  await focused(row.getByText(/Доступ изменился/));
  assert.equal(await button(row, "Закрыть расхождение").count(), 0);
  await accounts.keyboard.press("Escape");
  await focused(button(accounts, another));

  step("final owner totals");
  await desk.keyboard.press("Escape");
  await focused(button(desk, "Разбор расхождений"));
  await press(desk, "Обновить");
  await counts(1, 2);
  await press(desk, "Разбор расхождений");
  await press(review, "Выбрать из списка");
  await focused(review.getByText(/Ждут решения · часть 1 · записей 1/));
  await review.getByText("№ " + targets["10:00"], { exact:true }).waitFor();
  await desk.keyboard.press("Escape");
  await focused(button(desk, "Разбор расхождений"));
  assert.equal(await summary.getByText(/MG-|OP-/).count(), 0);
  console.log("D2 owner cases: booking and seat opened by number, day queue 3 -> 2 -> 1, private summary OK.");
  verifyWrite();
  console.log("D2 browser: owner day totals 3/3 -> 2/3 -> 1/3, real commit read back, revoked write refused.");
});
