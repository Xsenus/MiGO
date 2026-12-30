// Exercise the real /club UI with local, read-only calendar responses.
const { expect } = require("@playwright/test");
const { AxeBuilder } = require("@axe-core/playwright");
const { launch, selectedBrowser } = require("./calendar-browser.cjs");
const fs = require("node:fs");
const path = require("node:path");

const days = ["2026-12-29","2026-12-30","2026-12-31","2027-01-01","2027-01-02","2027-01-03","2027-01-04"];
const kinds = ["refund_requested","court_offer","seat_offer","book","move","pay","cancel",
  "game_cancelled","hold","book","move","cancel"];
function messages() {
  return kinds.map((kind, i) => ({ kind, date:days[i % days.length], start:i % 2 ? "20:00" : "10:00",
    court:1+i%3, created:"2026-12-29T08:"+String(59-i)+":00+07:00",
    deliveries: i===0 ? [{channel:"telegram",outcome:"failed"},{channel:"max",outcome:"unknown"}]
      : i===1 ? [{channel:"max",outcome:"delivered"}] : [] }));
}
function snapshot(notices) {
  const slots = days.flatMap(date => ["10:00","20:00"].flatMap(start => [1,2,3].map(court => ({
    date,start,court,price:160000,coachedPrice:260000,elapsed:false,available:court!==2,withCoach:false,
  }))));
  return {run:"11111111-2222-4333-8444-555555555555",key:null,result:null,lookup:false,
    calendar:{days,zone:"Asia/Novosibirsk",slots,providers:["local"],coachName:"Алексей",bookings:[],notices}};
}


