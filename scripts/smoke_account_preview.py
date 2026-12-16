"""MIGO-D02-03: три темы, один синтетический кабинет, без сети."""

import argparse
from pathlib import Path
from urllib.parse import parse_qs, urlencode, urlparse

from playwright.sync_api import expect, sync_playwright

from smoke_product_preview import contrast, follow_surface_link, ui_url

ACCOUNT = (Path(__file__).resolve().parents[1] / "docs/product-preview/account.html").as_uri()
THEMES = ("court", "night", "soft")
WIDTHS = (320, 390, 820, 1440)
EXPECTED = {
    "MG-DEMO-05": ["Подтверждена", "Оплачено", "Нет"],
    "MG-DEMO-08": ["Удерживается", "Ожидаем оплату", "Нет"],
    "MG-DEMO-21": ["Отменена", "Оплата получена", "На проверке"],
    "MG-DEMO-19": ["Срок истёк", "Не подтверждено", "Нет"],
}


def verify_readability(page, theme, width, panel_selector=".board"):
    assert page.evaluate("document.documentElement.scrollWidth <= innerWidth"), (theme, width)
    assert page.evaluate("matchMedia('(prefers-reduced-motion: reduce)').matches")
    assert page.evaluate("""selector => {
      const style = getComputedStyle(document.querySelector(selector));
      return style.animationName === 'none' && parseFloat(style.transitionDuration) <= .001;
    }""", panel_selector), (theme, width)
    pairs = [
        ("ink", "paper"), ("ink", "surface"), ("muted", "surface"), ("muted", "paper"),
        ("accent-ink", "accent"), ("strong-ink", "strong"), ("good", "surface"),
        ("warn", "surface"),
    ]
    colors = page.evaluate(
        """pairs => pairs.map(pair => pair.map(key =>
              getComputedStyle(document.documentElement).getPropertyValue("--" + key).trim()))""",
        pairs,
    )
    for (fg, bg), (a, b) in zip(pairs, colors, strict=True):
        assert contrast(a, b) >= 4.5, (theme, fg, bg)


def verify_layout(page, theme, width, screenshots):
    page.set_viewport_size({"width": width, "height": 900})
    page.goto(ACCOUNT + "?theme=" + theme, wait_until="load")
    expect(page.locator("html")).to_have_attribute("data-theme", theme)
    expect(page.get_by_role("heading", level=1)).to_have_text("Мои брони")
    verify_readability(page, theme, width)

    cards = page.locator(".record")
    expect(cards).to_have_count(2)
    for reference in ("MG-DEMO-05", "MG-DEMO-08"):
        card = cards.filter(has_text=reference)
        expect(card.locator("dd")).to_have_text(EXPECTED[reference])
        assert card.get_by_role("button").bounding_box()["height"] >= 44

    if screenshots and width in (390, 1440):
        page.screenshot(path=screenshots / f"account-{theme}-{width}.png")

    upcoming = page.get_by_role("radio", name="Предстоящие")
    history = page.get_by_role("radio", name="История")
    upcoming.focus()
    page.keyboard.press("ArrowRight")
    expect(history).to_be_focused()
    expect(history).to_be_checked()
    for reference in ("MG-DEMO-21", "MG-DEMO-19"):
        expect(cards.filter(has_text=reference).locator("dd")).to_have_text(EXPECTED[reference])

    details = page.get_by_role("button", name="Подробнее о брони MG-DEMO-21")
    details.focus()
    page.keyboard.press("Enter")
    dialog = page.get_by_role("dialog", name="MG-DEMO-21 · Корт 1")
    expect(dialog).to_be_visible()
    close = dialog.get_by_role("button", name="Закрыть детали брони")
    expect(close).to_be_focused()
    expect(dialog.locator("dd")).to_have_text(["1 700 ₽", *EXPECTED["MG-DEMO-21"], "Чек оплаты выдан"])
    if screenshots and width == 390:
        page.screenshot(path=screenshots / f"account-{theme}-details.png")
    page.keyboard.press("Escape")
    expect(dialog).to_be_hidden()
    expect(details).to_be_focused()
    details.click()
    close.click()
    expect(details).to_be_focused()

    scenario = page.get_by_role("combobox", name="Состояние списка", exact=True)
    notice = page.get_by_role("status")
    scenario.select_option("empty")
    expect(notice).to_have_text("История пока пуста")
    expect(cards).to_have_count(0)
    upcoming.check()
    expect(notice).to_have_text("Нет предстоящих броней")
    if screenshots and theme == "court" and width == 390:
        page.screenshot(path=screenshots / "account-court-empty.png", full_page=True)
    history.check()
    verify_retry(page, history, 2, screenshots if theme == "court" and width == 390 else None)
    expect(cards.filter(has_text="MG-DEMO-21").locator("dd")).to_have_text(EXPECTED["MG-DEMO-21"])
    upcoming.check()
    expect(cards).to_have_count(2)
    assert page.evaluate("document.documentElement.scrollWidth <= innerWidth"), (theme, width)


