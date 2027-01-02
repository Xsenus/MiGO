// Optional desktop pass for an explicitly selected local installation. Never fall back
// to another executable, reuse a browser profile or print credentials from the fixture.
const path = require("node:path");
const { chromium, firefox, webkit } = require("@playwright/test");

const engines = {
  chrome: [chromium, {channel:"chrome"}],
  edge: [chromium, {channel:"msedge"}],
  firefox: [firefox, {}],
  webkit: [webkit, {}],
};

function selectedBrowser(args = process.argv.slice(2)) {
  if (!args.length) return null;
  if (args.length === 2 && args[0] === "--browser" && ["chrome","chromium","edge","firefox","yandex"].includes(args[1]))
    return args[1];
  throw new Error("Expected --browser chrome|chromium|edge|firefox|yandex or no arguments");
}

async function launch(name) {
  let type, options;
  if (name === "chromium") {
    const executablePath = process.env.CLUB_TEST_CHROMIUM;
    if (!executablePath || !path.isAbsolute(executablePath))
      throw new Error("Chromium requires an absolute CLUB_TEST_CHROMIUM path");
    type = chromium;
    options = {executablePath};
  } else if (name === "yandex") {
    const local = process.env.LOCALAPPDATA;
    if (process.platform !== "win32" || !local || !path.isAbsolute(local))
      throw new Error("Yandex Browser requires a local Windows installation");
    type = chromium;
    options = {executablePath:path.join(local,"Yandex","YandexBrowser","Application","browser.exe")};
  } else {
    if (!Object.hasOwn(engines, name)) throw new Error("Unknown browser");
    [type, options] = engines[name];
  }
  const browser = await type.launch(options);
  console.log("Calendar browser", name, browser.version());
  return browser;
}

module.exports = { launch, selectedBrowser };
