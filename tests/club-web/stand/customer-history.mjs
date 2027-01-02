// Only the isolated, synthetic fixture in scripts/check_decision_web.py.
import assert from "node:assert/strict";
import { exercise, focused, loseReply, press } from "./club.mjs";

await exercise(async ({ owner, admin, origin, signIn, step }) => {
  const people = code => signIn(code, code===admin ? 390 : 1440, "Люди клуба", "/club/people", "[data-people-ready]");
  const desk = await people(admin), supervisor = await people(owner);
  const card = desk.locator("article#profile");
  const references = async () => (await card.innerText()).match(/MG-\d+/g) ?? [];
  step("customer directory after restart");
  const first = await references();
  assert.equal(first.length,5);
  await press(card,"Более ранние записи");
  await focused(card.locator("#visits-title"));
  const last = await references();
  assert.equal(last.length,2);
  assert.equal(new Set([...first,...last]).size,7);
  assert.equal(await card.getByText("Отменена",{exact:true}).count(),2);
  step("customer archive history");
  await press(card,"Более ранние изменения");
  await focused(card.locator("#events-title"));
  await card.getByText("Версия 2",{exact:true}).waitFor();
  assert.deepEqual(await references(),last);
  await press(card,"Более новые записи");
  await focused(card.locator("#visits-title"));
  assert.deepEqual(await references(),first);
  step("owner restores customer in another session");
  const once = await loseReply(supervisor,origin+"/club/people/data","restore",data=>
    data.result==="applied" && data.cards.some(c=>c.subject==="player" && !c.archived && c.revision===9));
  await press(supervisor,"Восстановить профиль");
  await press(supervisor.getByRole("dialog"),"Восстановить");
  await focused(supervisor.locator("main#directory > [role=status]").filter({hasText:"Ответ потерян"}));
  step("recover owner restore after reload");
  await supervisor.reload();
  await focused(supervisor.locator("main#directory > [role=status]").filter({hasText:"Вы восстановили профиль. Версия 9."}));
  await supervisor.locator("article#profile").getByText(/Игрок · Версия 9/).waitFor();
  once();
  step("stale customer history");
  await press(card,"Более ранние записи");
  await focused(desk.locator("main#directory [role=status]").filter({hasText:"Карточка изменилась"}));
  assert.equal(await card.count(),0);
  await press(desk,"Загрузить заново");
  await card.getByText(/Игрок · Версия 9/).waitFor();
  assert.deepEqual(await references(),first);
});
