// Replaces a generated employee code. Only run against a fresh linked-roster.json with --channel-links.
const {chromium,webkit,expect}=require("@playwright/test");
const {AxeBuilder}=require("@axe-core/playwright");
const {readRequest}=require("./read-request.cjs");
const {readFileSync}=require("node:fs");
const path=require("node:path");
const assert=require("node:assert/strict");
assert(process.argv.includes("--disposable"),"Use a disposable club");
const port=process.env.CLUB_TEST_PORT;
assert.match(port,/^[1-9]\d{0,4}$/);
const base="http://127.0.0.1:"+port+"/club/staff";
const text=readFileSync(process.env.CLUB_TEST_CODES,"utf8").replaceAll("\r\n","\n");
assert(text.startsWith("MiGO · "+base+"\n"));
const codes=text.match(/^[a-f0-9]{24}$/gm);
assert.equal(codes?.length,9);
const button=(p,name)=>p.getByRole("button",{name,exact:true});
const endpoint=base+"/recovery";
const policy="Восстановление кода";
const action="Восстановить код";
const independent=process.argv.includes("--independent");

// Exercise a quick first action without letting locator.press refocus its target.
// A later effect must not steal Enter after a control becomes available.
async function focusWhenShown(page,name) {
  await page.evaluate(label=>{
    const observer=new MutationObserver(()=>{
      const trigger=Array.from(document.querySelectorAll("button")).find(b=>b.textContent===label && !b.disabled);
      if(!trigger) return;
      observer.disconnect();
      trigger.focus();
    });
    observer.observe(document.body,{childList:true,subtree:true,attributes:true});
  },name);
}

async function checkFocus(page,control) {
  await page.evaluate(()=>new Promise(resolve=>requestAnimationFrame(()=>requestAnimationFrame(resolve))));
  await expect(control).toBeFocused();
}

