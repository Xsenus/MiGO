"""MIGO-D02-03: три темы, один синтетический кабинет, без сети."""

import argparse
from pathlib import Path
from urllib.parse import urlparse

from playwright.sync_api import expect, sync_playwright

from smoke_product_preview import contrast

ACCOUNT = (Path(__file__).resolve().parents[1] / "docs/product-preview/account.html").as_uri()
THEMES = ("court", "night", "soft")
WIDTHS = (320, 390, 820, 1440)
EXPECTED = {
    "MG-DEMO-05": ["Подтверждена", "Оплачено", "Нет"],
    "MG-DEMO-08": ["Удерживается", "Ожидаем оплату", "Нет"],
    "MG-DEMO-21": ["Отменена", "Оплата получена", "На проверке"],
    "MG-DEMO-19": ["Срок истёк", "Не подтверждено", "Нет"],
}


def verify_readability(page, theme, width):
    assert page.evaluate("document.documentElement.scrollWidth <= innerWidth"), (theme, width)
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
    scenario.select_option("unavailable")
    expect(notice).to_have_text("Список не загрузился. Наличие броней неизвестно.")
    if screenshots and theme == "court" and width == 390:
        page.screenshot(path=screenshots / "account-court-unavailable.png", full_page=True)
    expect(cards).to_have_count(0)
    scenario.select_option("normal")
    expect(notice).to_be_empty()
    expect(cards).to_have_count(2)
    assert page.evaluate("document.documentElement.scrollWidth <= innerWidth"), (theme, width)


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
        assert not errors, errors
        assert not network, network
        browser.close()
    print("Account preview: 12 theme/width combinations, independent states, empty/error, keyboard, modal focus and cross-screen theme passed.")


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("--screenshots", type=Path)
    args = parser.parse_args()
    if args.screenshots:
        args.screenshots.mkdir(parents=True, exist_ok=True)
    run(args.screenshots)
