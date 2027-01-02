import assert from "node:assert/strict";
import { existsSync, writeFileSync } from "node:fs";
import { join } from "node:path";
import { setTimeout as pause } from "node:timers/promises";
import { exercise, focused, loseReply, press } from "./club.mjs";

await exercise(async ({ origin, openPage, signInOn, markers, step, admin, peer, run, partition }) => {
  const page=await openPage(390);
  const path=origin+"/club/tariffs/data";
  const main=page.locator("main#rates");
  const status=main.locator(":scope > div[role=status]");
  const visit=code=>signInOn(page,code,"Тарифы кортов","/club/tariffs","main#rates [data-rates-ready]");
  const pending=()=>page.evaluate(k=>JSON.parse(sessionStorage.getItem(k)),"migo.tariffs.pending.admin."+partition);
  const commands=[];
  page.on("request",r=>{
    if (r.url()===path && r.method()==="POST" && r.postDataJSON().action!=="read") commands.push(r.postDataJSON());
  });
  await visit(admin);
  step("commit one administrator reprice, drop the HTTP reply");
  const verify=await loseReply(page,path,"reprice",result=>result.saved===4 && result.revision===4 &&
    result.tariffPartition===partition && result.rules[0].band.price===187654);
  await press(main,"Изменить цену");
  const form=main.getByRole("form",{name:"Изменить цену"});
  await form.locator("[name=amount]").fill("1876,54");
  await press(form,"Сохранить цену");
  await focused(status.filter({hasText:"Ответ не получен"}));
  verify();
  assert.equal(commands.length,1);
  const {key,revision,action}=commands[0];
  const ref={key,revision,action};
  assert.ok(key && revision===3 && action==="reprice" && commands[0].run===run);
  assert.deepEqual(await pending(),ref);
  writeFileSync(join(markers,"commands.json"),JSON.stringify(ref),{flag:"wx"});
  writeFileSync(join(markers,"submitted"),"",{flag:"wx"});
  step("wait for owner decisions and stand restart");
  const deadline=Date.now()+90000;
  while (!existsSync(join(markers,"ready"))) {
    if (existsSync(join(markers,"stop")) || Date.now()>deadline) throw new Error("Restart unavailable");
    await pause(100);
  }
  await visit(peer);
  step("peer must not consume the editor reference");
  assert.deepEqual(await pending(),ref);
  assert.equal(commands.length,1);
  assert.equal(await status.innerText(),"");
  await page.goto(origin+"/club/staff");
  await press(page,"Выйти");
  await page.getByLabel("Личный код").waitFor();
  await visit(admin);
  step("read a receipt older than the newest history page");
  await focused(status.filter({hasText:/сохранено в версии 4.*Текущая версия.*18/}));
  assert.equal(await pending(),null);
  assert.equal(commands.length,2);
  assert.ok(commands[1].run && commands[1].run!==run);
  assert.deepEqual(commands[1],{actor:"admin",action:"lookup",run:commands[1].run,key,revision,lookup:action});
  await page.reload();
  await main.locator("[data-rates-ready]").waitFor();
  assert.equal(commands.length,2);
  assert.equal(await status.innerText(),"");
  verify();
  console.log("D2 tariff recovery in Chrome: one publication, peer isolated, old version 4 confirmed at 18.");
});
