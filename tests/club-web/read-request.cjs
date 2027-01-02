const assert=require("node:assert/strict");
const {expect}=require("@playwright/test");

async function readRequest(page, within, service, expected, audit) {
  const title=within.getByText("Номер для тестового клиента "+service,{exact:true});
  await title.press("Enter");
  await page.keyboard.press("Tab");
  const field=within.getByRole("textbox",{name:"Номер запроса для "+service});
  await expect(field).toBeFocused();
  await expect(field).toHaveJSProperty("selectionEnd",expected.length);
  await expect(field).toBeInViewport({ratio:1});
  assert(await field.evaluate(e=>e.readOnly && e.selectionStart===0 && e.selectionEnd===e.value.length &&
    e.scrollWidth<=e.clientWidth && e.scrollHeight<=e.clientHeight),"Request must be selectable without scrolling");
  const value=await field.inputValue();
  assert(value===expected,"Unexpected visible request");
  await audit();
  await page.keyboard.press("Shift+Tab");
  await expect(title).toBeFocused();
  await page.keyboard.press("Space");
  await expect(field).toBeHidden();
  return value;
}

module.exports={readRequest};