def verify_retry(page, view, row_count, screenshots=None):
    scenario = page.get_by_role("combobox", name="Состояние списка", exact=True)
    scenario.select_option("unavailable")
    notice = page.get_by_role("status")
    expect(notice).to_have_text("Список не загрузился. Наличие броней неизвестно.")
    expect(view).to_be_checked()
    expect(page.locator(".record")).to_have_count(0)
    if screenshots:
        page.screenshot(path=screenshots / "account-court-unavailable.png", full_page=True)
    retry = page.get_by_role("button", name="Повторить загрузку")
    # Снимаем фактический aria-busy в обработчике того же клика, не полагаясь на скорость CI.
    retry.evaluate("""button => {
      button.addEventListener('click', () => {
        window.observedRetryLoading = document.querySelector('#records').getAttribute('aria-busy');
      }, {once: true});
    }""")
    retry.focus()
    page.keyboard.press("Enter")
    assert page.evaluate("window.observedRetryLoading") == "true"
    expect(page.locator(".record")).to_have_count(row_count)
    expect(page.locator("#records")).to_have_attribute("aria-busy", "false")
    expect(page.locator("#board-title")).to_be_focused()
    expect(retry).to_be_hidden()
    expect(view).to_be_checked()
    expect(scenario).to_have_value("unavailable")  # Не переключили опыт вместо реального повтора.
    expect(notice).to_be_empty()


def verify_receipt_link(page, theme, width, revised, screenshots=None, touch=False):
    if not touch:
        page.set_viewport_size({"width": width, "height": 900})
    page.goto(ui_url("player", "?theme=" + theme))
    slot = page.get_by_role("radio").and_(page.locator('input[value="2026-12-19/court-1/10:00"]'))
    if touch:
        slot.locator("..").tap()
    else:
        slot.press("Space")
    page.locator("#book").click()
    if revised:
        page.locator("#simulate-price-change").click()
        expect(page.locator("#quote-warning")).to_be_visible()
    page.locator("#confirm").click()
    receipt = page.locator("#receipt-reference")
    expect(receipt).to_have_text("MG-19-1-1000")
    price = "2 100 ₽" if revised else "1 800 ₽"
    expect(page.locator("#receipt-price")).to_have_text(price)
    facts = page.locator("#receipt-details").inner_text()
    assert "Корт 1" in facts and "10:00–11:00" in facts and "60 мин" in facts
    link = page.get_by_role("link", name="Открыть мои брони")
    if touch:
        link.tap()
        page.wait_for_url(lambda url: url.startswith(ACCOUNT + "?"), wait_until="domcontentloaded")
    else:
        follow_surface_link(page, link, "account")
    verify_readability(page, theme, width)
    query = parse_qs(urlparse(page.url).query)
    assert query == {
        "theme": [theme], "demoBooking": ["2026-12-19/court-1/10:00"],
        "demoQuote": ["v2" if revised else "v1"], "demoFrom": ["player"],
    }
    card = page.locator(".record").filter(has_text="MG-19-1-1000")
    expect(card).to_have_count(1)
    expect(card.get_by_text("Из текущей демозаписи")).to_be_visible()
    expect(card.locator(".time")).to_have_text("19 декабря · 10:00–11:00")
    expect(card.locator(".price")).to_have_text(price)
    expect(card.locator("dd")).to_have_text(["Подтверждена в демо", "Не оплачено", "Нет"])
    card.get_by_role("button", name="Подробнее о брони MG-19-1-1000").press("Enter")
    details = page.get_by_role("dialog", name="MG-19-1-1000 · Корт 1")
    expect(details.locator("dd")).to_have_text(
        ["60 мин", price, "Подтверждена в демо", "Не оплачено", "Нет", "Не выпущен"]
    )
    if screenshots and theme == "court" and width == 390:
        page.screenshot(path=screenshots / "account-court-linked-details.png")
    page.keyboard.press("Escape")
    expect(card.get_by_role("button")).to_be_focused()
    upcoming = page.get_by_role("radio", name="Предстоящие")
    verify_retry(page, upcoming, 3)
    expect(card.locator(".price")).to_have_text(price)
    if screenshots and theme == "court" and width == 390:
        page.screenshot(path=screenshots / "account-court-linked.png")
    page.reload()
    expect(card.locator(".price")).to_have_text(price)
    follow_surface_link(page, page.get_by_role("link", name="Запись на корт"), "player")
    expect(receipt).to_have_text("MG-19-1-1000")
    expect(page.locator("#receipt-price")).to_have_text(price)