async function scenario(engine,width,provider,lost) {
  const browser=await engine.launch(engine===chromium?{channel:"chrome"}:{});
  const errors=[];
  try {
    async function signIn(index,role) {
      const ctx=await browser.newContext({locale:"ru-RU",viewport:{width,height:820},
        reducedMotion:width===320 ? "reduce" : "no-preference"});
      ctx.setDefaultTimeout(12000);
      const page=await ctx.newPage();
      page.on("pageerror",error=>errors.push(error.name));
      await page.goto(base);
      await page.locator("#staff-code").fill(codes[index]);
      if(index===0) await focusWhenShown(page,policy);
      await button(page,"Войти").click();
      if(role) {
        const assignment=page.locator("#login-assignment");
        await expect(assignment).toBeFocused();
        await assignment.selectOption(role);
        await button(page,"Войти").click();
      }
      await button(page,"Выйти").waitFor();
      return page;
    }
    const owner=await signIn(0);
    await checkFocus(owner,button(owner,policy));
    await owner.keyboard.press("Enter");
    await expect(owner.getByRole("dialog")).toContainText("Сейчас код выдаёт только владелец.");
    await owner.keyboard.press("Escape");
    await expect(button(owner,policy)).toBeFocused();
    const coach=await signIn(8,"coach");
    const finance=await signIn(8,"finance");
    const settings=owner.getByRole("dialog"),panel=coach.getByRole("dialog");
    let issued=0;
    coach.on("request",r=>{if(r.url()===endpoint && ["simulate","confirm"].includes(r.postDataJSON().action)) issued++;});
    async function audit(page,label) {
      const d=page.getByRole("dialog");
      await page.evaluate(()=>document.fonts.ready);
      assert(await d.evaluate(el=>el.scrollWidth<=el.clientWidth &&
        document.documentElement.scrollWidth<=innerWidth &&
        [...el.querySelectorAll("button,input")].every(b=>b.offsetHeight>=44) &&
        el.contains(document.activeElement)));
      if (process.env.CLUB_SCREENSHOTS)
        await page.screenshot({path:path.join(process.env.CLUB_SCREENSHOTS,"recovery-"+label+"-"+width+".png"),
          maskColor:"#505954",mask:[page.locator("input[type=password]:visible, [translate=no]:visible")]});
      const {violations}=await new AxeBuilder({page}).analyze();
      assert.deepEqual(violations.map(v=>v.id),[]);
    }
    await button(coach,"Мессенджеры").press("Enter");
    await button(panel,"Привязать "+provider).click();
    await button(panel,"Подтвердить "+provider).click();
    await button(panel,"Отключить "+provider).waitFor();
    await button(panel,"Закрыть").press("Enter");
    // Both dialogs have a Close button. Observe the actual transition before
    // sending Escape to the newly opened recovery dialog.
    await expect(panel).toHaveCount(0);
    await expect(button(coach,"Мессенджеры")).toBeFocused();
    await button(coach,action).press("Enter");
    await expect(panel.getByRole("heading",{name:policy})).toBeFocused();
    await expect(panel.getByText(/Владелец может выдать новый код/)).toBeVisible();
    await button(panel,"Закрыть").waitFor();
    await expect(button(panel,"Через "+provider)).toHaveCount(0);
    await coach.keyboard.press("Escape");
    await expect(panel).toHaveCount(0);
    await expect(button(coach,action)).toBeFocused();
    await owner.route(endpoint,r=>r.fulfill({status:503,body:""}),{times:1});
    await button(owner,policy).press("Enter");
    await expect(settings.getByRole("alert")).toContainText("Нет ответа от клуба");
    await expect(settings.getByRole("heading")).toBeFocused();
    await owner.keyboard.press("Tab");
    await expect(button(settings,"Закрыть")).toBeFocused();
    await owner.keyboard.press("Tab");
    await expect(button(settings,"Проверить правило")).toBeFocused();
    const retry=owner.waitForResponse(response=>response.url()===endpoint &&
      response.request().postDataJSON().action==="policy");
    await owner.keyboard.press("Enter");
    assert.equal((await retry).status(),200);
    const allow=button(settings,"Разрешить через мессенджер");
    await allow.waitFor();
    await expect(settings.getByRole("heading")).toBeFocused();
    await audit(owner,"default");
    await allow.press("Enter");
    const own=settings.locator("#recover-code");
    await expect(own).toBeFocused();
    await own.fill(codes[4]);
    await own.press("Enter");
    await settings.getByText(/Код не подошёл/).waitFor();
    await expect(own).toBeFocused();
    await expect(own).toBeEmpty();
    await audit(owner,"error");
    await own.fill(codes[0]);
    await button(settings,"Разрешить").press("Enter");
    await settings.getByText("Правило клуба сохранено.").waitFor();
    await button(settings,"Закрыть").press("Enter");
    await expect(button(owner,policy)).toBeFocused();
    async function preview(fast=false) {
      await expect(panel).toHaveCount(0);
      if(fast) await focusWhenShown(coach,"Через "+provider);
      await button(coach,action).press("Enter");
      if(!fast) await expect(panel.getByRole("heading",{name:policy})).toBeFocused();
      const channel=button(panel,"Через "+provider);
      if(fast) {
        await expect(channel).toBeVisible();
        await checkFocus(coach,channel);
        await coach.keyboard.press("Enter");
      } else await channel.press("Enter");
      await expect(panel.getByRole("heading",{name:"Заменить личный код?"})).toBeFocused();
      await expect(panel.locator("b")).toHaveText(["Тренер","Финансы"]);
      await expect(panel.getByText(/по Новосибирску/)).toBeVisible();
    }
    await preview(true);
    await audit(coach,"confirm");
    await coach.keyboard.press("Escape");
    await expect(panel).toHaveCount(0);
    await expect(button(coach,action)).toBeFocused();
    assert.equal(issued,0);
    // A long name and two roles push the actions below the fold on a short phone.
    // Tab must reveal Cancel without a scripted scroll or issuing a replacement.
    const viewport=coach.viewportSize();
    await coach.setViewportSize({width:320,height:568});
    const large=await coach.addStyleTag({content:"html{font-size:125%!important}"});
    await preview();
    await expect(coach.locator("html")).toHaveCSS("font-size","20px");
    await expect(panel.getByRole("heading")).toBeInViewport();
    await coach.keyboard.press("Tab");
    const cancel=button(panel,"Отмена");
    await expect(cancel).toBeFocused();
    await expect(cancel).toBeInViewport({ratio:1});
    await audit(coach,"cancel");
    await coach.keyboard.press("Enter");
    await expect(panel).toHaveCount(0);
    await expect(button(coach,action)).toBeFocused();
    assert.equal(issued,0);
    await large.evaluate(el=>el.remove());
    await coach.setViewportSize(viewport);
    const zoomReview=independent && width===320 &&
      await coach.addStyleTag({content:"html{font-size:125%!important}"});
    if(zoomReview) await coach.setViewportSize({width,height:568});
    const challenge=independent && coach.waitForResponse(response=>response.url()===endpoint &&
      response.request().postDataJSON().action==="preview");
    await preview();
    if(independent) {
      const review=await (await challenge).json();
      assert.equal(review.independent,true);
      const check=button(panel,"Проверить подтверждение");
      const replace=button(panel,"Заменить код");
      await expect(button(panel,"Подтвердить в "+provider)).toHaveCount(0);
      await expect(replace).toHaveCount(0);
      await coach.route(endpoint,r=>r.fulfill({status:503,body:""}),{times:1});
      await check.press("Enter");
      await expect(panel.getByRole("alert")).toBeFocused();
      await expect(panel.getByRole("alert")).toBeInViewport();
      await audit(coach,"check-failed");
      let attempts=0,release;
      const gate=new Promise(resolve=>{release=resolve;});
      const waitForRead=async route=>{
        attempts++;
        await gate;
        await route.continue();
      };
      await coach.route(endpoint,waitForRead);
      const status=panel.getByRole("status");
      try {
        await check.press("Enter");
        await expect(status).toContainText("Проверяем запрос");
        await expect(check).toBeDisabled();
        await coach.keyboard.press("Enter");
        await coach.keyboard.press("Escape");
        await expect(panel).toBeVisible();
      } finally { release(); }
      await expect(status).toContainText("Подтверждения пока нет");
      await coach.unroute(endpoint,waitForRead);
      assert.equal(attempts,1);
      await expect(status).toBeFocused();
      await expect(status).toBeInViewport();
      await expect(replace).toHaveCount(0);
      await audit(coach,"waiting");
      const request=await readRequest(coach,panel,provider,review.request,()=>audit(coach,"request"));
      // Anonymous pipes to the test client. No registration, launch data,
      // API key, account details or employee code travels through this pipe.
      const reply=require("node:readline").createInterface({input:process.stdin,terminal:false});
      try {
        const accepted=new Promise(resolve=>reply.once("line",resolve));
        process.stdout.write("REVIEW "+JSON.stringify({provider,request,expires:review.expires})+"\n");
        assert.equal(await accepted,"accepted");
      } finally { reply.close(); }
      await check.press("Enter");
      await expect(status).toContainText("Подтверждение получено");
      await expect(status).toBeFocused();
      await expect(status).toBeInViewport();
      await expect(check).toHaveCount(0);
      await expect(replace).toBeEnabled();
      await expect(panel.locator("textarea")).toHaveCount(0);
      await audit(coach,"approved");
      await coach.keyboard.press("Tab");
      await expect(button(panel,"Отмена")).toBeFocused();
      await coach.keyboard.press("Tab");
      await expect(replace).toBeFocused();
      await expect(replace).toBeInViewport();
      assert.equal(issued,0);
    }
    if(lost) await coach.route(endpoint,async route=>{
      const response=await route.fetch();
      assert.equal(response.status(),200);
      await route.fulfill({status:200,body:"{"});
    },{times:1});
    await button(panel,independent?"Заменить код":"Подтвердить в "+provider).press("Enter");
    await expect(panel.getByRole("heading",{name:lost?"Ответ не получен":"Личный код заменён"})).toBeFocused();
    await expect(coach.locator("[data-staff-view]")).toHaveCount(0);
    await expect(panel.locator("[translate=no]")).toHaveCount(0);
    await audit(coach,lost?"lost":"issued");
    if(zoomReview) {
      await zoomReview.evaluate(style=>style.remove());
      await coach.setViewportSize({width,height:820});
    }
    if(!lost) {
      await button(panel,"Показать код").press("Enter");
      const next=await panel.locator("[translate=no]").innerText();
      assert(/^[a-f0-9]{24}$/.test(next) && !codes.includes(next) && !coach.url().includes(next));
      codes[8]=next;
      await coach.keyboard.press("Escape");
      await button(panel,"Вернуться к выдаче").click();
      await expect(panel.locator("[translate=no]")).toHaveCount(0);
    }
    await button(panel,"Ко входу").press("Enter");
    if(!lost) await button(panel,"Закрыть и скрыть").click();
    await expect(coach.locator("#staff-code")).toBeFocused();
    await expect(coach.locator("#login-note")).toHaveAttribute("role",lost?"alert":"status");
    const helpSize=coach.viewportSize();
    const zoom=await coach.addStyleTag({content:"html{font-size:125%!important}"});
    await coach.setViewportSize({width:width===320 ? 320 : 768,height:helpSize.height});
    await coach.evaluate(()=>document.fonts.ready);
    // Compare the actual lines with the ball, including its SVG transform.
    assert(await coach.evaluate(()=>{
      const title=document.querySelector("main h1");
      const ball=title.parentElement.parentElement.querySelector('svg circle[fill="url(#rubber)"]');
      const matrix=ball.getScreenCTM();
      const radius=ball.r.baseVal.value*Math.hypot(matrix.a,matrix.b);
      const walker=document.createTreeWalker(title.parentElement,NodeFilter.SHOW_TEXT);
      const range=document.createRange();
      while(walker.nextNode()){
        range.selectNodeContents(walker.currentNode);
        for(const rect of range.getClientRects()){
          const dx=Math.max(rect.left-matrix.e,0,matrix.e-rect.right);
          const dy=Math.max(rect.top-matrix.f,0,matrix.f-rect.bottom);
          if(Math.hypot(dx,dy)<radius) return false;
        }
      }
      return true;
    }),"Staff login illustration overlaps text");
    const help=button(coach,"Потеряли код?");
    const hint=coach.locator("#staff-help");
    let requests=0;
    const count=r=>{if(r.method()==="POST" && r.url().startsWith(base) && r.postDataJSON().action!=="current") requests++;};
    coach.on("request",count);
    await expect(coach.locator("#staff-code-hint")).toContainText("После замены код из файла доступа больше не действует");
    await help.press("Enter");
    await expect(help).toHaveAttribute("aria-expanded","true");
    await expect(hint).toContainText("лично к владельцу");
    await expect(hint).toContainText("ранее подтверждённый");
    await expect(hint).toContainText("Для профиля владельца");
    await coach.keyboard.press("Tab");
    await expect(button(hint,"К вводу кода")).toBeFocused();
    assert(await coach.evaluate(()=>document.documentElement.scrollWidth<=innerWidth));
    if(process.env.CLUB_SCREENSHOTS)
      await coach.screenshot({path:path.join(process.env.CLUB_SCREENSHOTS,"login-help-"+width+".png"),
        fullPage:true,maskColor:"#505954",mask:[coach.locator("input")]});
    const {violations}=await new AxeBuilder({page:coach}).analyze();
    assert.deepEqual(violations.map(v=>v.id),[]);
    for (const key of ["Escape","Enter"]) {
      if(key==="Enter") {
        await help.press("Space");
        await coach.keyboard.press("Tab");
        await expect(button(hint,"К вводу кода")).toBeFocused();
      }
      await coach.keyboard.press(key);
      await expect(coach.locator("#staff-code")).toBeFocused();
      await expect(hint).toBeHidden();
    }
    coach.off("request",count);
    await zoom.evaluate(style=>style.remove());
    await coach.setViewportSize(helpSize);
    assert.equal(requests,0);
    assert.equal(issued,1);
    await finance.reload();
    await finance.locator("#staff-code").waitFor();
    if(lost) {
      // The response body was lost after commit. Never repeat the channel command.
      await coach.locator("#staff-code").fill(codes[8]);
      const [old]=await Promise.all([
        coach.waitForResponse(r=>r.url()===base+"/data" && r.request().postDataJSON().action==="login"),
        button(coach,"Войти").press("Enter"),
      ]);
      assert.equal(old.status(),403);
      await expect(coach.locator("#login-note")).toContainText("Код не подошёл");
      await expect(coach.locator("#staff-code")).toBeFocused();
      await owner.reload();
      const trainer=require("./linked-roster.json").people[0].name;
      const issue=button(owner,"Перевыпустить код · "+trainer+" · Тренер");
      let written=0;
      owner.on("request",r=>{if(r.url()===base+"/reissue" && r.postDataJSON().action==="issue") written++;});
      await issue.press("Enter");
      await expect(settings.locator("b")).toHaveText(["Тренер","Финансы"]);
      await settings.getByRole("checkbox").press("Space");
      await settings.locator("#reissue-code").fill(codes[0]);
      await button(settings,"Выдать новый код").press("Enter");
      await button(settings,"Показать код").press("Enter");
      const next=await settings.locator("[translate=no]").innerText();
      assert(/^[a-f0-9]{24}$/.test(next) && !codes.includes(next));
      codes[8]=next;
      await button(settings,"Закрыть").press("Enter");
      await button(settings,"Закрыть и скрыть").press("Enter");
      await expect(settings).toHaveCount(0);
      assert.equal(written,1);
      await coach.locator("#staff-code").fill(next);
      await button(coach,"Войти").press("Enter");
      await coach.locator("#login-assignment").selectOption("coach");
      await button(coach,"Войти").press("Enter");
      await coach.getByRole("link",{name:"Мои тренировки"}).click();
      await expect(coach.getByRole("region",{name:"Мои смены"}).getByRole("button")).toHaveCount(7);
      assert.equal(issued,1);
    }
    const fresh=await signIn(8,"finance");
    await fresh.getByRole("link",{name:"Сверка платежей"}).waitFor();
    await button(fresh,"Выйти").click();
    await fresh.locator("#staff-code").waitFor();
    await button(owner,policy).press("Enter");
    await button(settings,"Отключить восстановление").click();
    await expect(own).toBeFocused();
    await own.fill(codes[0]);
    await button(settings,"Отключить").press("Enter");
    await settings.getByText("Правило клуба сохранено.").waitFor();
    await allow.waitFor();
    await button(settings,"Закрыть").press("Enter");
    await button(owner,"Выйти").click();
    await owner.locator("#staff-code").waitFor();
    assert.deepEqual(errors,[]);
    console.log(engine.name(),width,provider,independent?"independent":"simulated",lost?"lost response":"new access","owner policy, two roles, retry, focus and axe OK");
  } finally {await browser.close();}
}

(async()=>{
  await scenario(chromium,1440,"MAX",false);
  await scenario(webkit,320,"Telegram",process.argv.includes("--lost"));
})().catch(error=>{
  console.error(error.name,String(error.message).split("\n").slice(0,4).join(" ").replace(/[a-f0-9]{12,}/gi,"…"),
    error.stack?.split("\n").filter(l=>l.includes("staff-recovery.cjs")).slice(-2));
  process.exitCode=1;
});
