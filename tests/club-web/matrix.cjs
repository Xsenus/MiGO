// Start a new disposable LocalClub for this destructive synthetic check. No real services.
const assert = require("node:assert/strict");
const { randomUUID } = require("node:crypto");
const port = process.env.CLUB_TEST_PORT || "3137";
assert.match(port, /^[1-9]\d{0,4}$/);
const base = "http://127.0.0.1:" + port;

async function call(path, body, cookie = "", expected = [200]) {
  const response = await fetch(base + "/club/" + path, {
    method: "POST", headers: { Origin: base, "Content-Type": "application/json", Cookie: cookie },
    signal: AbortSignal.timeout(6000), redirect: "error", body: JSON.stringify(body),
  });
  const reply = await response.json();
  assert(expected.includes(response.status), path + " " + response.status + " " + reply.error);
  assert(!response.headers.has("x-club-session") && !(reply.token || reply.session));
  if (response.status === 403) assert.deepEqual(reply, {error: "denied"});
  return { reply, cookie: response.headers.get("set-cookie")?.split(";")[0] ?? "", status: response.status };
}

const options = (body, cookie, statuses) => call("settings/data", body, cookie, statuses);
const read = async () => (await options({actor: "owner", action: "read"})).reply;

function* configurations() {
  for (const mask of [1, 2, 3]) {
    for (const requireCode of [true, false]) {
      for (let pay = 0; pay < 8; pay++) {
        const choices = {email: !!(mask & 1), sms: !!(mask & 2), requireCode,
          localPay: !!(pay & 1), yooKassa: !!(pay & 2), tBank: !!(pay & 4)};
        const routes = ["local", "yookassa", "tbank"].filter((p, i) => pay & (1 << i));
        yield {choices, routes, accessChanged: pay === 0};
      }
    }
  }
}

async function check() {
  const initial = await read();
  const { run } = initial;
  let revision = initial.revision;
  assert.equal(revision, 1, "Use a fresh disposable club");
  const admin = (await call("gateway", {actor: "admin"})).reply;
  assert.equal(admin.calendar.bookings.length, 0, "Use an empty fixture");
  for (const path of ["play/data", "wait/data"]) {
    assert.equal((await call(path, {actor: "admin"})).reply.board.length, 0, "Use an empty fixture");
  }
  let trials = 0, issued = 0, payments = 0, denials = 0, old = "";
  const save = choices => ({run, actor: "owner", action: "save", revision, choices, key: randomUUID()});
  const actor = "player";
  const routesByBooking = new Map();
  const labels = {local: "Симулятор клуба", yookassa: "ЮKassa", tbank: "Т-Банк"};

  for (const {choices, routes, accessChanged} of configurations()) {
    const change = save(choices);
    const {reply: changed} = await options(change);
    assert.equal(changed.revision, ++revision);
    assert.deepEqual(changed.choices, choices);
    assert.deepEqual((await options(change)).reply, changed);
    if (choices.requireCode) {
      await call("gateway", {actor}, "", [403]);
      denials++;
      if (old) {
        await call("gateway", {actor}, old, accessChanged ? [403] : [200]);
        if (accessChanged) denials++;
      }
    }
    for (const method of ["email", "sms"]) {
      const challenge = await options({actor, action: "start", run, revision, method}, "", [choices[method] ? 200 : 403]);
      if (!choices[method]) { denials++; continue; }
      const attempt = {actor, action: "verify", run, challenge: challenge.reply.challenge, code: challenge.reply.inbox};
      const pair = await Promise.all([0, 1].map(() => options(attempt, "", [200, 409])));
      assert.deepEqual(pair.map(p => p.status).sort(), [200, 409]);
      old = pair.find(x => x.status === 200).cookie;
      assert(old.startsWith("migo-club-" + port + "="));
      issued++;
    }
    if (choices.requireCode) {
      await call("gateway", {actor: "guest"}, old, [403]);
      denials++;
    }
    const {reply: {calendar}} = await call("gateway", {actor}, old);
    assert.deepEqual(calendar.providers, routes);
    assert.deepEqual((await call("play/data", {actor}, old)).reply.providers, routes);
    const slot = calendar.slots.find(s => s.available && s.date >= calendar.days[2]);
    assert(slot);
    const {date, start, court, price} = slot;
    const book = {key: randomUUID(), action: "book", date, start, court, price, coach: false};
    const ticket = (await call("gateway", {actor, run, command: book}, old)).reply.result;
    assert(!routesByBooking.has(ticket.number));
    routesByBooking.set(ticket.number, null);
    const quoted = {action: "pay", id: ticket.id, version: ticket.version};
    for (const provider of ["local", "yookassa", "tbank"].filter(x => !routes.includes(x))) {
      const command = {...quoted, key: randomUUID(), provider};
      const disabled = await call("gateway", {actor, run, command}, old, [409]);
      assert.equal(disabled.reply.error, "stale");
      denials++;
    }
    if (routes.length) {
      const provider = routes[trials % routes.length];
      const command = {...quoted, provider, key: randomUUID()};
      const twins = await Promise.all([0, 1].map(() => call("gateway", {actor, run, command}, old)));
      assert.deepEqual(twins[0].reply.result, twins[1].reply.result);
      assert.equal(twins[0].reply.calendar.bookings.find(b => b.id === ticket.id).provider, provider);
      routesByBooking.set(ticket.number, provider);
      payments++;
    }
    trials++;
  }

  const simultaneous = await Promise.all([initial.choices, {...initial.choices, email: false}]
    .map(x => options(save(x), "", [200, 409])));
  assert.deepEqual(simultaneous.map(x => x.status).sort(), [200, 409]);
  assert.equal((await read()).revision, ++revision);
  await options(save(initial.choices));
  const {reply: finance} = await call("reports/data", {actor: "finance"});
  assert.equal(finance.total.discrepancies, 0);
  assert.equal(finance.rows.filter(r => r.payment === "paid").length, payments);
  assert.equal(finance.rows.length, trials);
  const csv = finance.csv.split(/\r?\n/).filter(line => line.startsWith("MG-"));
  assert.equal(csv.length, trials);
  for (const [number, provider] of routesByBooking) {
    const rows = finance.rows.filter(row => row.number === number);
    assert.equal(rows.length, 1);
    assert.equal(rows[0].provider, provider);
    assert.equal(rows[0].payment, provider ? "paid" : "unpaid");
    const lines = csv.filter(line => line.startsWith(number + ";"));
    assert.equal(lines.length, 1);
    assert.equal(lines[0].split(";").at(-1), provider ? labels[provider] : "");
  }
  assert.deepEqual({trials, issued, payments, denials}, {trials: 48, issued: 64, payments: 42, denials: 154});
  console.log("48 configurations, 64 racing codes, 42 payment replays, 154 denials and owner collision OK");
}

check().catch(error => { console.error(error.message.slice(0, 130)); process.exitCode = 1; });
