// Headless browsers can keep every page visible. Exercise the DOM lifecycle
// explicitly without changing the app, browser permissions or network responses.
export async function tabVisibility(page, hidden) {
  await page.evaluate(value => {
    Object.defineProperty(document, "hidden", { configurable: true, value });
    Object.defineProperty(document, "visibilityState", { configurable: true, value: value ? "hidden" : "visible" });
    document.dispatchEvent(new Event("visibilitychange"));
  }, hidden);
}

export async function returnToDesk(page) {
  await tabVisibility(page, true);
  await tabVisibility(page, false);
}
