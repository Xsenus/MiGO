// Run only through scripts/check_notice_web.py.
import assert from "node:assert/strict";
import { button, exercise, focused, loseReply, press } from "./club.mjs";
import { tariffRevisions } from "./tariff-revisions.mjs";

await exercise(async ({ owner, admin, origin, step, signIn, days }) => {
  const selector = 'section[aria-label="Разбор уведомлений"]';
  const desk = await signIn(owner, 1440, "Уведомления", "/club/channels", selector);
  const staff = await signIn(admin, 320, "Уведомления", "/club/channels", selector);
  const policy = desk.locator(selector), review = staff.locator(selector);
  const restore = "Восстановить в ящике";
  const path = origin + "/club/channels/notice";
  async function filter(screen, value, count, buttons) {
    const select = screen.getByRole("combobox", { name: "Состояние сообщения" });
    await select.focus();
    await select.selectOption(value);
    await screen.getByRole("status").getByText(count ? new RegExp("на странице " + count + " · часть 1$") :
      /По этому фильтру заданий нет/).waitFor();
    await focused(select);
    assert.equal(await select.inputValue(), value);
    assert.equal(await screen.getByRole("listitem").count(), count);
    assert.equal(await screen.getByRole("listitem").getByRole("button").count(), buttons);
  }
  async function preview(screen, party) {
    const rows = screen.getByRole("listitem");
    assert.equal(await rows.getByRole("button").count(), 1);
    await rows.filter({ hasText: party }).getByRole("button").press("Enter");
    await focused(screen.getByText(/Ящик проверен/));
    assert.equal(await button(screen, restore).count(), 1);
  }

  step("owner-only inbox and explicit grant");
  await press(review, "Разбор уведомлений");
  await focused(review.getByText(/только владелец/));
  assert.equal(await review.getByRole("listitem").count(), 0);
  assert.equal(await review.getByRole("combobox").count(), 0);
  await press(policy, "Разбор уведомлений");
  await focused(policy.getByText(/Задания после четырёх попыток/));
  const allow = policy.getByRole("checkbox");
  assert.equal(await allow.isChecked(), false);
  step("owner filters beyond the first page without a restore");
  await filter(policy, "missing", 4, 2);
  await filter(policy, "different", 1, 0);
  await filter(policy, "repeated", 0, 0);
  await filter(policy, "all", 10, 1);
  await allow.check();
  await press(policy, "Разрешить доступ");
  await focused(policy.getByText(/Доступ администраторам открыт/));
  await press(review, "Обновить список");
  await focused(review.getByText(/часть 1$/));
  assert.equal(await review.getByRole("checkbox").count(), 0);
  assert.equal(await review.getByRole("listitem").count(), 10);
  for (const reason of ["Доступ получателя закрыт", "Срок предложения истёк",
    "Содержимое отличается. Нужна сверка"]) {
    assert.equal(await review.getByText(reason, { exact: true }).count(), 1);
  }
  assert.equal(await review.getByRole("listitem").getByRole("button").count(), 1);

  step("second page and acknowledgement loss");
  await press(review, "Следующая часть");
  await focused(review.getByText(/часть 2$/));
  assert.equal(await review.getByRole("listitem").count(), 2);
  await preview(review, "Игрок");
  const once = await loseReply(staff, path, "retry", response =>
    response.items.length === 1 && response.items[0].status === "repeated" && response.items[0].own);
  await press(review, restore);
  await focused(review.getByText(/Не удалось подтвердить восстановление/));
  once();
  assert.equal(await button(review, restore).count(), 0);
  await press(review, "Проверить результат");
  await focused(review.getByText(/В ящике есть восстановленное сообщение/));
  await review.getByText(/Администратор \(вы\)/).waitFor();
  await press(review, "Вернуться к списку");
  await focused(review.getByText(/часть 2$/));
  assert.equal(await review.getByRole("listitem").getByRole("button").count(), 0);
  once();
  await staff.unroute(path);

  step("admin preview revoked before restore");
  await press(review, "Предыдущая часть");
  await focused(review.getByText(/часть 1$/));
  await filter(review, "missing", 3, 1);
  await preview(review, "Администраторы");
  await allow.uncheck();
  await press(policy, "Отозвать доступ");
  await focused(policy.getByText(/Доступ оставлен владельцу/));
  const [denial] = await Promise.all([
    staff.waitForResponse(r => r.url() === path && r.request().postDataJSON().action === "retry"),
    press(review, restore),
  ]);
  assert.equal(denial.status(), 403);
  await focused(review.getByText(/Доступ изменился/));
  assert.equal(await button(review, restore).count(), 0);
  await press(review, "Загрузить заново");
  await focused(review.getByText(/только владелец/));
  assert.equal(await review.getByRole("listitem").count(), 0);
  assert.equal(await review.getByRole("combobox").count(), 0);

  step("owner recovers the remaining message");
  await filter(policy, "missing", 3, 1);
  await preview(policy, "Администраторы");
  await press(policy, restore);
  await focused(policy.getByText(/В ящике есть восстановленное сообщение/));
  await policy.getByText(/Владелец \(вы\)/).waitFor();
  await press(policy, "Вернуться к списку");
  await focused(policy.getByText(/часть 1$/));
  assert.equal(await policy.getByRole("combobox").inputValue(), "missing");
  assert.equal(await policy.getByRole("listitem").count(), 2);
  assert.equal(await policy.getByRole("listitem").getByRole("button").count(), 0);
  await filter(policy, "repeated", 2, 0);
  await policy.getByText(/Владелец \(вы\)/).waitFor();
  await policy.getByText(/^Администратор ·/).waitFor();
  console.log("D2 browser notice filters: owner, delegated admin, empty list, both restored authors OK.");
  console.log("D2 browser notices: 12 jobs, second page restored once, revoked retry refused, owner recovered one.");
  await tariffRevisions(desk, staff, origin, step, days);
});