def verify_invalid_links(page):
    selection = "2026-12-19/court-1/10:00"
    without_record = [
        {"demoBooking": "wrong", "demoQuote": "v1"},
        {"demoBooking": "2026-12-19/court-1/11:00", "demoQuote": "v1"},  # заранее занят
        {"demoBooking": selection, "demoQuote": "invalid"},
        {"demoBooking": selection, "demoFrom": "invalid"},
        [("demoBooking", selection), ("demoQuote", "v1"), ("demoQuote", "v2")],
    ]
    for params in without_record:
        page.goto(ACCOUNT + "?" + urlencode(params))
        expect(page.locator(".record")).to_have_count(2)
        expect(page.locator(".from-receipt:visible")).to_have_count(0)
    page.goto(ACCOUNT + "?" + urlencode({"demoBooking": selection, "demoQuote": "v2", "price": "1"}))
    expect(page.locator(".record").filter(has_text="MG-19-1-1000").locator(".price")).to_have_text("2 100 ₽")


def run(screenshots=None):
    with sync_playwright() as playwright:
        browser = playwright.chromium.launch()
        context = browser.new_context(reduced_motion="reduce")
        errors, network = [], []
        context.on("request", lambda req: network.append(req.url)
                   if urlparse(req.url).scheme in {"http", "https", "ws", "wss"} else None)
        context.route("http*://**/*", lambda route: route.abort())
        page = context.new_page()
        page.on("pageerror", lambda error: errors.append(str(error)))
        for theme in THEMES:
            for width in WIDTHS:
                verify_layout(page, theme, width, screenshots)
        # Проверяем доступную ссылку, а не только внутренний CSS-флаг темы.
        page.get_by_role("combobox", name="Тема", exact=True).select_option("night")
        page.get_by_role("link", name="Запись на корт").click()
        expect(page).to_have_url(ACCOUNT.replace("account.html", "player.html") + "?theme=night")
        expect(page.locator("html")).to_have_attribute("data-theme", "night")
        for theme in THEMES:
            verify_receipt_link(page, theme, 1440, revised=False)
        verify_invalid_links(page)
        mobile = browser.new_context(
            reduced_motion="reduce", viewport={"width": 390, "height": 844}, is_mobile=True, has_touch=True
        )
        mobile.on("request", lambda req: network.append(req.url)
                  if urlparse(req.url).scheme in {"http", "https", "ws", "wss"} else None)
        mobile.route("http*://**/*", lambda route: route.abort())
        mobile_page = mobile.new_page()
        mobile_page.on("pageerror", lambda error: errors.append(str(error)))
        for theme in THEMES:
            verify_receipt_link(mobile_page, theme, 390, revised=True, screenshots=screenshots, touch=True)
        assert not errors, errors
        assert not network, network
        browser.close()
    print("Account: 12 layouts, keyboard and reduced motion, Retry, 6 receipt round trips, 6 handoff boundary cases; no network.")


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("--screenshots", type=Path)
    args = parser.parse_args()
    if args.screenshots:
        args.screenshots.mkdir(parents=True, exist_ok=True)
    run(args.screenshots)
