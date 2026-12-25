// Two isolated synthetic staff fixtures, same role and display names, separate logins.
const { chromium, webkit, expect } = require("@playwright/test");
const { readFileSync } = require("node:fs");
const assert = require("node:assert/strict");
const sites = ["CLUB_TEST", "CLUB_SECOND"].map(prefix => {
  const port = process.env[prefix+"_PORT"];
  assert.match(port,/^[1-9]\d{0,4}$/);
  const base = "http://127.0.0.1:" + port + "/club/staff";
  const source = readFileSync(process.env[prefix+"_CODES"],"utf8").replaceAll("\r\n","\n");
  assert(source.startsWith("MiGO · " + base + "\n"));
  const codes = source.match(/^[a-f0-9]{24}$/gm);
  assert.equal(codes?.length,8);
  return {base,code:codes[6]};
});
assert.notEqual(sites[0].base,sites[1].base);

async function scenario(engine) {
  const browser = await engine.launch(engine === chromium ? {channel:"chrome"} : {});
  try {
    const context = await browser.newContext();
    context.setDefaultTimeout(7500);
    const tabs = [];
    const exports = [];
    for (const {base,code} of sites) {
      const page = await context.newPage();
      page.on("download", () => exports.push(page));
      await page.goto(base);
      await page.getByLabel("Личный код").fill(code);
      await page.getByRole("button",{name:"Войти",exact:true}).click();
      await page.getByRole("link",{name:"Сверка платежей"}).click();
      const save = page.getByRole("button",{name:"Скачать CSV"});
      await expect(save).toBeEnabled();
      const view = await page.locator("[data-staff-view]").getAttribute("data-staff-view");
      assert(view);
      tabs.push({page,save,view});
    }
    assert(tabs[0].view !== tabs[1].view);
    for (const [tab,other] of [[tabs[0],tabs[1]],[tabs[1],tabs[0]]]) {
      const {page,save} = tab;
      await page.route("**/reports/data", route => route.continue({
        headers:{...route.request().headers(),"x-club-view":other.view}
      }),{times:1});
      const result = page.waitForResponse(r => r.url().endsWith("/reports/data"));
      await save.click();
      assert.equal((await result).status(),403);
      await expect(page.getByRole("status")).toContainText("Доступ к отчёту закрыт");
      await expect(page.locator("[data-club-report]")).toHaveCount(0);
      assert(!exports.includes(page));
      await page.getByRole("button",{name:"Повторить"}).click();
      await expect(save).toBeEnabled();
      const download = page.waitForEvent("download");
      await save.click();
      await download;
      assert.equal(exports.filter(origin => origin === page).length,1);
    }
    assert.equal(exports.length,2);
    console.log("CSV: reciprocal cross-site view rejected, original tab retried OK",engine.name());
  } finally { await browser.close(); }
}

(async()=>{
  await scenario(chromium);
  await scenario(webkit);
})().catch(error=>{console.error(error.message.slice(0,320));process.exitCode=1;});
