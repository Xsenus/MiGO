// The first write is accepted but its reply is lost. A colleague then stops the second rate.
// The receipt stays at 11, while the sheet and history returned with it are at 12.
import assert from "node:assert/strict";
import { comparisons } from "./tariff-prices.mjs";

export const requiredStates=["unknown","late","history","closed"];
const sessions=new WeakMap();
const actor="owner";
const run="20000000-0000-0000-0000-000000000001";
const at="2044-02-01T10:00:00+07:00";
const author="Александра Константинова-Разумовская";
const base={actor,run,revision:10,tariffPartition:"a0000000-0000-0000-0000-000000000001",canEdit:true,today:"2044-02-01",last:"2045-01-31",
  policy:{sameDay:false,adminEdit:false},defaults:{day:120000,evening:180000,coach:80000},rules:[],history:[]};

export async function prepare(page) {
  const writes=[];
  sessions.set(page,writes);
  await page.route("**/club/staff/data",route=>route.fulfill({json:{actor,name:author,view:"a".repeat(32)}}));
  await page.route("**/club/tariffs/data",async route=>{
    const incoming=route.request().postDataJSON();
    if (incoming.action==="read") return route.fulfill({json:base});
    if (incoming.action==="preview") return route.fulfill({
      json:{run,actor,revision:base.revision,today:base.today,conflict:null,prices:comparisons(incoming)}
    });
    writes.push(incoming);
    if (writes.length===1) return route.fulfill({status:503,json:{error:"unavailable"}});
    const added=writes[0].bands.map((band,i)=>({band,id:"10000000-0000-0000-0000-00000000000"+i}));
    return route.fulfill({json:{...base,revision:12,saved:11,rules:[added[0]],history:[
      {action:"stop",actor,at,revision:12,author:"Второй владелец",...added[1]},
      {action:"add",actor,at,revision:11,author,added,...added[0]}
    ]}});
  });
}

export async function inspectStates(page,capture) {
  assert.equal(page.url(),new URL("/club/tariffs",page.url()).href);
  const main=page.locator("main#rates");
  const current=main.getByRole("region",{name:"Особые тарифы"});
  const writes=sessions.get(page);
  const press=name=>main.getByRole("button",{name,exact:true}).press("Enter");
  const focused=async locator=>{
    await locator.waitFor();
    await page.waitForFunction(node=>document.activeElement===node,await locator.elementHandle());
  };
  await main.locator("[name=court]").selectOption("1");
  await main.locator("[name=start]").selectOption("17");
  await main.locator("[name=end]").selectOption("19");
  await main.locator("[name=amount]").fill("1750,25");
  await main.locator("[name=coach]").fill("0");
  await press("Добавить интервал");
  await focused(main.locator("[name=start]").nth(1));
  await main.locator("[name=amount]").nth(1).fill("2150");
  await main.locator("[name=coach]").nth(1).fill("625");
  await press("Проверить тарифы");
  await focused(main.getByRole("heading",{name:"Проверьте интервалы"}));
  await press("Сохранить тарифы");
  const state=main.getByRole("status");
  await focused(state.filter({hasText:"Ответ не получен"}));
  assert.doesNotMatch(await state.innerText(),/добавлены|подтверждено/i);
  assert.doesNotMatch(await main.innerText(),/Изменения ещё не сохранены/);
  await capture("unknown");
  await press("Повторить");
  await focused(state.filter({hasText:/верси.*11/i}));
  assert.equal(writes.length,2);
  assert.deepEqual(writes[1],writes[0]);
  assert.deepEqual(writes[0].bands.map(b=>[b.start,b.end,b.price,b.coach]),[[17,19,175025,0],[19,21,215000,62500]]);
  assert.doesNotMatch(await state.innerText(),/Тарифы добавлены/);
  assert.match(await state.innerText(),/прежнее сохранение.*11.*Текущая версия.*12.*Повтор ничего не изменил/);
  async function unchanged() {
    await main.getByText(/Время клуба · Версия 12$/).waitFor();
    assert.equal(await current.getByRole("listitem").count(),1);
    assert.match(await current.innerText(),/17:00–19:00/);
    assert.doesNotMatch(await current.innerText(),/19:00–21:00/);
    assert.equal(writes.length,2);
  }
  await unchanged();
  await capture("late");
  await main.getByText("История изменений",{exact:true}).press("Enter");
  const entries=main.locator("details ol > li");
  assert.equal(await entries.count(),2);
  assert.match(await entries.first().innerText(),/Завершён тариф[\s\S]*19:00–21:00/);
  const earlier=entries.last();
  const toggle=earlier.locator("summary");
  assert.match(await toggle.innerText(),/Версия 11 · 2 интервала/);
  assert.doesNotMatch(await earlier.innerText(),/19:00–21:00/);
  await toggle.press("Enter");
  await focused(toggle);
  const text=await earlier.innerText();
  assert.match(text,/17:00–19:00[\s\S]*1\s?750,25[\s\S]*19:00–21:00[\s\S]*2\s?150/);
  assert.equal(text.match(/Корт 1 ·/g).length,2);
  await unchanged();
  await capture("history");
  await toggle.press("Space");
  await focused(toggle);
  assert.doesNotMatch(await earlier.innerText(),/19:00–21:00/);
  await unchanged();
  await capture("closed");
}