async function run(engine) {
  const port = Number(process.env.CLUB_TEST_PORT);
  if (!Number.isInteger(port) || port < 1 || port > 65535) throw new Error("Missing CLUB_TEST_PORT");
  const origin = "http://127.0.0.1:" + port, url = origin + "/club";
  const browser = await launch(engine);
  try {
    const context = await browser.newContext({locale:"ru-RU", serviceWorkers:"block"});
    const page = await context.newPage();
    const errors = [], reads = [];
    let next = messages();
    page.on("pageerror", e => errors.push(e.name));
    await page.route("**/*", route => {
      const request = route.request();
      if (request.url() === url + "/gateway" && request.method() === "POST") {
        reads.push(request.postDataJSON());
        return next === null ? route.fulfill({status:503, json:{}}) : route.fulfill({json:snapshot(next)});
      }
      if (request.url().startsWith(origin + "/") && request.method() === "GET") return route.continue();
      errors.push("unexpected request");
      return route.abort();
    });
    const main = page.locator("main#club"), inbox = main.locator("[data-club-inbox]");
    const toggle = inbox.locator("summary"), rows = inbox.locator("li");
    const warning = main.locator("[data-inbox-warning]");
    const channels = inbox.getByRole("link",{name:"Настроить каналы уведомлений"});
    const refresh = main.getByRole("button",{name:"Обновить",exact:true});
    const date = main.locator('input[name="date"]:checked');
    const slot = main.locator('input[name="slot"][value="10:00-1"]');
    const role = page.locator("select[name=role]");
    const selectionFits = () => role.evaluate(select => {
      const ctx = document.createElement("canvas").getContext("2d");
      const style = getComputedStyle(select);
      ctx.font = style.fontWeight+" "+style.fontSize+" "+style.fontFamily;
      return ctx.measureText(select.selectedOptions[0].text).width + parseFloat(style.paddingLeft) +
        parseFloat(style.paddingRight) + 16 <= select.clientWidth;
    });
    async function inspect(label, target, axe = true) {
      await target.evaluate(e => { e.scrollIntoView({block:"start"}); window.scrollBy(0,-16); });
      const output = process.env.MIGO_OUTPUT;
      if (output) {
        const out = path.join(output,engine + "-" + label);
        await page.screenshot({path:out + ".png"});
        fs.writeFileSync(out + ".aria.txt", await main.ariaSnapshot());
      }
      expect(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth)).toBe(true);
      const bounds = await rows.evaluateAll(items => items.map(row => {
        const box = row.getBoundingClientRect();
        const text = row.querySelector("div").getBoundingClientRect();
        const link = row.querySelector("a").getBoundingClientRect();
        return {
          overflow: Math.max(...[text,link].flatMap(b => [box.left-b.left, b.right-box.right, b.right-innerWidth])),
          overlap: Math.min(text.right-link.left, text.bottom-link.top),
        };
      }));
      // Firefox rounds independent DOMRect edges differently by < 0.001 CSS px.
      expect(Math.max(...bounds.map(b=>b.overflow)),label+" overflow").toBeLessThan(0.001);
      expect(Math.max(...bounds.map(b=>b.overlap)),label+" overlap").toBeLessThanOrEqual(0);
      if (axe) {
        const result = await new AxeBuilder({page}).analyze();
        console.log(label, "axe", result.violations.length, "incomplete", result.incomplete.map(x=>[x.id,...x.nodes.slice(0,3).map(n=>n.target.join(" "))]));
        expect(result.violations.map(v=>[v.id,v.nodes.map(n=>n.target)])).toEqual([]);
      }
    }

    await page.goto(url);
    await expect(inbox).toBeVisible({timeout:15000});
    await expect(page).toHaveURL(url);
    await expect(toggle).toHaveText("Уведомления клуба · 12");
    await page.evaluate(()=>document.fonts.ready);
    await toggle.press("Enter");
    await expect(rows).toHaveCount(12);
    await expect(rows.first()).toContainText("Запрошен полный возврат за место");
    await expect(rows.first()).toContainText("Имитация · Telegram · отказ → MAX · результат неизвестен");
    await expect(rows.last()).toContainText("Бронь отменена");
    expect(await rows.locator("time").evaluateAll(items=>items.map(t=>t.dateTime))).toEqual(next.map(n=>n.created));
    await expect(channels).toHaveAttribute("href","/club/channels?role=player");
    for (const [i,href] of [[0,"/club/play"],[1,"/club/wait"],[3,"#records"]]) {
      await expect(rows.nth(i).locator("a")).toHaveAttribute("href",href);
    }
    await page.keyboard.press("Tab");
    await expect(channels).toBeFocused();
    await page.keyboard.press("Shift+Tab");
    await expect(toggle).toBeFocused();
    await page.keyboard.press("Space");
    await expect(channels).toBeHidden();
    await page.keyboard.press("Tab");
    await expect(date).toBeFocused();
    await page.keyboard.press("Shift+Tab");
    await expect(toggle).toBeFocused();
    await page.keyboard.press("Enter");
    await expect(rows.last()).toBeVisible();
    for (const [width,zoom] of [[1440,100],[768,100],[390,100],[320,100],[320,200]]) {
      await page.setViewportSize({width,height:940});
      await page.emulateMedia({reducedMotion:width < 400 ? "reduce" : "no-preference"});
      await page.evaluate(x=>document.documentElement.style.fontSize=x+"%", zoom);
      await inspect(width+"-"+zoom,zoom===200 ? role : toggle, width===1440 || zoom===200);
      expect(await selectionFits()).toBe(true);
    }
    await page.evaluate(()=>document.documentElement.style.fontSize="100%");
    await slot.press("Space");
    await expect(slot).toBeChecked();
    const chosen = await date.inputValue();
    const last = next.at(-1);
    next = [...next.slice(0,-1),{...last,kind:"book",created:"2026-12-29T08:30:00+07:00"}];
    await toggle.focus();
    for (const link of await inbox.locator("a").all()) {
      await page.keyboard.press("Tab");
      await expect(link).toBeFocused();
    }
    await page.keyboard.press("Tab");
    await expect(date).toBeFocused();
    await page.keyboard.press("Tab");
    await expect(refresh).toBeFocused();
    await page.keyboard.press("Enter");
    await expect(rows.last()).toContainText("Бронь подтверждена");
    await expect(rows.last()).toBeVisible();
    await expect(rows.last().locator("time")).toHaveAttribute("datetime",next.at(-1).created);
    await expect(rows.locator('time[datetime="'+last.created+'"]')).toHaveCount(0);
    await expect(toggle).toHaveText("Уведомления клуба · 12");
    await expect(refresh).toBeFocused();
    expect(reads).toHaveLength(2);

    next = [next[0],{...next[2],created:undefined},{...next[1],deliveries:[{channel:"other",outcome:"delivered"}]}];
    await refresh.press("Enter");
    await expect(warning.getByRole("status")).toHaveText("Уведомления загрузились не полностью.");
    await expect(rows).toHaveCount(2);
    await expect(rows.last()).toContainText("Статус доставки недоступен");
    await expect(rows.last()).not.toContainText("MAX");
    await expect(slot).toBeChecked();
    await inspect("partial",warning);
    next = null;
    await warning.getByRole("button",{name:"Обновить уведомления"}).press("Enter");
    const error = main.getByRole("status").filter({hasText:"Не удалось обновить расписание"});
    await expect(error).toBeFocused();
    await expect(rows.first()).toBeVisible();
    await expect(rows).toHaveCount(2);
    await expect(warning.getByRole("button")).toHaveCount(0);
    await inspect("error",error);
    await page.keyboard.press("Tab");
    await expect(main.getByRole("button",{name:"Обновить расписание"})).toBeFocused();
    next = messages();
    await page.keyboard.press("Enter");
    await expect(rows).toHaveCount(12);
    await expect(rows.last()).toBeVisible();
    await expect(warning).toHaveCount(0);
    await expect(error).toHaveCount(0);
    await expect(date).toBeFocused();
    await expect(date).toHaveValue(chosen);
    await expect(slot).toBeChecked();
    next = [];
    await refresh.press("Enter");
    await expect(inbox).toHaveCount(0);
    await expect(slot).toBeChecked();
    await expect(refresh).toBeFocused();
    // A fully unusable inbox still offers a read, with no stale events or command.
    next = [null];
    await refresh.press("Enter");
    await expect(warning).toBeVisible();
    await expect(inbox).toHaveCount(0);
    next = messages();
    await warning.getByRole("button").press("Enter");
    await expect(warning).toHaveCount(0);
    await expect(date).toBeFocused();
    await expect(slot).toBeChecked();
    await toggle.press("Enter");
    await expect(rows.last()).toBeVisible();
    next = [messages()[3]];
    await role.selectOption("guest");
    await expect(toggle).toHaveText("Уведомления клуба · 1");
    await expect(rows.first()).toBeHidden();
    await toggle.press("Enter");
    await expect(rows).toHaveCount(1);
    await expect(channels).toHaveAttribute("href","/club/channels?role=guest");
    await expect(inbox).not.toContainText("Запрошен полный возврат за место");
    await page.evaluate(()=>document.documentElement.style.fontSize="200%");
    await inspect("guest",role,false);
    expect(await selectionFits()).toBe(true);
    expect(reads).toEqual([...Array(8).fill({actor:"player"}),{actor:"guest"}]);
    expect(errors).toEqual([]);
    console.log(engine, "calendar inbox passed, nine reads, no writes");
  } finally { await browser.close(); }
}

async function main() {
  const engine = selectedBrowser();
  for (const name of engine ? [engine] : ["chrome","webkit"]) await run(name);
}
main().catch(error => { console.error(error); process.exitCode = 1; });
