// Requires a fresh disposable LocalClub. This scenario uses the actual one-minute deadline.
const { chromium, webkit, expect } = require("@playwright/test");
const { AxeBuilder } = require("@axe-core/playwright");
const assert = require("node:assert/strict");
const path = require("node:path");
const port = process.env.CLUB_TEST_PORT || "3137";
assert.match(port, /^[1-9]\d{0,4}$/);
const base = "http://127.0.0.1:" + port + "/club";
const button = (page, name) => page.getByRole("button", { name, exact: true });
const role = (p, value) => p.locator("select[name=role]").selectOption(value);
const ready = async p => {
  await expect(p.locator("[data-play-ready]")).toBeEnabled();
  await expect(p.locator("select[name=role]")).toBeEnabled();
};
const refresh = async p => {
  await button(p,"Обновить").click();
  await ready(p);
};
const game = (page, court) => page.getByRole("article").filter({hasText: "Корт " + court});
async function capture(page, name) {
  if (process.env.CLUB_SCREENSHOTS)
    await page.screenshot({path: path.join(process.env.CLUB_SCREENSHOTS, name + ".png"), fullPage: true});
  assert.equal(await page.evaluate(() => document.documentElement.scrollWidth > innerWidth), false, name);
  const { violations } = await new AxeBuilder({page}).analyze();
  assert.deepEqual(violations.map(v => [v.id,v.nodes.map(n => n.target)]), [], name);
}

