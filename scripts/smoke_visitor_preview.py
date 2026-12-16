"""MIGO-D02: посетитель → запись → кабинет и календарь, без сети."""
import argparse
import re
from pathlib import Path
from urllib.parse import parse_qs, urlencode, urlparse

from playwright.sync_api import expect, sync_playwright

from smoke_account_preview import verify_readability
from smoke_product_preview import follow_surface_link, ui_url

THEMES = ("court", "night", "soft")
WIDTHS = (320, 390, 820, 1440)


def verify_schedule(page, theme, width, screenshots):
    page.set_viewport_size({"width": width, "height": 920})
    page.goto(ui_url("index", "?theme=" + theme))
    expect(page.locator("html")).to_have_attribute("data-theme", theme)
    expect(page.get_by_role("heading", level=1)).to_have_text(re.compile(r"Время выйти\s*на корт"))
    status = page.get_by_role("status")
    rows = page.locator("#slots .slot")
    expect(rows).to_have_count(8)
    expect(status).to_contain_text("Свободных слотов:")
    verify_readability(page, theme, width, panel_selector=".availability")
    unavailable = rows.filter(has=page.get_by_text("Занято", exact=True))
    assert unavailable.count() > 0
    expect(unavailable.get_by_role("link")).to_have_count(0)
    expect(rows.filter(has=page.get_by_text("Закрыт", exact=True)).get_by_role("link")).to_have_count(0)
    action = page.get_by_role("link", name="Выбрать 10:00–11:00, Корт 1")
    assert action.bounding_box()["height"] >= 44
    if screenshots and width in {390, 1440}:
        page.screenshot(path=screenshots / f"visitor-{theme}-{width}.png")

    page.get_by_text("Настройки демонстрации", exact=True).click()
    scenario = page.get_by_role("combobox", name="Состояние расписания")
    date = page.get_by_role("combobox", name="Дата")
    court = page.get_by_role("combobox", name="Корт")
    selected_date = "2026-12-20"
    selected_court = "court-2"
    date.select_option(selected_date)
    court.select_option(selected_court)
    expect(rows).to_have_count(8)
    scenario.select_option("empty")
    expect(status).to_contain_text("На эту дату свободных слотов нет")
    expect(rows).to_have_count(0)
    expect(page.get_by_role("button", name="Повторить загрузку")).to_be_hidden()
    if screenshots and theme == "court" and width == 390:
        page.screenshot(path=screenshots / "visitor-empty.png", full_page=True)
    date.select_option("2026-12-21")
    expect(rows).to_have_count(8)  # Альтернативный день можно выбрать, а не только прочитать подсказку.
    date.select_option(selected_date)
    expect(rows).to_have_count(0)
    scenario.select_option("error")
    retry = page.get_by_role("button", name="Повторить загрузку")
    expect(status).to_contain_text("Расписание не загрузилось")
    expect(retry).to_be_visible()
    expect(rows).to_have_count(0)
    if screenshots and theme == "court" and width == 390:
        page.screenshot(path=screenshots / "visitor-unavailable.png", full_page=True)

    # Снимаем aria-busy в момент настоящего клавиатурного клика, без ожиданий заданной длительности.
    retry.evaluate("""button => button.addEventListener('click', () => {
        window.observedLoading = document.querySelector('#schedule').getAttribute('aria-busy');
    }, {once: true})""")
    retry.press("Enter")
    assert page.evaluate("window.observedLoading") == "true"
    expect(page.locator("#schedule")).to_have_attribute("aria-busy", "false")
    expect(rows).to_have_count(8)
    expect(retry).to_be_hidden()
    expect(page.locator("#availability")).to_be_focused()
    expect(date).to_have_value(selected_date)
    expect(court).to_have_value(selected_court)
    expect(scenario).to_have_value("error")
    expected_pick = page.locator('#slots a[href*="court-2"]').first
    expect(expected_pick).to_be_visible()
    query = parse_qs(urlparse(expected_pick.get_attribute("href")).query)
    assert query["demoPick"][0].startswith(selected_date + "/" + selected_court)
    if width == 820:
        # Другой день и корт нужно действительно перенести, а не подставить первый по умолчанию.
        follow_surface_link(page, expected_pick, "player")
        expect(page.locator('input[name="day"]:checked')).to_have_value(selected_date)
        expect(page.locator("#court-filter")).to_have_value(selected_court)
        expect(page.locator('input[name="slot"]:checked')).to_have_value(query["demoPick"][0])
        assert page.evaluate("MiGO.receipt()") is None


