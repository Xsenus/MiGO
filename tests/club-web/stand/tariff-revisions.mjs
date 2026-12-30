// Run only through scripts/check_notice_web.py on its disposable D2 LocalClub.
import assert from "node:assert/strict";
import { button, exercise, focused, press } from "./club.mjs";

await exercise(async ({ owner, admin, origin, step, signIn, openPage, days }) => {
  const [first, change, next, last] = days;
  const ready = "main#rates [data-rates-ready]";
  const desk = await signIn(owner, 1440, "Тарифы кортов", "/club/tariffs", ready);
  const staff = await signIn(admin, 320, "Тарифы кортов", "/club/tariffs", ready);
  const edit = page => page.getByRole("form", { name: "Изменить цену" });
  const add = page => page.locator("form").filter({ has: page.getByRole("heading", { name: "Новый тариф" }) });
  const field = (root, name) => root.locator("[name=" + name + "]");
  // The text appears before the next animation frame moves focus. Let that
  // move finish before sending Enter to another control on this page.
  const message = (page, text) => focused(page.getByRole("status").filter({ hasText: text }));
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

  step("tariffs via two D2 profiles");
  await version(desk, 1);
  await version(staff, 1);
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

  step("player selects the original split before both revisions");
  const player = await openPage(768);
  let commands = 0;
  player.on("request", request => {
    if (request.url() === origin + "/club/gateway" && request.method() === "POST" &&
        request.postDataJSON().command) commands++;
  });
  await player.goto(origin + "/club");
  assert.equal(player.url(), origin + "/club");
  const date = value => player.locator('input[name=date][value="' + value + '"]');
  const lesson = player.locator('input[name=slot][value="14:00-1"]');
  const coach = player.locator("select[name=coach]");
  const dialog = player.getByRole("dialog");
  const normalize = text => text.replace(/\s+/g, " ").trim();
  async function review(label, [court, fee, total]) {
    await press(player, label);
    const cost = dialog.locator('dl[aria-label="Стоимость занятия"]');
    await cost.waitFor();
    assert.deepEqual((await cost.locator("dt, dd").allInnerTexts()).map(normalize),
      ["Аренда корта", court, "Тренер", fee, "Итого", total]);
    await player.keyboard.press("Escape");
    await focused(button(player, label));
    assert.equal(commands, 0);
  }
  await date(next).check();
  await coach.selectOption("5");
  const trainer = await coach.locator("option:checked").innerText();
  const day = new Intl.DateTimeFormat("ru-RU", { day: "numeric", month: "long", timeZone: "UTC" });
  const lessonLabel = day.format(new Date(next)) + " · 14:00–15:00 · Корт 1 · " + trainer;
  await lesson.press("Space");
  await review("К проверке", ["1 600 ₽", "500 ₽", "2 100 ₽"]);

  step("different prices under the same ID and coached total");
  await press(desk.getByRole("listitem").filter({ hasText: "Корт 1 ·" }), "Изменить цену");
  await field(edit(desk), "since").fill(change);
  await amounts(edit(desk), "1700", "400");
  await press(desk, "Сохранить цену");
  await message(desk, "Цена изменена · версия 5");

  step("unchanged total still requires review of both player prices");
  await press(player, "Обновить");
  const split = player.getByRole("status").filter({ hasText: "Изменились цена корта и доплата за тренера." });
  await focused(split);
  assert.equal(await split.locator("strong").innerText(), "Изменились цена корта и доплата за тренера.");
  assert.deepEqual((await split.locator("p").allInnerTexts()).map(normalize), [
    lessonLabel,
    "Корт · было 1 600 ₽, теперь 1 700 ₽",
    "Тренер · было 500 ₽, теперь 400 ₽",
    "Итого без изменений · 2 100 ₽",
  ]);
  assert.ok(await date(next).isChecked() && await lesson.isChecked());
  assert.equal(await coach.inputValue(), "5");
  await review("Проверить новые условия", ["1 700 ₽", "400 ₽", "2 100 ₽"]);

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

  step("resume the reviewed draft and focus its date");
  await press(draft, "Продолжить правку");
  await focused(field(draft, "since"));
  await intact();
  step("save the reviewed future price and focus the result");
  await press(draft, "Сохранить цену");
  await message(staff, "Цена изменена · версия 6");
  assert.deepEqual(writes, [["reprice", 4], ["reprice", 5]]);
  assert.equal(await draft.count(), 0);
  assert.equal(await field(add(staff), "amount").inputValue(), "9999,99");
  step("open tariff history from the keyboard");
  await staff.locator("summary").press("Enter");
  await staff.locator("details[open] ol").waitFor();
  const history = staff.locator("details ol > li");
  const stamp = new Intl.DateTimeFormat("ru-RU", { day: "numeric", month: "short", year: "numeric", timeZone: "UTC" });
  const display = iso => normalize(stamp.format(new Date(iso)));
  async function revision(index, author, before, after, since) {
    step(index === 0 ? "administrator history at revision six" : "owner history at revision five");
    const item = history.nth(index);
    await item.getByText(author).waitFor();
    const lines = (await item.locator("p").allInnerTexts()).map(normalize);
    assert.deepEqual(lines.slice(0, 2), ["Цена изменена", "Было " + before]);
    step(index === 0 ? "administrator revised rates and dates" : "owner revised rates and dates");
    assert.deepEqual(lines.slice(2), [
      "Корт 1 · 09:00–17:00 · " + after + " " + display(since) + " — " + display(last) + " · Каждый день",
    ]);
  }
  await revision(0, /№ 6 · .+ · Администратор/, "1 700 ₽/ч · тренер +400 ₽", "1 876,54 ₽/ч · тренер +432,1 ₽", next);
  await revision(1, /№ 5 · .+ · Владелец/, "1 600 ₽/ч · тренер +500 ₽", "1 700 ₽/ч · тренер +400 ₽", change);

  step("second revision changes the selected day but preserves the previous day");
  await press(player, "Обновить");
  const changed = player.getByRole("status").filter({ hasText: "Цена изменилась." });
  await focused(changed);
  assert.deepEqual((await changed.locator("p").allInnerTexts()).map(normalize), [
    lessonLabel,
    "Корт · было 1 700 ₽, теперь 1 876,54 ₽",
    "Тренер · было 400 ₽, теперь 432,1 ₽",
    "Итого · было 2 100 ₽, теперь 2 308,64 ₽",
  ]);
  await review("Проверить новую цену", ["1 876,54 ₽", "432,1 ₽", "2 308,64 ₽"]);
  await date(change).check();
  await lesson.press("Space");
  await review("К проверке", ["1 700 ₽", "400 ₽", "2 100 ₽"]);

  step("revoked tariff access at refresh");
  await press(desk, "Обновить");
  await version(desk, 6);
  await policy(false, 7);
  await press(staff, "Обновить");
  await version(staff, 7);
  await message(staff, /Право на изменение тарифов отозвано/);
  assert.equal(await staff.locator("main#rates form").count(), 0);
  assert.deepEqual(writes, [["reprice", 4], ["reprice", 5]]);
  assert.equal(commands, 0);
  console.log("D2 browser tariffs: both drafts, 409, review, two cutovers, history and revocation OK.");
  console.log("D2 player prices: equal total, both parts, two dated revisions, previous day preserved, zero commands.");
});
