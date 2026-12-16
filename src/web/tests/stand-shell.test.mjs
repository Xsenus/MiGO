import assert from "node:assert/strict";
import test from "node:test";
import { createDemoBridge, createShellAdapter, demoExternalTarget } from "../lib/stand-shell.ts";

const browser = { viewport: () => ({ height: 844, bottom: 0 }), theme: () => "light" };
const none = { back: false, viewport: false, theme: false, external: false };

test("plain browser needs no bridge and ignores one even if passed", () => {
  const adapter = createShellAdapter("browser", browser, { version: 1, ready: () => assert.fail() });
  assert.equal(adapter.ready(), "browser");
  assert.deepEqual(adapter.getCapabilities(), none);
  assert.deepEqual(adapter.getViewport(), browser.viewport());
  assert.equal(adapter.getTheme(), browser.theme());
  assert.equal(adapter.openExternal(demoExternalTarget), false);
});

test("Telegram and MAX advertise their own methods, not the other bridge's capabilities", () => {
  const telegram = createDemoBridge("telegram");
  const max = createDemoBridge("max");
  const a = createShellAdapter(telegram.requested, browser, telegram.bridge);
  const b = createShellAdapter(max.requested, browser, max.bridge);
  assert.equal(a.ready(), "telegram");
  assert.equal(b.ready(), "max");
  assert.deepEqual(a.getCapabilities(), { back: true, viewport: true, theme: true, external: true });
  assert.deepEqual(b.getCapabilities(), { back: false, viewport: true, theme: true, external: false });
  assert.equal(a.getTheme(), "dark");
  assert.equal(b.getTheme(), "light");
  assert.deepEqual(a.getViewport(), { height: 680, bottom: 16 });
});

test("missing, unrecognized version and failed ready all fall back with no capabilities", () => {
  const bridges = [
    undefined,
    { version: "1", ready: () => assert.fail() },
    { version: 2, ready: () => assert.fail() },
    { version: 1 },
    { get version() { throw new Error("fake version getter"); } },
    { version: 1, get ready() { throw new Error("fake ready getter"); } },
    createDemoBridge("broken").bridge,
  ];
  for (const bridge of bridges) {
    const adapter = createShellAdapter("max", browser, bridge);
    assert.equal(adapter.ready(), "browser");
    assert.deepEqual(adapter.getCapabilities(), none);
    assert.equal(adapter.getTheme(), "light");
  }
});

test("one-sided Back and invalid getters use the browser fallback", () => {
  const adapter = createShellAdapter("telegram", browser, {
    version: 1, ready() {}, onBack: () => assert.fail(),
    viewport: () => ({ height: Infinity, bottom: 999 }), theme: () => { throw new Error("fake"); },
  });
  adapter.ready();
  assert.equal(adapter.getCapabilities().back, false);
  assert.deepEqual(adapter.getViewport(), browser.viewport());
  assert.equal(adapter.getTheme(), browser.theme());
  adapter.subscribeBack(() => assert.fail())();
});

test("throwing optional getters are read once and do not break intact capabilities", () => {
  const reads = { back: 0, offBack: 0, theme: 0, viewport: 0, external: 0 };
  const bridge = {
    version: 1, ready() { assert.equal(this, bridge); },
    get onBack() { reads.back++; throw new Error("fake Back getter"); },
    get offBack() { reads.offBack++; return () => assert.fail(); },
    get theme() { reads.theme++; return function () { assert.equal(this, bridge); return "dark"; }; },
    get viewport() { reads.viewport++; throw new Error("fake viewport getter"); },
    get openExternal() { reads.external++; throw new Error("fake external getter"); },
  };
  const adapter = createShellAdapter("telegram", browser, bridge);
  assert.equal(adapter.ready(), "telegram");
  for (let pass = 0; pass < 2; pass++) {
    assert.deepEqual(adapter.getCapabilities(), { back: false, viewport: false, theme: true, external: false });
    assert.equal(adapter.getTheme(), "dark");
    assert.deepEqual(adapter.getViewport(), browser.viewport());
    adapter.subscribeBack(() => assert.fail())();
    assert.equal(adapter.openExternal(demoExternalTarget), false);
  }
  assert.deepEqual(reads, { back: 1, offBack: 1, theme: 1, viewport: 1, external: 1 });
});

test("unsubscribe and dispose are idempotent and late callbacks cannot act", () => {
  const listeners = [];
  let removed = 0, actions = 0, ready = 0;
  const adapter = createShellAdapter("telegram", browser, {
    version: 1, ready: () => { ready++; },
    onBack: (callback) => { listeners.push(callback); callback(); },
    offBack: (callback) => { assert.ok(listeners.includes(callback)); removed++; throw new Error("fake"); },
  });
  assert.equal(adapter.ready(), "telegram");
  assert.equal(adapter.ready(), "telegram");
  const un = adapter.subscribeBack(() => { actions++; });
  adapter.subscribeBack(() => { actions++; });
  assert.equal(actions, 0);
  listeners.forEach((callback) => callback());
  assert.equal(actions, 2);
  un();
  un();
  listeners.forEach((callback) => callback());
  assert.equal(actions, 3);
  adapter.dispose();
  adapter.dispose();
  listeners.forEach((callback) => callback());
  assert.equal(actions, 3);
  assert.equal(removed, 2);
  assert.equal(ready, 1);
  assert.equal(adapter.ready(), "browser");
  assert.deepEqual(adapter.getCapabilities(), none);
});

test("failed registration suppresses even a synchronous Back and removes its partial listener", () => {
  let callback, removed = 0;
  const adapter = createShellAdapter("telegram", browser, {
    version: 1, ready() {},
    onBack: (listener) => { callback = listener; callback(); throw new Error("fake"); },
    offBack: (listener) => { assert.equal(listener, callback); removed++; listener(); },
  });
  adapter.ready();
  adapter.subscribeBack(() => assert.fail())();
  callback();
  adapter.dispose();
  assert.equal(removed, 1);
  assert.equal(adapter.getCapabilities().back, false);
});

test("dispose during registration removes the newly installed listener", () => {
  let callback, removed = 0;
  const adapter = createShellAdapter("telegram", browser, {
    version: 1, ready() {},
    onBack: (listener) => { adapter.dispose(); callback = listener; },
    offBack: (listener) => { assert.equal(listener, callback); removed++; },
  });
  adapter.ready();
  adapter.subscribeBack(() => assert.fail())();
  callback();
  assert.equal(removed, 1);
  assert.deepEqual(adapter.getCapabilities(), none);
});

test("external opening delegates only the fixed synthetic marker, never a URL from input", () => {
  const opened = [];
  let failed = false;
  const bridge = { version: 1, ready() {}, openExternal: (target) => {
    if (failed) throw new Error("fake");
    opened.push(target);
  } };
  const adapter = createShellAdapter("telegram", browser, bridge);
  adapter.ready();
  for (const input of ["", "//outside.invalid", "javascript:demo", "/shell/sample-return?extra=1"]) {
    assert.equal(adapter.openExternal(input), false);
  }
  assert.equal(adapter.openExternal(demoExternalTarget), true);
  assert.deepEqual(opened, [demoExternalTarget]);
  failed = true;
  assert.equal(adapter.openExternal(demoExternalTarget), false);
  adapter.dispose();
  assert.equal(adapter.openExternal(demoExternalTarget), false);
});
