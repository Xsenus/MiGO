"""Offline player/administrator scenario: optional Playwright + Chromium."""
import argparse
import re
from pathlib import Path
from urllib.parse import parse_qs, urlparse

from playwright.sync_api import expect, sync_playwright

ROOT = Path(__file__).resolve().parents[1] / "docs/product-preview"
THEMES = ("court", "night", "soft")
WIDTHS = (320, 390, 820, 1440)


def luminance(color):
    if len(color) == 4:
        color = '#' + ''.join(ch * 2 for ch in color[1:])
    rgb = [int(color[i:i + 2], 16) / 255 for i in (1, 3, 5)]
    lin = [x / 12.92 if x <= 0.04045 else ((x + 0.055) / 1.055) ** 2.4 for x in rgb]
    return sum(x * w for x, w in zip(lin, (0.2126, 0.7152, 0.0722)))


def contrast(a, b):
    dark, light = sorted((luminance(a), luminance(b)))
    return (light + 0.05) / (dark + 0.05)


def ui_url(screen, query=""):
    return (ROOT / (screen + ".html")).as_uri() + query


def follow_surface_link(page, link, screen):
    link.click()
    # URL меняется раньше выполнения defer-скриптов новой страницы.
    page.wait_for_url(re.compile(re.escape(ui_url(screen)) + r"\?.*$"), wait_until="domcontentloaded")


def setup_select(locator, value):
    locator.evaluate("""(el, value) => {
      el.value=value; el.dispatchEvent(new Event("change",{bubbles:true}));
    }""", value)


def check_layout(page, screen, theme, width):
    page.set_viewport_size({"width": width, "height": 920})
    page.goto(ui_url(screen, "?theme=" + theme), wait_until="load")
    expect(page.locator("h1")).to_be_visible()
    expect(page.locator("html")).to_have_attribute("data-theme", theme)
    assert page.evaluate("document.documentElement.scrollWidth <= innerWidth + 1"), (
        screen, theme, width
    )
    assert page.evaluate("MiGO.slots(MiGO.days[0].id).length") == 24
    for a, b in (("ink","paper"), ("muted","paper"), ("muted","surface"),
                 ("accent-ink","accent"), ("strong-ink","strong"),
                 ("good","surface"), ("warn","surface"), ("danger","surface")):
        colors = page.evaluate("""keys => keys.map(key =>
          getComputedStyle(document.documentElement).getPropertyValue("--"+key).trim()
        )""", [a,b])
        assert contrast(*colors) >= 4.5, (theme,a,b,colors)


def verify_keyboard_scroll(page, theme, width, height):
    page.set_viewport_size({"width": width, "height": height})
    page.goto(ui_url("player", "?theme=" + theme))
    slots = page.locator("input[data-slot]:enabled")
    slots.first.press("Space")
    visited = set()
    for _ in range(slots.count()):
        focused = page.locator("input[data-slot]:focus")
        expect(focused).to_be_checked()
        visited.add(focused.input_value())
        assert focused.evaluate("""input => {
          const r = input.getBoundingClientRect(), bar = document.querySelector('.summary').getBoundingClientRect();
          return r.top >= 0 && r.bottom <= Math.min(innerHeight, bar.top) + 1;
        }"""), (theme, width, focused.input_value())
        page.keyboard.press("ArrowRight")
    assert len(visited) == slots.count(), (theme, width, visited)

    page.goto(ui_url("admin", "?theme=" + theme))
    page.locator('#views [data-view="grid"]').press("Enter")
    page.locator("#board [data-slot]").first.press("ArrowRight")
    for key, court, time in (
        ("ArrowRight", 3, "10:00"), ("ArrowDown", 3, "11:00"),
        ("ArrowLeft", 2, "11:00"), ("ArrowLeft", 1, "11:00"),
        ("ArrowDown", 1, "12:00"), ("Tab", 2, "12:00"),
        ("Tab", 3, "12:00"), ("Shift+Tab", 2, "12:00"),
    ):
        page.keyboard.press(key)
        cell = page.locator(f'#board [data-slot="2026-12-19/court-{court}/{time}"]')
        expect(cell).to_be_focused()
        assert cell.evaluate("""button => {
          const r = button.getBoundingClientRect();
          const board = document.querySelector('#board').getBoundingClientRect();
          const time = button.closest('tr').querySelector('th').getBoundingClientRect();
          return r.left >= time.right - 1 && r.right <= board.right + 1 &&
                 r.top >= 0 && r.bottom <= innerHeight + 1;
        }"""), (theme, width, court, time)


