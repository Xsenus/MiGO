"""Граница 24 часов в оплаченной синтетической отмене."""
import argparse
from datetime import datetime, timezone
from pathlib import Path
from urllib.parse import parse_qs, urlencode, urlparse

from playwright.sync_api import expect, sync_playwright

from smoke_product_preview import ui_url
from smoke_refund_preview import (
    SLOT, NUMBER, PRICE, PENDING, CONFIRMED,
    state, event_probe, from_admin_to_account, back_to_admin, open_tools,
)

MANUAL = "Ручной разбор, запрос не создан"
CLOCKS = (
    ("early", "18 декабря, 09:59", 1441, "court", 1440, False),
    ("boundary", "18 декабря, 10:00", 1440, "soft", 820, True),
    ("late", "18 декабря, 10:01", 1439, "night", 390, True),
)


def verify_boundary(page, clock_key, label, minutes, theme, width, touch, screenshots):
    # У старта 2026 года часы браузера намеренно далеко в будущем.
    page.clock.set_fixed_time(datetime(2099, 7, 1, 5, 0, tzinfo=timezone.utc))
    base = {"demoBooking": SLOT, "demoFrom": "player", "demoQuote": "v2", "demoPaid": "1", "theme": theme}
    page.goto(ui_url("admin", "?" + urlencode(base)))
    original = state(page)
    measured = page.evaluate(
        "key => (Date.parse('2026-12-19T10:00:00+03:00') - MiGO.cancellationClocks[key].instant) / 60000",
        clock_key,
    )
    assert measured == minutes, (clock_key, measured)
    cancel = page.get_by_role("button", name="Отменить бронь", exact=True)
    if touch:
        cancel.tap()
    else:
        cancel.press("Enter")
    dialog = page.get_by_role("dialog", name="Отмена демо-брони")
    field = dialog.get_by_role("combobox", name="Время учебной отмены")
    expect(field.locator(f'option[value="{clock_key}"]')).to_have_text(label)
    field.select_option(clock_key)
    is_late = minutes < 24 * 60
    preview = dialog.locator("#operation-refund-preview")
    expect(preview).to_contain_text("Менее 24 часов" if is_late else "Не менее 24 часов")
    expect(preview).to_have_attribute("data-tone", "warn" if is_late else "")
    assert state(page) == original
    if screenshots and width == 390:
        page.screenshot(path=screenshots / "late-cancellation-review.png")
    dialog.get_by_role("button", name="Подтвердить отмену").click()
    expect(dialog).to_be_hidden()
    expect(page.locator("#receipt-strip")).to_be_focused()
    expect(page.locator("#receipt-state")).to_have_text("Отменена в демо")
    expect(page.locator("#receipt-reference")).to_have_text(NUMBER)
    expect(page.locator("#receipt-summary")).to_contain_text(PRICE)
    expected = MANUAL if is_late else PENDING
    expect(page.locator("#admin-refund-state")).to_have_text(expected)
    assert page.evaluate("id => MiGO.slots(id.slice(0, 10)).find(s => s.id === id).status", SLOT) == "free"
    saved = state(page)
    assert saved["refund"] == ("manual" if is_late else "requested")
    assert saved["cancellationClock"] == clock_key
    assert saved["revision"] == original["revision"] + 1
    for key in ("id", "originalId", "reference", "price", "dayId", "courtId", "time", "end", "paid"):
        assert saved[key] == original[key], key
    query = parse_qs(urlparse(page.url).query)
    assert query["demoCancelAt"] == [clock_key]
    assert "demoRefund" not in query

    # Новое время отмены — уже другой запрос, а не повтор старой команды.
    other_key = "early" if is_late else "late"
    assert page.evaluate(
        "([number, revision, key]) => MiGO.changeBooking(number, revision, null, {clockKey:key}).outcome",
        [NUMBER, original["revision"], other_key],
    ) == "stale"
    assert state(page) == saved
    page.reload()
    assert state(page) == saved

    card = from_admin_to_account(page, booking_state="Отменена в демо", refund_state=expected)
    if screenshots and width == 390:
        card.get_by_role("button").press("Enter")
        page.screenshot(path=screenshots / "late-cancellation-history.png")
        page.keyboard.press("Escape")
    back_to_admin(page)
    assert state(page) == saved
    open_tools(page)
    refund = page.get_by_role("button", name="Получить демособытие возврата")
    if is_late:
        expect(refund).to_be_disabled()
        assert event_probe(page, "refund") == "unavailable"
        assert state(page) == saved
        expect(page.get_by_text(CONFIRMED, exact=True)).to_have_count(0)
    else:
        expect(refund).to_be_enabled()
        refund.click()
        expect(page.locator("#admin-refund-state")).to_have_text(CONFIRMED)


def verify_invalid_late_handoffs(page):
    base = {"demoBooking": SLOT, "demoQuote": "v2", "demoPaid": "1", "demoCancel": "1"}
    cases = {
        "симулированное подтверждение без запроса": {**base, "demoCancelAt": "late", "demoRefund": "1"},
        "неизвестное время часов стенда": {**base, "demoCancelAt": "real-now"},
        "часы без отмены": {"demoBooking": SLOT, "demoPaid": "1", "demoCancelAt": "late"},
        "два значения часов": [*base.items(), ("demoCancelAt", "early"), ("demoCancelAt", "late")],
    }
    for reason, case in cases.items():
        page.goto(ui_url("admin", "?" + urlencode(case)))
        assert state(page) is None, reason
        expect(page.locator("#receipt-strip")).to_be_hidden()
    return len(cases)


def run(screenshots=None):
    with sync_playwright() as playwright:
        browser = playwright.chromium.launch()
        external, errors = [], []
        for clock_key, label, minutes, theme, width, touch in CLOCKS:
            context = browser.new_context(
                viewport={"width": width, "height": 900}, reduced_motion="reduce",
                has_touch=touch, is_mobile=touch,
            )
            context.on("request", lambda req: external.append(req.url)
                       if urlparse(req.url).scheme in {"http", "https", "ws", "wss"} else None)
            context.route("http*://**/*", lambda route: route.abort())
            page = context.new_page()
            page.on("pageerror", lambda error: errors.append(str(error)))
            verify_boundary(page, clock_key, label, minutes, theme, width, touch, screenshots)
            if clock_key == "late":
                invalid_count = verify_invalid_late_handoffs(page)
            context.close()
        assert not external, external
        assert not errors, errors
        browser.close()
    print(f"Cancellation demo: {len(CLOCKS)} fixed-time booking paths for 24:01/24:00/23:59, "
          f"stable receipt and reload, {invalid_count} invalid links, no network.")


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("--screenshots", type=Path)
    args = parser.parse_args()
    if args.screenshots:
        args.screenshots.mkdir(exist_ok=True, parents=True)
    run(args.screenshots)