(async () => {
  const desktop = await chromium.launch({channel:"chrome"});
  const mobile = await webkit.launch();
  try {
    const view = async (browser,width,height) =>
      (await browser.newContext({locale:"ru-RU",viewport:{width,height}})).newPage();
    const staff = await view(desktop,1440,960);
    const player = await view(mobile,390,860);
    const guest = await view(desktop,320,780);
    const errors = [];
    for (const page of [staff,player,guest]) {
      page.setDefaultTimeout(6000);
      page.on("pageerror", e => errors.push(e.message));
      await page.goto(base + "/play");
      await ready(page);
    }
    await button(staff, "Перейти к созданию игры").click();
    await ready(staff);
    await role(guest,"guest");
    await ready(guest);
    const form = staff.locator("form");
    await capture(staff,"play-setup");
    const deadlines = [];
    const starts = {};
    for (const court of [1,2,3]) {
      await form.getByRole("combobox",{name:"Корт",exact:true}).selectOption(String(court));
      await form.locator("[name=cutoff]").selectOption(court === 3 ? "60" : "0");
      if (court === 3) {
        await form.locator("[name=minimum]").fill("1");
        await form.locator("[name=capacity]").fill("1");
        await form.locator("[name=order]").selectOption("manual");
      }
      const response = staff.waitForResponse(r => r.url() === base + "/play/data");
      await button(staff,"Создать игру").click();
      const reply = await (await response).json();
      assert.equal(reply.board?.length, court, "Game creation failed " + reply.error);
      const created = reply.board.find(g => g.court === court);
      starts[court] = created.start;
      if (court !== 3) deadlines.push(Date.parse(created.deadline));
      await ready(staff);
    }
    await refresh(player);
    await refresh(guest);
    for (const court of [1,2,3]) {
      await game(player,court).getByRole("button",{name:/Записаться за/}).click();
      await ready(player);
      await expect(game(player,court)).toContainText("Вы в игре");
    }
    await refresh(guest);
    await button(game(guest,3),"Встать в очередь").click();
    await ready(guest);
    await refresh(player);
    await button(game(player,3),"Выйти из игры").click();
    await ready(player);
    await refresh(staff);
    await button(game(staff,3),"Пригласить · Женя").click();
    await ready(staff);
    await refresh(guest);
    await capture(guest,"play-offer");
    await expect(game(guest,3).getByText(/^Ваше место до /)).toBeVisible();
    await expect(game(guest,3).getByText("Ваше приглашение",{exact:true})).toHaveCount(0);
    for (const label of ["Принять приглашение","Отказаться"]) {
      await expect(button(game(guest,3),label)).toHaveAccessibleDescription(/Корт 3 · 500\s*₽ за место .*Ваше место до /);
    }
    await button(game(guest,3),"Принять приглашение").click();
    await ready(guest);
    await expect(game(guest,3)).toContainText("Вы в игре");
    await capture(player,"play-player");
    const remaining = Math.max(...deadlines) - Date.now();
    assert(remaining < 61000);
    if (remaining > 0) await new Promise(resolve => setTimeout(resolve, remaining + 100));
    // No refresh of the game board yet. Expiration and delivery must also work in the background.
    const inbox = async actor => {
      const response = await staff.request.post(base + "/gateway", {
        headers: {Origin:new URL(base).origin}, data: {actor},
      });
      assert.equal(response.status(),200);
      return (await response.json()).calendar.notices;
    };
    await expect.poll(async () => (await inbox("admin")).filter(n => n.kind==="decision").length,
      {timeout:9500}).toBe(2);
    await refresh(staff);
    await expect(staff.getByText("Ждём решения",{exact:true})).toHaveCount(2);
    await capture(staff,"play-decision");
    await refresh(guest);
    await expect(game(guest,1).getByRole("button")).toHaveCount(0);
    await button(game(staff,1),"Отменить игру").click();
    await staff.keyboard.press("Escape");
    await expect(button(game(staff,1),"Отменить игру")).toBeFocused();
    await button(game(staff,1),"Отменить игру").click();
    await button(staff,"Подтвердить отмену").click();
    await ready(staff);
    await button(game(staff,2),"Провести игру").click();
    await ready(staff);
    await refresh(player);
    await expect(game(player,1)).toContainText("Запрошен возврат");
    await expect(game(player,2)).toContainText("Игра состоится");
    await expect(game(player,3)).toContainText(/Возвращено 500/);
    await expect(game(player,3)).not.toContainText("Запрошен возврат");
    const mixed = await staff.request.post(base + "/reports/data", {
      headers: {Origin:new URL(base).origin}, data: {actor:"finance",date:null},
    });
    assert.equal(mixed.status(),200);
    const mixedSeats = (await mixed.json()).rows.filter(row=>row.seat);
    assert.deepEqual(mixedSeats.map(r=>r.payment).sort(),["paid","paid","refunded","requested"]);
    await capture(player,"play-refund");
    await refresh(guest);
    await expect(game(guest,1)).not.toContainText("Запрошен возврат");
    await expect(game(guest,3)).not.toContainText("Возвращено");
    await expect.poll(async () => (await inbox("player")).filter(n=>n.kind==="refund_requested").length,
      {timeout:5000}).toBe(2);
    const events = await inbox("player");
    for (const kind of ["hold","game_cancelled"])
      assert.equal(events.filter(n=>n.kind===kind).length,1);
    assert(!(await inbox("guest")).some(n=>["refund_requested","game_cancelled","hold","decision"].includes(n.kind)));
    await expect(game(guest,2).getByRole("button",{name:/Записаться за/})).toBeVisible();
    await guest.route("**/club/play/data",r=>r.abort("failed"),{times:1});
    await button(guest,"Обновить").click();
    await expect(guest.getByRole("status")).toBeFocused();
    await button(guest,"Обновить список").click();
    await ready(guest);
    await staff.goto(base);
    await staff.locator("[data-club-calendar]").waitFor();
    await staff.locator("input[name=date]").nth(1).check();
    await expect(staff.locator('input[name=slot][value="' + starts[1] + '-1"]')).toHaveCount(1);
    await expect(staff.locator('input[name=slot][value="' + starts[2] + '-2"]')).toHaveCount(0);
    const date = await staff.locator("input[name=date]:checked").inputValue();
    await role(staff,"admin");
    const messages = staff.locator("details");
    await messages.locator("summary").focus();
    await staff.keyboard.press("Enter");
    await expect(messages.getByText("Недобор участников",{exact:true})).toHaveCount(2);
    await capture(staff,"inbox-admin");
    await messages.getByRole("link",{name:"К играм"}).first().click();
    await ready(staff);
    await expect(staff.locator("select[name=role]")).toHaveValue("admin");
    await player.goto(base);
    await player.locator("details summary").click();
    await expect(player.locator("details")).toContainText("Запрошен полный возврат за место");
    await capture(player,"inbox-player");
    await guest.goto(base + "/play");
    await ready(guest);
    await role(guest,"player");
    await ready(guest);
    await expect.poll(async () => {
      await refresh(guest);
      return game(guest,1).innerText();
    }, {timeout:26000,intervals:[500,1000]}).toContain("Возвращено 500");
    await expect(game(guest,1)).not.toContainText("Запрошен возврат");
    await capture(guest,"play-confirmed-320");
    for (const page of [staff, player, guest]) {
      await page.goto(base + "/reports");
      await page.locator("[data-club-report=owner]").waitFor();
      await page.locator("select[name=date]").selectOption(date);
      await page.locator("[data-club-report=owner]").waitFor();
      const request = page.waitForResponse(r => r.url() === base + "/reports/data" &&
        r.request().postDataJSON().actor === "finance");
      await role(page,"finance");
      const report = await (await request).json();
      assert.equal(report.date,date);
      const seats = report.rows.filter(row => row.seat);
      assert.equal(seats.length,4);
      assert.equal(seats.filter(r=>r.payment==="refunded").length,2);
      assert(seats.every(r=>r.matched && r.price===50000 && r.number.startsWith("OP-")));
      assert.equal(report.total.requested,0);
      assert.equal(report.total.refunded,100000);
      assert.equal(report.total.collected,200000);
      assert.equal(report.total.net,100000);
      assert.equal(report.total.net, report.total.collected - report.total.refunded);
      await expect(page.locator("tbody tr").filter({hasText:"Возвращено"})).toHaveCount(2);
      await expect(page.getByText(/Запрошен возврат на сумму/)).toHaveCount(0);
      assert.equal((report.csv.match(/Возвращено/g)||[]).length,2);
      assert.doesNotMatch(report.csv,/Запрошен возврат/);
      assert.doesNotMatch(report.csv,/Саша|Женя|player|guest/);
      await capture(page,"play-finance-" + page.viewportSize().width);
    }
    assert.deepEqual(errors,[]);
    console.log("Open Play: manual offer, deadline, two decisions, pending and settled refunds, calendar, finance, CSV and axe OK");
  } finally { await desktop.close(); await mobile.close(); }
})().catch(err=>{console.error(err);process.exitCode=1;});