def verify_receipt_canvas(page, theme):
    page.set_viewport_size({"width": 1440, "height": 920})
    page.goto(ui_url("player", "?theme=" + theme + "&demoBooking=2026-12-19/court-1/10:00"))
    expect(page.locator("#receipt-stamp use")).to_have_attribute("href", "#check")
    canvas, body, short_page = page.evaluate("""() => [
      getComputedStyle(document.documentElement).backgroundColor, getComputedStyle(document.body).backgroundColor,
      document.body.getBoundingClientRect().bottom < innerHeight,
    ]""")
    assert short_page and canvas == body, (theme, canvas, body)


def run(screenshots=None):
    with sync_playwright() as p:
        browser = p.chromium.launch()
        context = browser.new_context(reduced_motion="reduce")
        page = context.new_page()
        external, errors = [], []
        context.on("request", lambda request: external.append(request.url)
                   if urlparse(request.url).scheme in {"http", "https", "ws", "wss"} else None)
        page.on("pageerror", lambda exc: errors.append(str(exc)))
        for screen in ("player", "admin"):
            for theme in THEMES:
                for width in WIDTHS:
                    check_layout(page, screen, theme, width)
                    if screenshots and width == (390 if screen == "player" else 1440):
                        page.screenshot(path=str(screenshots / f"{screen}-{theme}.png"))
                picker = page.locator("[data-theme-picker]")
                if picker.count():
                    setup_select(picker,"soft")
                    expect(page.locator("html")).to_have_attribute("data-theme", "soft")

        for theme in THEMES:
            for width, height in ((320, 568), (390, 844), (820, 920)):
                verify_keyboard_scroll(page, theme, width, height)
            verify_receipt_canvas(page, theme)

        page.set_viewport_size({"width": 390, "height": 844})
        page.goto(ui_url("player", "?theme=court&host=telegram"))
        expect(page.locator("html")).to_have_attribute("data-host", "telegram")
        picker = page.locator("select[data-host-picker]")
        if picker.count():
            setup_select(picker,"max")
            expect(page.locator("html")).to_have_attribute("data-host", "max")
        page.goto(ui_url("player", "?theme=soft&host=max"))
        expect(page.locator("html")).to_have_attribute("data-host", "max")
        expect(page.locator("html")).to_have_attribute("data-theme", "soft")

        # Validate fixture invariants before interacting with the visible booking form.
        first = page.evaluate("""() => {
          const slots = MiGO.slots(MiGO.days[0].id);
          if (MiGO.book("bad",{quotedPrice:1500}).outcome !== "unavailable" ||
              MiGO.book(slots.find(s=>s.status==="blocked").id,{quotedPrice:1500}).outcome !== "unavailable")
            throw Error("non-bookable slots were accepted");
          return slots.find(s=>s.status==="free").id;
        }""")
        slot = page.locator('input[data-slot][value="' + first + '"]')
        if not slot.count():
            slot = page.locator('[data-slot="' + first + '"]')
        expect(page.locator("#book")).to_be_disabled()
        expect(page.locator("input[data-slot]:checked")).to_have_count(0)
        slot.focus()
        slot.press("Space")
        begin = page.locator("#book")
        expect(begin).to_be_enabled()
        begin.click()
        dialog = page.locator("#booking-dialog")
        expect(dialog).to_be_visible()
        page.keyboard.press("Escape")
        expect(dialog).not_to_be_visible()
        expect(begin).to_be_focused()
        begin.click()
        page.locator("#confirm").click()
        result = page.evaluate("id => MiGO.slots(MiGO.days[0].id).find(s => s.id === id)", first)
        assert result["status"] == "booked" and not result["paid"]
        assert page.evaluate("id => MiGO.book(id,{quotedPrice:1800}).outcome", first) == "unavailable"

        page.locator("#open-bookings").click()
        expect(page.locator("#my-bookings-dialog")).to_be_visible()
        expect(page.locator("#my-bookings-record")).to_be_visible()
        page.keyboard.press("Escape")
        expect(page.locator("#open-bookings")).to_be_focused()
        follow_surface_link(page, page.locator('.receipt a[data-surface-link][href*="admin.html"]'), "admin")
        assert parse_qs(urlparse(page.url).query)["demoBooking"] == [first]
        expect(page.locator("html")).to_have_attribute("data-theme", "soft")
        expect(page.get_by_text("Игрок (демо)", exact=True).first).to_be_visible()
        assert page.evaluate("MiGO.booking()") == first
        if screenshots:
            page.set_viewport_size({"width": 1440, "height": 920})
            page.screenshot(path=str(screenshots / "admin-received-booking.png"))
            page.set_viewport_size({"width": 390, "height": 844})
        chosen = page.locator('button[data-slot="' + first + '"]')
        expect(chosen).to_have_attribute("aria-pressed", "true")
        chosen.press("Enter")
        sheet = page.locator("#sheet")
        expect(sheet).to_be_visible()
        expect(sheet.get_by_text("Не оплачено", exact=True)).to_be_visible()
        page.keyboard.press("Escape")
        expect(sheet).not_to_be_visible()
        expect(chosen).to_be_focused()
        setup_select(page.locator("#filter"),"free")
        expect(chosen).to_have_count(0)
        expect(page.locator('button[data-slot]:not([data-status="free"])')).to_have_count(0)
        setup_select(page.locator("#filter"),"all")
        page.locator('button[data-day="2026-12-20"]').click()
        expect(page.locator('button[data-day="2026-12-20"]')).to_have_attribute("aria-pressed","true")
        expect(page.locator('button[data-slot^="2026-12-20/"]')).to_have_count(24)

        page.goto(ui_url("player", "?theme=court"))
        slot = page.locator('input[data-slot][value="' + first + '"]')
        if not slot.count():
            slot = page.locator('[data-slot="' + first + '"]')
        slot.focus()
        slot.press("Space")
        page.locator("#book").click()
        page.locator("#simulate-conflict").click()
        expect(page.locator("#booking-dialog")).not_to_be_visible()
        expect(page.locator("#book")).to_be_disabled()
        expect(page.locator("input[data-slot]:checked")).to_have_count(0)
        page.locator("#show-unavailable").check()
        expect(slot).to_be_disabled()
        expect(page.locator("#choose-alternative")).to_be_visible()
        page.locator("#choose-alternative").click()
        assert page.evaluate("MiGO.booking()") is None
        alternative = page.locator('input[data-slot]:checked').input_value()
        assert alternative != first and alternative.split("/")[0] == first.split("/")[0]
        page.locator("#book").click()
        page.locator("#confirm").click()
        assert page.evaluate("MiGO.booking()") == alternative

        page.set_viewport_size({"width": 1440, "height": 900})
        page.goto(ui_url("admin", "?theme=court"))
        setup_select(page.locator("#filter"),"unpaid")
        expect(page.locator("tr[data-time]")).to_have_count(8)
        expect(page.locator("tr[data-time='10:00']")).to_be_visible()
        setup_select(page.locator("#filter"),"all")
        page.locator('button[data-slot="2026-12-19/court-3/16:00"]').click()
        page.locator('button[data-day="2026-12-20"]').click()
        expect(page.locator('button[data-slot="2026-12-20/court-3/16:00"]')).to_have_attribute("aria-pressed","true")

        page.goto(ui_url("admin", "?demoBooking=invalid"))
        assert page.evaluate("MiGO.booking()") is None

        # An accepted quote must be the same amount in receipt, player account and club.
        page.set_viewport_size({"width": 390, "height": 844})
        page.goto(ui_url("player", "?theme=court&host=telegram"))
        first_option = page.locator('input[data-slot][value="' + first + '"]')
        first_option.press("Space")
        page.locator("#book").click()
        expect(page.locator("#booking-dialog")).to_be_visible()
        expect(page.locator("#confirm-duration")).to_contain_text("60")
        expect(page.locator("#confirm-court")).to_have_text("Корт 1")
        expect(page.locator(".review-rules summary")).to_contain_text("Условия отмены")
        if screenshots:
            page.screenshot(path=str(screenshots / "booking-review.png"))
        page.locator("#simulate-price-change").click()
        expect(page.locator("#quote-warning")).to_be_visible()
        expect(page.locator("#quote-old-price")).to_contain_text("1\u00a0800")
        expect(page.locator("#quote-new-price")).to_contain_text("2\u00a0100")
        expect(page.locator("#confirm")).to_contain_text("2\u00a0100")
        expect(page.locator("#booking-dialog")).to_be_visible()
        assert page.evaluate("MiGO.receipt()") is None
        new_quote = page.evaluate("id => MiGO.slots(MiGO.days[0].id).find(s=>s.id===id).price", first)
        assert new_quote == 2100, new_quote
        if screenshots:
            page.screenshot(path=str(screenshots / "booking-price-changed.png"))
        page.keyboard.press("Escape")
        expect(page.locator("#booking-dialog")).not_to_be_visible()
        assert page.evaluate("MiGO.receipt()") is None
        page.locator("#book").click()
        expect(page.locator("#confirm-price")).to_contain_text("2\u00a0100")
        page.locator("#confirm").click()
        receipt = page.evaluate("MiGO.receipt()")
        assert (receipt["id"], receipt["price"], receipt["duration"], receipt["paid"]) == (
            first, 2100, 60, False
        )
        if screenshots:
            page.screenshot(path=str(screenshots / "booking-receipt.png"))
        expect(page.locator("#receipt-reference")).to_have_text(receipt["reference"])
        expect(page.locator("#receipt-price")).to_contain_text("2\u00a0100")
        page.locator("#open-bookings").click()
        expect(page.locator("#my-bookings-reference")).to_have_text(receipt["reference"])
        expect(page.locator("#my-bookings-price")).to_contain_text("2\u00a0100")
        page.keyboard.press("Escape")
        page.reload()
        assert page.evaluate("MiGO.receipt()") == receipt
        follow_surface_link(page, page.locator('.receipt a[data-surface-link][href*="admin.html"]'), "admin")
        assert parse_qs(urlparse(page.url).query)["demoQuote"] == ["v2"]
        assert page.evaluate("MiGO.receipt()") == receipt
        page.set_viewport_size({"width": 1440, "height": 920})
        chosen = page.locator('button[data-slot="' + first + '"]')
        chosen.press("Enter")
        expect(page.locator("#inspector")).to_contain_text(receipt["reference"])
        expect(page.locator("#inspector")).to_contain_text("2\u00a0100")
        expect(page.locator("#inspector")).to_contain_text("Не оплачено")
        if screenshots:
            page.locator('[data-view="grid"]').click()
            page.screenshot(path=str(screenshots / "admin-updated-quote.png"))
        page.goto(ui_url("admin", "?demoBooking=" + first + "&demoQuote=42"))
        assert page.evaluate("MiGO.booking()") is None

        # The administrator starts a draft without changing the day or active free filter.
        setup_select(page.locator("#filter"),"free")
        page.locator('button[data-day="2026-12-20"]').click()
        new_id = page.evaluate("MiGO.slots('2026-12-20').find(s=>s.status==='free').id")
        cell = page.locator('button[data-slot="' + new_id + '"]')
        cell.click()
        expect(page.locator("#create-demo-booking")).to_have_text("Создать демо-бронь")
        assert page.evaluate("MiGO.booking()") is None
        page.locator("#create-demo-booking").click()
        admin_receipt = page.evaluate("MiGO.receipt()")
        assert (admin_receipt["id"],admin_receipt["source"],admin_receipt["paid"]) == (new_id,"admin",False)
        expect(page.locator("#filter")).to_have_value("free")
        expect(page.locator('button[data-day="2026-12-20"]')).to_have_attribute("aria-pressed","true")
        expect(page.locator("tr[data-time]")).to_have_count(8)
        expect(page.locator("#receipt-strip")).to_contain_text(admin_receipt["reference"])
        expect(cell).to_have_count(0)
        page.locator("#receipt-open").click()
        expect(page.locator("#inspector")).to_contain_text(admin_receipt["reference"])
        follow_surface_link(page, page.locator('a[data-surface-link][href*="player.html"]').first, "player")
        assert page.evaluate("MiGO.receipt()") == admin_receipt
        expect(page.locator("#receipt-reference")).to_have_text(admin_receipt["reference"])
        assert not external, external
        assert not errors, errors
        browser.close()

    print("Product preview: 24 screen/theme/width layouts, 9 keyboard scroll paths, 3 receipt canvases, host simulations, explicit choice, conflict, changed-price consent, stable time axis and identical admin receipt passed.")


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("--screenshots", type=Path)
    args = parser.parse_args()
    if args.screenshots:
        args.screenshots.mkdir(exist_ok=True, parents=True)
    run(args.screenshots)
