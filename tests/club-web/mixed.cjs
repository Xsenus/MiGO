// Isolated run, default options. Two providers on one cancelled game, one refund per charge.
const { chromium, expect } = require("@playwright/test");
const assert = require("node:assert/strict");
const port = process.env.CLUB_TEST_PORT || "3137";
assert.match(port, /^[1-9]\d{0,4}$/);
const base = "http://127.0.0.1:" + port + "/club";
const { randomUUID } = require("node:crypto");

(async () => {
  const browser = await chromium.launch({ channel: "chrome" });
  try {
    const context = await browser.newContext({locale: "ru-RU", viewport: {width: 390, height: 860}});
    const post = async (path, data) => {
      const reply = await context.request.post(base + path, {headers: {Origin: new URL(base).origin}, data});
      assert.equal(reply.status(), 200, path + " " + (data.command?.action || data.action || data.actor));
      return reply.json();
    };
    let {run, revision, choices} = await post("/settings/data", {actor: "owner", action: "read"});
    const save = async next => {
      const saved = await post("/settings/data", {run, revision, choices: next,
        actor: "owner", action: "save", key: randomUUID()});
      assert.equal(saved.revision, ++revision);
    };
    const date = (await post("/gateway", {actor:"admin"})).calendar.days[3];
    await save({...choices, localPay:false, tBank:true, yooKassa:true});
    const play = command => post("/play/data", {run, actor:"admin", command});
    const terms = {minimum:3, capacity:4, cutoffMinutes:60, fee:86500,
      seats: {order:"fifo", minutes:15, rejoin:true}};
    const create = await play({key:randomUUID(), action:"create", date, start:"19:00", court:3,
      coach:true, terms, shortWindow:true});
    const id = create.changed;
    const match = result => result.board.find(g => g.id === id);
    const page = await context.newPage();
    await page.goto(base + "/play");
    const game = page.getByRole("article").filter({hasText:"Корт 3"});
    for (const [actor, provider] of [["player","tbank"],["guest","yookassa"]]) {
      if (actor === "guest") await page.locator("select[name=role]").selectOption("guest");
      await game.getByRole("combobox").selectOption(provider);
      await game.getByRole("button", {name:/Записаться за/}).click();
      await expect(game).toContainText("Вы в игре");
    }
    const joined = match(await play());
    assert.equal(joined.count, 2);
    await save({...choices, localPay:false, tBank:false, yooKassa:false});
    const left = Date.parse(joined.deadline) - Date.now();
    assert(left > 0 && left <= 61000);
    await new Promise(resolve => setTimeout(resolve, left + 150));
    const decision = match(await play());
    assert.equal(decision.phase, "decision");
    const cancel = {key:randomUUID(), action:"cancel", id, revision:decision.revision};
    for (let i=0; i<2; ++i) assert.equal(match(await play(cancel)).refunds, 173000);
    const cal = (await post("/gateway", {actor:"admin"})).calendar;
    assert(cal.slots.some(s => s.date === date && s.start === "19:00" && s.court === 3 && s.withCoach));
    const report = () => post("/reports/data", {actor:"finance",date});
    await expect.poll(async () => (await report()).total.refunded,
      {timeout:30000, intervals:[600,1000]}).toBe(173000);
    const result = await report();
    const seats = result.rows.filter(r => r.seat);
    assert.deepEqual(seats.map(r => r.provider).sort(), ["tbank","yookassa"]);
    assert(seats.every(r => r.matched && r.payment === "refunded" && r.price === 86500));
    assert(result.csv.includes("ЮKassa") && result.csv.includes("Т-Банк"));
    assert.equal(result.total.net, 0);
    await save(choices);
    console.log("Mixed providers: two seats, decision, cancellation replay, free resources, two original refund routes OK");
  } finally { await browser.close(); }
})().catch(error => { console.error(error); process.exitCode = 1; });
