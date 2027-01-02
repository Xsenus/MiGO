// Dedicated fresh LocalClub with the default synthetic staff. The last case changes its tariffs.
const { chromium, webkit, expect } = require('@playwright/test');
const { readFileSync } = require('node:fs');
const assert = require('node:assert/strict');
const { AxeBuilder } = require('@axe-core/playwright');
const path = require('node:path');
const port = process.env.CLUB_TEST_PORT || '3137';
assert.match(port,/^[1-9]\d{0,4}$/);
const base = 'http://127.0.0.1:' + port + '/club';
const source = readFileSync(process.env.CLUB_TEST_CODES,'utf8').replaceAll('\r\n','\n');
assert(source.startsWith('MiGO · ' + base + '/staff\n'));
const codes = source.match(/^[a-f0-9]{24}$/gm);
assert.equal(codes?.length,8);
const login = async (p, num) => {
  await p.goto(base+'/staff');
  const input=p.getByLabel('Личный код');
  await input.fill(codes[num]);
  await input.press('Enter');
  await p.getByRole('button',{name:'Выйти'}).waitFor();
};
const button = (p,name) => p.getByRole('button',{name,exact:true});
async function devices(engine) {
  const b=await engine.launch(engine===chromium ? {channel:'chrome'}:{});
  try {
    const pages = await Promise.all([0,2,2,3].map(async id=>{
      const context=await b.newContext({locale:'ru-RU',viewport:{width:1070,height:840}});
      context.setDefaultTimeout(7500);
      const page=await context.newPage();
      await login(page,id);
      return page;
    }));
    const [owner,one,two,peer]=pages;
    const stale=await one.context().newPage();
    await stale.goto(base+'/tariffs');
    await stale.locator('[data-rates-ready]').waitFor();
    await button(one,'Выйти').click();
    await one.getByLabel("Личный код").waitFor();
    await stale.getByLabel("Личный код").waitFor();
    await two.goto(base+'/tariffs');
    await two.locator('[data-rates-ready]').waitFor();
    await login(one,2);
    await stale.getByRole('button',{name:"Выйти"}).waitFor();
    await button(owner,'Приостановить доступ · Ирина Миронова').click();
    await button(owner,'Завершить сеансы').click();
    await expect(owner.getByRole('status')).toContainText('Все сеансы завершены');
    await Promise.all([one,two,stale,peer].map(p=>p.goto(base+'/tariffs')));
    await Promise.all([one,two,stale].map(p=>p.getByLabel('Личный код').waitFor()));
    await peer.locator('[data-rates-ready]').waitFor();
    await button(owner,'Восстановить доступ · Ирина Миронова').click();
    await button(owner,'Вернуть доступ').click();
    await expect(owner.getByRole('status')).toContainText('Нужно войти заново');
    await two.reload();
    await two.getByLabel('Личный код').waitFor();
    await login(one,2);
    await one.goto(base+'/people?role=owner');
    await one.getByRole('link',{name:/Ирина Миронова.*Администратор/}).waitFor();
    assert.equal(await one.locator('select[name="role"]').count(),0);
    await owner.goto(base+'/people?role=admin');
    await owner.getByRole('link',{name:/Анна Белова.*Владелец/}).waitFor();
    assert.equal(await owner.locator('select[name="role"]').count(),0);
    const player=await b.newPage();
    await player.goto(base);
    await player.locator('[data-club-calendar]').waitFor();
    assert.equal(await player.locator('select[name=role] option').count(),2);
    assert.equal(await player.locator('select[name=role] option[value=admin]').count(),0);
    await player.goto(base+'/settings');
    await player.getByLabel("Личный код").waitFor();
    console.log(engine.name(),'OK: five contexts, six tabs, sign-out distribution, invalidation of two devices, unaffected peer, fresh login, ignored role query and player controls.');
  } finally {await b.close()}
}

async function history() {
  const b=await chromium.launch({channel:'chrome'});
  try {
    const [owner,one,two,observer]=await Promise.all([0,2,3,1].map(async id=>{
      const context=await b.newContext({locale:'ru-RU',viewport:{width:id===1?320:1280,height:840}});
      context.setDefaultTimeout(7500);
      const page=await context.newPage();
      await login(page,id);
      await page.goto(base+"/tariffs");
      await page.locator('[data-rates-ready]').waitFor();
      return page;
    }));
    const save=button(owner,"Сохранить настройки");
    await owner.locator("[name=admin]").check();
    await save.press("Enter");
    await expect(owner.getByRole("status")).toContainText("Настройки сохранены");
    for (const [admin,court] of [[one,"1"], [two,"2"]]) {
      await button(admin,"Обновить").click();
      await admin.locator("[name=court]").selectOption(court);
      await admin.locator("[name=start]").selectOption("16");
      await admin.locator("[name=end]").selectOption("18");
      await admin.locator("[name=amount]").fill("1575,50");
      await admin.locator("[name=coach]").fill("625");
      await button(admin,"Добавить тариф").press("Enter");
      await expect(admin.getByRole("status")).toContainText("Тариф добавлен");
    }
    await button(observer,"Обновить").click();
    await observer.getByText("История изменений",{exact:true}).click();
    const history=observer.locator("details[open] ol li");
    await expect(history).toHaveCount(3);
    await expect(history.nth(0)).toContainText("Александр Александров-Рождественский");
    await expect(history.nth(1)).toContainText("Ирина Миронова");
    await expect(history.nth(2)).toContainText("Анна Белова");
    const {violations}=await new AxeBuilder({page:observer}).analyze();
    assert.deepEqual(violations.map(i=>i.id),[]);
    assert(await observer.evaluate(()=>document.documentElement.scrollWidth<=innerWidth));
    if (process.env.CLUB_SCREENSHOTS)
      await observer.locator("details[open]").screenshot({path:path.join(process.env.CLUB_SCREENSHOTS,"staff-history-320.png")});
    console.log("OK: 2 owners + 2 admins, identical prices, separate authors in journal, 320px and axe.");
  } finally {await b.close()}
}
(async()=>{
  await devices(chromium);
  await devices(webkit);
  await history();
})().catch(error=>{console.error(error);process.exitCode=1;});
