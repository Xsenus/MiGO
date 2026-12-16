"""Optional Playwright smoke for the offline component catalogue (no network)."""
from pathlib import Path
from playwright.sync_api import expect, sync_playwright

ROOT = Path(__file__).resolve().parents[1]
URL = (ROOT / "docs/component-lab/index.html").as_uri()
MODES = {"auto": 1440, "phone": 320, "tablet": 820, "desktop": 1440, "telegram": 390, "max": 430}
THEMES = {"court": "Club Court", "night": "Urban Night", "soft": "Soft Arena"}

with sync_playwright() as pw:
    browser = pw.chromium.launch()
    page = browser.new_page(reduced_motion="reduce")
    errors = []
    page.on("pageerror", lambda err: errors.append(str(err)))
    outgoing = []
    def forbid(route):
        outgoing.append(route.request.url)
        route.abort()
    page.route("http*://**/*", forbid)
    page.goto(URL)
    for mode, width in MODES.items():
        page.set_viewport_size({"width": width, "height": 820})
        page.locator("#mode").select_option(mode)
        for theme, name in THEMES.items():
            page.locator("#theme").select_option(theme)
            expect(page.get_by_role("heading", name=name, exact=True)).to_be_visible()
            expect(page.locator(".specimen:not([hidden])")).to_have_count(50)
            assert page.evaluate("document.documentElement.scrollWidth <= window.innerWidth"), (mode, theme)
            for state in ("loading", "empty", "error", "offline", "readonly", "disabled", "success"):
                page.locator("#state").select_option(state)
                expect(page.locator("#state-preview")).to_be_visible()
                expect(page.locator("#state-preview")).to_have_attribute("data-state", state)
            page.locator("#state").select_option("default")
            expect(page.locator("#state-preview")).to_be_hidden()
    page.locator("#component-filter").fill("пагинация")
    expect(page.locator(".specimen:not([hidden])")).to_have_count(1)
    table_pages = page.get_by_role("navigation", name="Страницы демо")
    expect(table_pages.get_by_role("button", name="Назад")).to_be_disabled()
    table_pages.get_by_role("button", name="Далее").click()
    expect(page.locator("[data-page-status]")).to_have_text("Страница 2 из 2")
    expect(table_pages.get_by_role("button", name="Далее")).to_be_disabled()
    page.locator("#component-filter").fill("")
    ids = page.locator(".specimen").evaluate_all("(els) => els.map(e => e.id)")
    assert len(ids) == 50 and len(set(ids)) == 50
    player = page.get_by_label("Имя для записи", exact=True)
    player.fill("Алекс")
    page.locator("#component-filter").fill("пагинация")
    page.locator("#component-filter").fill("")
    expect(player).to_have_value("Алекс")
    page.get_by_role("button", name="16:00 · Свободно").click()
    expect(page.locator("#sample-availability [data-result-target]")).to_contain_text("Бронь не создана")
    page.locator("#sample-calendar-grid [data-day='16']").click()
    expect(page.locator("[data-day-out]")).to_have_text("Выбрано 16 октября")
    page.locator("#component-filter").fill("ссылки")
    page.get_by_role("link", name="Открыть сетку недели").click()
    expect(page.locator("#component-filter")).to_have_value("")
    expect(page.locator("#sample-calendar-grid")).to_be_focused()
    mixed = page.locator("[data-mixed]").first
    assert mixed.evaluate("(node) => node.indeterminate")
    trigger = page.get_by_role("button", name="Открыть диалог", exact=True)
    trigger.click()
    expect(page.get_by_role("dialog")).to_be_visible()
    page.keyboard.press("Escape")
    expect(page.get_by_role("dialog")).to_be_hidden()
    expect(trigger).to_be_focused()
    assert page.locator(".mascot").evaluate("(node) => getComputedStyle(node).animationName") == "none"
    assert not errors, errors
    assert not outgoing, outgoing
    browser.close()
print("Component lab: 50 samples in 18 theme/mode pairs, 126 state switches, filtering, pagination, mixed checkbox and dialog focus passed.")