def verify_choice_link(page, theme, width, revised, screenshots=None, touch=False):
    if not touch:
        page.set_viewport_size({"width": width, "height": 920})
    page.goto(ui_url("index", "?theme=" + theme))
    action = page.get_by_role("link", name="Выбрать 10:00–11:00, Корт 1")
    if touch:
        action.tap()
    else:
        action.press("Enter")
    page.wait_for_url(lambda url: "player.html?" in url, wait_until="domcontentloaded")
    query = parse_qs(urlparse(page.url).query)
    assert query == {"theme": [theme], "demoPick": ["2026-12-19/court-1/10:00"]}
    expect(page.locator("html")).to_have_attribute("data-theme", theme)
    expect(page.locator('input[name="day"]:checked')).to_have_value("2026-12-19")
    expect(page.locator("#court-filter")).to_have_value("court-1")
    expect(page.locator('input[name="slot"]:checked')).to_have_value("2026-12-19/court-1/10:00")
    expect(page.locator("#chosen-time")).to_have_text("Корт 1 · 10:00")
    assert page.evaluate("MiGO.receipt()") is None
    expect(page.locator(".receipt")).to_be_hidden()

    button = page.get_by_role("button", name="К проверке")
    button.click()
    modal = page.get_by_role("dialog", name="Проверьте запись")
    expect(modal).to_be_visible()
    expect(page.locator("#confirm-price")).to_have_text("1 800 ₽")
    page.keyboard.press("Escape")
    expect(modal).to_be_hidden()
    expect(button).to_be_focused()
    assert page.evaluate("MiGO.receipt()") is None

    if revised:
        button.click()
        page.locator("#simulate-conflict").click()
        expect(page.locator("#conflict")).to_be_visible()
        expect(page.locator("#conflict-title")).to_have_text("Это время уже заняли")
        expect(page.locator('input[name="slot"]:checked')).to_have_count(0)
        assert page.evaluate("MiGO.receipt()") is None
        if screenshots and theme == "court":
            page.screenshot(path=screenshots / "visitor-conflict.png")
        page.locator("#choose-alternative").click()
        expect(page.locator('input[name="slot"]:checked')).to_have_value("2026-12-19/court-1/12:00")
        button.click()
        page.locator("#simulate-price-change").click()
        expect(page.locator("#quote-warning")).to_be_visible()
        assert page.evaluate("MiGO.receipt()") is None
    else:
        button.click()

    page.locator("#confirm").click()
    reference = "MG-19-1-1200" if revised else "MG-19-1-1000"
    duration = "12:00–13:00" if revised else "10:00–11:00"
    price = "2 100 ₽" if revised else "1 800 ₽"
    expect(page.locator("#receipt-reference")).to_have_text(reference)
    expect(page.locator("#receipt-price")).to_have_text(price)
    expect(page.locator("#receipt-details")).to_contain_text(duration)
    follow_surface_link(page, page.get_by_role("link", name="Открыть мои брони"), "account")
    card = page.locator(".record").filter(has_text=reference)
    expect(card).to_have_count(1)
    expect(card.locator(".price")).to_have_text(price)
    expect(card.locator(".time")).to_contain_text(duration)
    expect(card.locator("dd")).to_have_text(["Подтверждена в демо", "Не оплачено", "Нет"])
    if revised:
        expect(page.locator(".record").filter(has_text="MG-19-1-1000")).to_have_count(0)
    follow_surface_link(page, page.get_by_role("link", name="Запись на корт"), "player")
    expect(page.locator("#receipt-reference")).to_have_text(reference)
    follow_surface_link(page, page.get_by_role("link", name="Запись в демо-расписании клуба"), "admin")
    expect(page.locator("#receipt-reference")).to_have_text(reference)
    expect(page.locator("#receipt-summary")).to_contain_text(price)
    page.locator("#receipt-open").click()
    expect(page.locator("#inspector")).to_contain_text(reference)
    expect(page.locator("#inspector")).to_contain_text("Не оплачено")
    if screenshots and theme == "court" and not touch:
        page.screenshot(path=screenshots / "visitor-linked-admin.png")


