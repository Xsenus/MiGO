// Synthetic Playwright scenario for /club/tariffs. No LocalClub writes or real accounts.
import assert from "node:assert/strict";

export const requiredStates = ["waiting", "recovered", "large-text", "no-fee", "base-only"];
const sessions = new WeakMap();
const request = {action:"read",actor:"owner"};
const band = {court:2, start:16, end:18, from:"2044-02-01", through:"2044-02-04",
  days:[1,2,3,4,5,6,7], price:157550, coach:62500};

export async function prepare(page, failureStatus = 200) {
  const state = {reads:[], release:Promise.withResolvers(), refresh:Promise.withResolvers()};
  sessions.set(page,state);
  await page.route("**/club/staff/data",route=>route.fulfill({json:{
    actor:"owner",name:"Александра Константинова-Разумовская",view:"a".repeat(32)
  }}));
  await page.route("**/club/tariffs/data",async route=>{
    const incoming = route.request();
    state.reads.push([incoming.method(),incoming.postDataJSON()]);
    const revision = state.reads.length;
    // The audit uses an unusable response with HTTP 200. A standalone run also exercises HTTP 503.
    if (revision===1) return route.fulfill({status:failureStatus,json:{error:"unavailable"}});
    if (revision===2) await state.release.promise;
    if (revision===3) await state.refresh.promise;
    const plan = {run:"10000000-0000-0000-0000-000000000001",actor:"owner",revision,tariffPartition:"a0000000-0000-0000-0000-000000000001",canEdit:true,
      today:"2044-01-31",last:"2044-02-06",policy:{sameDay:false,adminEdit:false},
      defaults:{day:120000,evening:180000,coach:60000},history:[],
      rules:revision>=4 ? [] : [{id:"20000000-0000-0000-0000-000000000002",
        band:revision===3 ? {...band,coach:0} : band}]};
    await route.fulfill({json:plan});
  });
}

export async function inspectStates(page,capture) {
  const state = sessions.get(page);
  assert.equal(page.url(),new URL("/club/tariffs",page.url()).href);
  const main = page.locator("main#rates");
  await main.getByRole("heading",{name:"Тарифы кортов",exact:true}).waitFor();
  const status = main.getByRole("status");
  const button = name=>main.getByRole("button",{name,exact:true});
  const retry = button("Повторить");
  const refresh = button("Обновить");
  const rows = main.getByRole("region",{name:"Особые тарифы"}).getByRole("listitem");
  const reads = n=>assert.deepEqual(state.reads,Array(n).fill(["POST",request]));
  const focus = async (target,label)=>{
    // Let native keyboard scrolling finish. Do not scroll the target into view from the test.
    const result = await target.evaluate(async node=>{
      const end = performance.now()+1500;
      while (true) {
        const {y,bottom,width,height} = node.getBoundingClientRect();
        const focused = document.activeElement===node;
        const outline = getComputedStyle(node).outlineStyle;
        if (focused && outline!=="none" && width>0 && height>0 && y>=0 && bottom<=innerHeight)
          return "visible";
        if (performance.now()>=end) return JSON.stringify({focused,outline,y,bottom,innerHeight});
        await new Promise(resolve=>requestAnimationFrame(resolve));
      }
    });
    assert.equal(result,"visible",label+" "+result);
  };
  await retry.waitFor();
  assert.match(await status.innerText(),/^Не удалось загрузить тарифы\.\s*Повторить$/);
  await focus(status,"read error focus");
  assert.equal(await main.locator("[data-rates-ready]").count(),0);
  reads(1);
  await page.keyboard.press("Tab");
  await focus(retry,"retry button focus");
  try {
    await page.keyboard.press("Enter");
    await status.getByText("Загружаем тарифы…",{exact:true}).waitFor();
    await focus(status,"waiting for read");
    assert.ok(await refresh.isDisabled());
    assert.equal(await retry.count(),0);
    await page.keyboard.press("Enter");
    await capture("waiting");
    reads(2);
  } finally { state.release.resolve(); }

  await rows.waitFor();
  assert.equal(await rows.count(),1);
  const row = rows.first();
  await row.getByText("Корт 2 · 16:00–18:00",{exact:true}).waitFor();
  await row.getByText(/1\s?575,50?\s?₽\/ч$/).waitFor();
  await row.getByText(/^Тренер \+625\s?₽$/).waitFor();
  await row.getByText("Каждый день",{exact:true}).waitFor();
  const dates = await page.evaluate(({from,through})=>{
    const show = new Intl.DateTimeFormat("ru-RU",{day:"numeric",month:"short",year:"numeric",timeZone:"UTC"});
    return [from,through].map(d=>show.format(new Date(d))).join(" — ");
  },band);
  await row.getByText(dates,{exact:true}).waitFor();
  assert.equal(await retry.count(),0);
  assert.equal(await status.innerText(),"Тарифы загружены");
  reads(2);
  await capture("recovered");
  await focus(status,"focus after successful retry");
  const scale = await page.addStyleTag({content:"html {font-size:200% !important}"});
  await capture("large-text");
  const weekdays = main.locator("input[name=day] + span");
  assert.equal(await weekdays.count(),7);
  assert.deepEqual(await weekdays.evaluateAll(nodes=>nodes.filter(node=>{
    const text = document.createRange();
    text.selectNodeContents(node.lastChild);
    return text.getBoundingClientRect().height>parseFloat(getComputedStyle(node).lineHeight)+1;
  }).map(node=>node.textContent)),[],"weekday labels should fit on one line");
  assert.ok(await main.locator("dl dd").evaluateAll(nodes=>nodes.length===3 && nodes.every(node=>
    node.clientHeight<=parseFloat(getComputedStyle(node).lineHeight)+1)),"base amounts should fit on one line");
  await scale.evaluate(node=>node.remove());

  const add = button("Добавить тариф");
  try {
    await refresh.press("Enter");
    await status.getByText("Проверяем тарифы…",{exact:true}).waitFor();
    await focus(status,"waiting for refresh");
    const preview = button("Проверить тариф");
    await page.keyboard.press("Tab");
    await focus(preview,"preview before publication during refresh");
    assert.equal(await preview.getAttribute("aria-disabled"),"true");
    await page.keyboard.press("Enter");
    reads(3);
    await page.keyboard.press("Tab");
    await focus(add,"keyboard navigation during refresh");
    assert.equal(await add.getAttribute("aria-disabled"),"true");
  } finally { state.refresh.resolve(); }
  await rows.getByText(/^Тренер \+0\s?₽$/).waitFor();
  await capture("no-fee");
  await focus(add,"refresh must not take focus back");
  assert.equal(await add.getAttribute("aria-disabled"),"false");
  reads(3);
  await refresh.press("Enter");
  await main.getByText(/^Пока действуют только базовые цены/).waitFor();
  assert.equal(await status.innerText(),"Действуют только базовые цены");
  assert.equal(await rows.count(),0);
  await capture("base-only");
  await focus(status,"focus after empty result");
  reads(4);
}
