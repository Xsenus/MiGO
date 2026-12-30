// The same two signed-in D2 profiles on the disposable LocalClub. No mocked responses.
import assert from "node:assert/strict";
import { button, focused, press } from "./club.mjs";

export async function tariffRevisions(desk, staff, origin, step, [first, change, next, last]) {
  const ready = "main#rates [data-rates-ready]";
  const edit = page => page.getByRole("form", { name: "Изменить цену" });
  const add = page => page.locator("form").filter({ has: page.getByRole("heading", { name: "Новый тариф" }) });
  const field = (root, name) => root.locator("[name=" + name + "]");
  const message = (page, text) => page.getByRole("status").getByText(text).waitFor();
  const version = (page, n) => page.getByText(new RegExp("Время клуба · Версия " + n + "$")).waitFor();
  const amounts = async (form, price, coach) => {
    await field(form, "amount").fill(price);
    await field(form, "coach").fill(coach);
  };
  async function policy(allowed, revision) {
    await field(desk, "admin").setChecked(allowed);
    await press(desk, "Сохранить настройки");
    await message(desk, "Настройки сохранены · версия " + revision);
  }
  async function publish(court, revision) {
    const form = add(desk);
    await field(form, "court").selectOption(court);
    await field(form, "from").fill(first);
    await field(form, "through").fill(last);
    await amounts(form, "1600", "500");
    await press(form, "Добавить тариф");
    await message(desk, "Тариф добавлен · версия " + revision);
  }

  step("tariffs via the same two D2 profiles");
  for (const page of [desk, staff]) {
    assert.ok(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth));
    await page.goto(origin + "/club/staff");
    await page.getByRole("link", { name: "Тарифы кортов", exact: true }).click();
    await page.locator(ready).waitFor();
    assert.equal(page.url(), origin + "/club/tariffs");
    await version(page, 1);
  }
  await staff.getByText(/Доступен только просмотр/).waitFor();
  await policy(true, 2);
  await publish("1", 3);
  await press(staff, "Обновить");
  await version(staff, 3);

  step("another court preserves both drafts");
  const draft = edit(staff);
  await field(add(staff), "amount").fill("9999,99");
  await press(staff, "Изменить цену");
  await field(draft, "since").fill(next);
  await amounts(draft, "1876,54", "432,10");
  async function intact() {
    assert.equal(await field(add(staff), "amount").inputValue(), "9999,99");
    assert.equal(await field(draft, "since").inputValue(), next);
    assert.equal(await field(draft, "amount").inputValue(), "1876,54");
    assert.equal(await field(draft, "coach").inputValue(), "432,10");
    assert.ok(await staff.evaluate(() => document.documentElement.scrollWidth <= innerWidth));
  }
  await publish("3", 4);
  await press(staff, "Обновить");
  await version(staff, 4);
  await intact();

  step("different prices under the same ID and coached total");
  await press(desk.getByRole("listitem").filter({ hasText: "Корт 1 ·" }), "Изменить цену");
  await field(edit(desk), "since").fill(change);
  await amounts(edit(desk), "1700", "400");
  await press(desk, "Сохранить цену");
  await message(desk, "Цена изменена · версия 5");

  const writes = [];
  staff.on("request", request => {
    if (request.url() !== origin + "/club/tariffs/data") return;
    const { action, revision } = request.postDataJSON();
    if (action !== "read") writes.push([action, revision]);
  });
  const [stale] = await Promise.all([
    staff.waitForResponse(r => r.url() === origin + "/club/tariffs/data"),
    press(draft, "Сохранить цену"),
  ]);
  assert.equal(stale.status(), 409);
  await message(staff, /Список изменился/);
  await press(staff, "Обновить тарифы");
  await version(staff, 5);
  await intact();
  assert.ok(await field(draft, "amount").isDisabled());
  assert.equal(await button(draft, "Сохранить цену").count(), 0);
  await press(staff, "К черновику");
  await focused(button(draft, "Продолжить правку"));
  assert.match(await draft.innerText(), /1\s?700\s?₽\/ч.*400\s?₽/);
  assert.deepEqual(writes, [["reprice", 4]]);

  step("reviewed future price and authorship");
  await press(draft, "Продолжить правку");
  await focused(field(draft, "since"));
  await intact();
  await press(draft, "Сохранить цену");
  await message(staff, "Цена изменена · версия 6");
  assert.deepEqual(writes, [["reprice", 4], ["reprice", 5]]);
  assert.equal(await draft.count(), 0);
  assert.equal(await field(add(staff), "amount").inputValue(), "9999,99");
  await staff.locator("summary").press("Enter");
  const item = staff.locator("details ol > li:first-child");
  await item.getByText(/№ 6 · .+ · Администратор/).waitFor();
  assert.match(await item.innerText(), /Было 1\s?700\s?₽\/ч · тренер \+400\s?₽/);
  assert.match(await item.innerText(), /1\s?876,54\s?₽\/ч · тренер \+432,1\s?₽/);

  step("revoked tariff access at refresh");
  await press(desk, "Обновить");
  await version(desk, 6);
  await policy(false, 7);
  await press(staff, "Обновить");
  await version(staff, 7);
  await message(staff, /Право на изменение тарифов отозвано/);
  assert.equal(await staff.locator("main#rates form").count(), 0);
  assert.deepEqual(writes, [["reprice", 4], ["reprice", 5]]);
  console.log("D2 browser tariffs: both drafts, 409, review, two cutovers, history and revocation OK.");
}
