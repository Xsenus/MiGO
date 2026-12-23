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
    const report = () => post("/reports/data", {actor:"finance",date});
    const page = await context.newPage();
    await page.goto(base + "/play");
    const game = page.getByRole("article").filter({hasText:"Корт 3"});
    const expected = new Map();
    const participants = [["player", "tbank", "Т-Банк"], ["guest", "yookassa", "ЮKassa"]];
    for (const [actor, provider, label] of participants) {
      if (actor === "guest") await page.locator("select[name=role]").selectOption("guest");
      await game.getByRole("combobox").selectOption(provider);
      await game.getByRole("button", {name:/Записаться за/}).click();
      await expect(game).toContainText("Вы в игре");
      const seats = (await report()).rows.filter(row => row.seat);
      const fresh = seats.filter(row => !expected.has(row.number));
      assert.equal(fresh.length, 1);
      const row = fresh[0];
      assert.match(row.number, /^OP-\d+-[12]$/);
      assert.equal(row.number.split("-").at(-1), String(expected.size + 1));
      assert.equal(row.provider, provider);
      assert.equal(row.payment, "paid");
      expected.set(row.number, {provider, label});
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
    const profiles = async command => post("/people/data", {run, actor:"admin", ...command});
    const getCard = (data, actor) => data.cards.find(card => card.subject === actor);
    const archives = [];
    for (const [actor] of participants) {
      const current = getCard(await profiles({action:"read"}), actor);
      const archive = {action:"archive", key:randomUUID(), reason:"request", revision:current.revision, subject:actor};
      const card = getCard(await profiles(archive), actor);
      assert(card.archived && card.visits.some(v => v.game && v.status === "cancelled"));
      archives.push(archive);
    }
    await expect.poll(async () => (await report()).total.refunded,
      {timeout:30000, intervals:[600,1000]}).toBe(173000);
    const result = await report();
    function verifyRefunds({rows, total, csv}) {
      const seats = rows.filter(r => r.seat);
      const lines = csv.split(/\r?\n/).filter(line => line.startsWith("OP-"));
      assert.equal(expected.size, 2);
      assert.equal(seats.length, expected.size);
      assert.equal(lines.length, expected.size);
      for (const [number, {provider, label}] of expected) {
        const matches = seats.filter(r => r.number === number);
        assert.equal(matches.length, 1);
        const row = matches[0];
        assert.equal(row.provider, provider, "Refund route for " + number);
        assert(row.matched && row.payment === "refunded" && row.price === terms.fee &&
          row.date === date && row.start === "19:00" && row.status === "cancelled");
        const line = [number,date,"19:00",terms.fee,"Место отменено","Возвращено","Совпадает","Не выпускался",label];
        assert.deepEqual(lines.filter(x => x.startsWith(number + ";")), [line.join(";")], "CSV route for " + number);
      }
      assert.equal(total.collected, 173000);
      assert.equal(total.refunded, 173000);
      assert.equal(total.net, 0);
      assert.equal(total.discrepancies, 0);
    }
    verifyRefunds(result);
    // Negative controls change only local copies. The totals and the set of labels stay identical.
    const swapped = structuredClone(result);
    const [a,b] = swapped.rows.filter(row => row.seat);
    [a.provider, b.provider] = [b.provider, a.provider];
    assert.throws(() => verifyRefunds(swapped), /Refund route for/);
    const csv = result.csv.replace(/Т-Банк|ЮKassa/g, name => name === "Т-Банк" ? "ЮKassa" : "Т-Банк");
    assert.throws(() => verifyRefunds({...result, csv}), /CSV route for/);
    for (const archive of archives) {
      const restore = {...archive, action:"restore", key:randomUUID(), reason:"restore", revision:archive.revision + 1};
      const active = getCard(await profiles(restore), archive.subject);
      assert(!active.archived);
      const replay = await profiles(archive);
      assert.equal(replay.result, "duplicate");
      assert.deepEqual(getCard(replay, archive.subject), active);
    }
    assert.equal(match(await play(cancel)).refunded, 173000);
    assert.deepEqual(await report(), result);
    await save(choices);
    console.log("Mixed providers: two seats, decision, cancellation replay, free resources, archive, original seat routes, swapped JSON and CSV controls OK");
  } finally { await browser.close(); }
})().catch(error => { console.error(error); process.exitCode = 1; });
