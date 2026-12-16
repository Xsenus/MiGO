"""Optional UI smoke. Run with Python Playwright and its Chromium browser."""
from pathlib import Path

from playwright.sync_api import expect, sync_playwright

ROOT = Path(__file__).resolve().parents[1]
PREVIEW = (ROOT / "docs/design-preview/index.html").as_uri()
THEMES = ("Club Court", "Urban Night", "Soft Arena")
WIDTHS = (320, 390, 820, 1024, 1440)


def luminance(color):
    if len(color) == 4:
        color = '#' + ''.join(ch * 2 for ch in color[1:])
    rgb = [int(color[i:i + 2], 16) / 255 for i in (1, 3, 5)]
    lin = [x / 12.92 if x <= 0.04045 else ((x + 0.055) / 1.055) ** 2.4 for x in rgb]
    return sum(x * w for x, w in zip(lin, (0.2126, 0.7152, 0.0722)))


def contrast(a, b):
    dark, light = sorted((luminance(a), luminance(b)))
    return (light + 0.05) / (dark + 0.05)


with sync_playwright() as playwright:
    browser = playwright.chromium.launch()
    failures = []
    page = browser.new_page(reduced_motion="reduce")
    page.on("pageerror", lambda error: failures.append(str(error)))
    page.route("http*://**/*", lambda route: route.abort())
    page.goto(PREVIEW)
    for width in WIDTHS:
        page.set_viewport_size({"width": width, "height": 850})
        for theme in THEMES:
            page.get_by_role("radio", name=theme).check()
            expect(page.get_by_role("heading", level=1)).to_have_text(theme)
            expect(page.get_by_role("heading", name="Расписание сегодня")).to_be_visible()
            expect(page.get_by_role("table")).to_be_visible()
            assert page.evaluate("document.documentElement.scrollWidth <= window.innerWidth"), (theme, width)
            properties = page.evaluate(
                """() => {
                    const style = getComputedStyle(document.documentElement);
                    return ['--accent','--on','--fg','--card','--success',
                            '--good','--goodfg','--hold','--holdfg','--issue','--issuefg']
                        .map(key => style.getPropertyValue(key).trim());
                }"""
            )
            for left, right in ((0, 1), (2, 3), (5, 6), (7, 8), (9, 10)):
                assert contrast(properties[left], properties[right]) >= 4.5, (theme, properties[left], properties[right])
    page.set_viewport_size({"width": 390, "height": 844})
    expect(page.get_by_role("radio", name="17:00", exact=False)).to_be_disabled()
    page.get_by_role("radio", name="18:00", exact=False).check()
    expect(page.locator("#chosen")).to_have_text("18:00 · 60 мин")
    action = page.get_by_role("button", name="Показать подтверждение")
    action.focus()
    page.keyboard.press("Enter")
    expect(page.locator("#notice")).to_contain_text("Данные не отправлены")
    assert action.evaluate("element => getComputedStyle(element).transitionDuration") == "0s"
    assert not failures, failures
    browser.close()
print("Preview: 15 theme/viewport combinations, 5 contrast pairs per theme, booking, keyboard and reduced motion passed.")