def verify_malformed_selection(page):
    free_id = "2026-12-19/court-1/10:00"
    invalid = [
        [("demoPick", "")],
        [("demoPick", "2026-12-19/court-1/11:00")],  # Занят.
        [("demoPick", "2026-12-19/court-2/17:00")],  # Закрыт.
        [("demoPick", free_id), ("demoPick", free_id)],
    ]
    feedback = page.locator("#entry-feedback")
    review = page.get_by_role("button", name="К проверке")
    for params in invalid:
        page.goto(ui_url("player", "?" + urlencode(params)))
        expect(feedback).to_have_attribute("role", "status")
        expect(feedback).to_have_text("Этот слот сейчас недоступен. Выберите другое время.")
        expect(review).to_be_disabled()
        expect(page.locator('input[name="slot"]:checked')).to_have_count(0)
        assert page.evaluate("MiGO.receipt()") is None

        # Ошибка пришла из ссылки, а не относится к новому доступному слоту.
        slot = page.locator('input[name="slot"][value="' + free_id + '"]')
        slot.press("Space")
        expect(slot).to_be_checked()
        expect(slot).to_be_focused()
        expect(review).to_be_enabled()
        expect(feedback).to_be_empty()
        expect(feedback).to_have_attribute("role", "status")
        assert page.evaluate("MiGO.receipt()") is None

    page.goto(ui_url("player", "?demoPick=invalid"))
    expect(feedback).to_contain_text("слот сейчас недоступен")
    next_day = page.locator('input[name="day"][value="2026-12-20"]')
    next_day.press("Space")
    expect(next_day).to_be_focused()
    expect(next_day).to_be_checked()
    expect(review).to_be_disabled()
    expect(feedback).to_be_empty()
    expect(feedback).to_have_attribute("role", "status")
    page.goto(ui_url("player", "?" + urlencode({"demoPick": free_id, "price": "1", "paid": "true"})))
    expect(page.locator("#chosen-price")).to_have_text("1 800 ₽")
    assert page.evaluate("MiGO.receipt()") is None


def run(screenshots):
    with sync_playwright() as playwright:
        browser = playwright.chromium.launch()
        errors, network = [], []

        def page_for(**options):
            context = browser.new_context(reduced_motion="reduce", **options)
            context.route("http*://**/*", lambda route: route.abort())
            context.on("request", lambda req: network.append(req.url)
                       if urlparse(req.url).scheme in {"http", "https", "ws", "wss"} else None)
            page = context.new_page()
            page.on("pageerror", lambda error: errors.append(str(error)))
            return page

        page = page_for()
        for theme in THEMES:
            for width in WIDTHS:
                verify_schedule(page, theme, width, screenshots)
            verify_choice_link(page, theme, 1440, revised=False, screenshots=screenshots)
        verify_malformed_selection(page)
        touch = page_for(viewport={"width": 390, "height": 844}, is_mobile=True, has_touch=True)
        for theme in THEMES:
            verify_choice_link(touch, theme, 390, revised=True, screenshots=screenshots, touch=True)
        assert not errors, errors
        assert not network, network
        browser.close()
    print("Visitor: 12 theme/width states, Retry and day recovery, 6 full linked journeys, 5 deep-link boundaries and recovery without stale errors; no network.")


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("--screenshots", type=Path)
    args = parser.parse_args()
    if args.screenshots:
        args.screenshots.mkdir(parents=True, exist_ok=True)
    run(args.screenshots)
