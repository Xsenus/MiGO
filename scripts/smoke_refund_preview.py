"""MIGO-D02: оплаченная демозапись, ожидание возврата и отдельное событие."""
import argparse
from pathlib import Path
from urllib.parse import parse_qs, urlencode, urlparse

from playwright.sync_api import expect, sync_playwright

from smoke_product_preview import follow_surface_link, ui_url

SLOT = "2026-12-19/court-1/10:00"
NUMBER = "MG-19-1-1000"
DESTINATION = "2026-12-20/court-2/11:00"
PRICE = "2 100 ₽"
PAYMENT = "Оплачено в демо"
PENDING = "Возврат запрошен, ожидает подтверждения"
CONFIRMED = "Возвращено в демо"
CHECK = "Учебный чек оплаты"


def state(page):
    return page.evaluate("MiGO.receipt()")


def event_probe(page, event):
    return page.evaluate(
        "kind => MiGO.demoFinanceEvent(MiGO.receipt().reference, MiGO.receipt().revision, kind).outcome",
        event,
    )


def from_admin_to_account(page, *, booking_state, refund_state):
    expect(page.locator("#receipt-reference")).to_have_text(NUMBER)
    expect(page.locator("#receipt-summary")).to_contain_text(PRICE)
    expect(page.locator("#admin-payment-state")).to_have_text(PAYMENT)
    expect(page.locator("#admin-refund-state")).to_have_text(refund_state)
    tone = "good" if refund_state == CONFIRMED else "" if refund_state == "Нет" else "warn"
    if tone:
        expect(page.locator("#admin-refund-state")).to_have_attribute("data-tone", tone)
    expect(page.locator("#admin-check-state")).to_have_text(CHECK)
    snapshot = state(page)
    link = page.get_by_role("link", name="Для игрока").first
    follow_surface_link(page, link, "player")
    expect(page.locator("#receipt-reference")).to_have_text(NUMBER)
    expect(page.locator("#receipt-price")).to_have_text(PRICE)
    expect(page.locator("#receipt-details")).to_contain_text("10:00–11:00")
    expect(page.locator("#receipt-payment")).to_have_text(PAYMENT)
    expect(page.locator("#receipt-refund")).to_have_text(refund_state)
    expect(page.locator(".receipt .stamp use")).to_have_attribute(
        "href", "#cancel" if booking_state == "Отменена в демо" else "#check",
    )
    if tone:
        expect(page.locator("#receipt-refund")).to_have_attribute("data-tone", tone)
    expect(page.locator("#receipt-check")).to_have_text(CHECK)
    expect(page.locator(".receipt-facts").get_by_text("0 ₽", exact=True)).to_be_visible()
    assert state(page) == snapshot

    follow_surface_link(page, page.get_by_role("link", name="Открыть мои брони"), "account")
    if booking_state == "Отменена в демо":
        expect(page.get_by_role("radio", name="История")).to_be_checked()
    card = page.locator(".record").filter(has_text=NUMBER)
    expect(card).to_have_count(1)
    expect(card.locator(".time")).to_have_text("19 декабря · 10:00–11:00")
    expect(card.locator(".price")).to_have_text(PRICE)
    expect(card.locator("dd")).to_have_text([booking_state, PAYMENT, refund_state])
    expect(card.locator("dd").last).to_have_attribute("data-tone", tone)
    assert state(page) == snapshot
    return card


def back_to_admin(page):
    follow_surface_link(page, page.get_by_role("link", name="Запись на корт"), "player")
    follow_surface_link(page, page.get_by_role("link", name="Запись в демо-расписании клуба"), "admin")


def open_tools(page):
    page.get_by_text("Демособытия оплаты и возврата", exact=True).click()


def verify(page, theme, *, touch, width, screenshots=None):
    query = urlencode({"theme": theme, "demoBooking": SLOT, "demoQuote": "v2", "demoFrom": "player"})
    page.goto(ui_url("player", "?" + query))
    follow_surface_link(page, page.get_by_role("link", name="Запись в демо-расписании клуба"), "admin")
    open_tools(page)
    paid = page.get_by_role("button", name="Отметить демооплату")
    refund = page.get_by_role("button", name="Получить демособытие возврата")
    expect(refund).to_be_disabled()
    before = state(page)
    assert event_probe(page, "refund") == "unavailable" and state(page) == before
    if touch:
        paid.tap()
    else:
        paid.press("Enter")
    expect(page.locator("#receipt-operation-status")).to_contain_text("Реальных списаний нет")
    expect(paid).to_be_disabled()
    expect(refund).to_be_disabled()
    expect(page.locator("#receipt-strip")).to_be_focused()
    after_payment = state(page)
    assert after_payment["reference"] == NUMBER and after_payment["price"] == 2100
    assert after_payment["paid"] is True and after_payment["refund"] == "none"
    assert event_probe(page, "refund") == "unavailable" and state(page) == after_payment
    expect(page.locator(f'[data-slot="{SLOT}"]')).to_contain_text("Оплачено")
    from_admin_to_account(page, booking_state="Подтверждена в демо", refund_state="Нет")
    back_to_admin(page)

    cancel = page.get_by_role("button", name="Отменить бронь", exact=True)
    cancel.press("Enter")
    dialog = page.get_by_role("dialog", name="Отмена демо-брони")
    expect(dialog.get_by_role("button", name="Назад")).to_be_focused()
    expect(dialog.locator("#operation-refund-preview")).to_contain_text("не считается исполненным")
    page.keyboard.press("Escape")
    expect(cancel).to_be_focused()
    assert state(page) == after_payment
    cancel.click()
    dialog.get_by_role("button", name="Подтвердить отмену").click()
    expect(dialog).to_be_hidden()
    expect(page.locator("#receipt-strip")).to_be_focused()
    expect(page.locator("#receipt-state")).to_have_text("Отменена в демо")
    expect(page.locator("#admin-refund-state")).to_have_text(PENDING)
    assert page.evaluate("id => MiGO.slots(id.slice(0, 10)).find(s => s.id === id).status", SLOT) == "free"
    expect(page.get_by_text(CONFIRMED, exact=True)).to_have_count(0)
    pending_snapshot = state(page)
    assert pending_snapshot["paid"] and pending_snapshot["refund"] == "requested"
    for field in ("reference", "source", "version", "price", "dayId", "courtId", "time", "end"):
        assert pending_snapshot[field] == before[field], field
    query = parse_qs(urlparse(page.url).query)
    assert query["demoPaid"] == query["demoCancel"] == ["1"]
    assert "demoRefund" not in query
    page.reload()
    assert state(page) == pending_snapshot
    expect(page.locator("#admin-refund-state")).to_have_text(PENDING)
    card = from_admin_to_account(page, booking_state="Отменена в демо", refund_state=PENDING)
    expect(page.get_by_text(CONFIRMED, exact=True)).to_have_count(0)
    if screenshots and width == 390:
        card.get_by_role("button").press("Enter")
        page.screenshot(path=screenshots / "refund-pending.png")
        page.keyboard.press("Escape")
        expect(card.get_by_role("button")).to_be_focused()

    back_to_admin(page)
    expect(page.locator("#admin-refund-state")).to_have_text(PENDING)
    open_tools(page)
    refund = page.get_by_role("button", name="Получить демособытие возврата")
    expect(refund).to_be_enabled()
    if touch:
        refund.tap()
    else:
        refund.press("Enter")
    expect(page.locator("#receipt-operation-status")).to_contain_text("Реального перевода не было")
    expect(page.locator("#admin-refund-state")).to_have_text(CONFIRMED)
    expect(refund).to_be_disabled()
    expect(page.locator("#receipt-strip")).to_be_focused()
    after_refund = state(page)
    assert after_refund["revision"] == pending_snapshot["revision"] + 1
    assert {k: v for k, v in after_refund.items() if k not in {"revision", "refund"}} == {
        k: v for k, v in pending_snapshot.items() if k not in {"revision", "refund"}
    }
    assert event_probe(page, "refund") == "unavailable" and state(page) == after_refund
    card = from_admin_to_account(page, booking_state="Отменена в демо", refund_state=CONFIRMED)
    assert page.evaluate("document.documentElement.scrollWidth <= innerWidth + 1")
    assert page.evaluate("matchMedia('(prefers-reduced-motion: reduce)').matches")
    if screenshots and width == 390:
        card.get_by_role("button").press("Enter")
        page.screenshot(path=screenshots / "refund-confirmed.png")


def verify_move_provenance(page, *, pay_first):
    original = {"demoBooking": SLOT, "demoFrom": "player", "demoQuote": "v2"}
    page.goto(ui_url("admin", "?" + urlencode(original)))
    if pay_first:
        open_tools(page)
        page.get_by_role("button", name="Отметить демооплату").click()

    page.get_by_role("button", name="Перенести", exact=True).click()
    dialog = page.get_by_role("dialog", name="Перенос демо-брони")
    dialog.get_by_role("combobox", name="Дата", exact=True).select_option("2026-12-20")
    dialog.get_by_role("combobox", name="Корт", exact=True).select_option("court-2")
    dialog.get_by_role("combobox", name="Время", exact=True).select_option(DESTINATION)
    dialog.get_by_role("button", name="Подтвердить перенос").click()
    expect(dialog).to_be_hidden()
    if not pay_first:
        open_tools(page)
        page.get_by_role("button", name="Отметить демооплату").click()
    snapshot = state(page)
    assert snapshot["paid"] is True and snapshot["revision"] == 3
    assert snapshot["reference"] == NUMBER and snapshot["id"] == DESTINATION

    def retry(revision):
        return page.evaluate(
            "([reference, revision, destination]) => MiGO.changeBooking(reference, revision, destination).outcome",
            [NUMBER, revision, DESTINATION],
        )

    real_revision = 2 if pay_first else 1
    wrong_revision = 1 if pay_first else 2
    # Проверяем до reload и после восстановления, а не только значение параметра в ссылке.
    assert retry(real_revision) == "repeat"
    assert retry(wrong_revision) == "stale"
    assert snapshot["moveFromRevision"] == real_revision
    query = parse_qs(urlparse(page.url).query)
    assert query["demoMoveAt"] == [str(real_revision)]
    assert state(page) == snapshot
    page.reload()
    assert state(page) == snapshot
    assert retry(real_revision) == "repeat"
    assert retry(wrong_revision) == "stale"
    assert state(page) == snapshot

    # Ссылка старого формата восстанавливает видимый снимок, но не доказывает порядок событий.
    legacy = {**original, "demoMove": DESTINATION, "demoPaid": "1"}
    page.goto(ui_url("admin", "?" + urlencode(legacy)))
    legacy_snapshot = state(page)
    assert legacy_snapshot == {**snapshot, "moveFromRevision": None}
    for unproven_revision in (1, 2, None):
        assert retry(unproven_revision) == "stale"
    assert state(page) == legacy_snapshot


def verify_invalid_refund_links(page):
    base = {"demoBooking": SLOT, "demoFrom": "player", "demoQuote": "v2"}
    cases = {
        "возврат без отмены": {**base, "demoPaid": "1", "demoRefund": "1"},
        "возврат без оплаты": {**base, "demoCancel": "1", "demoRefund": "1"},
        "неизвестное состояние возврата": {**base, "demoCancel": "1", "demoPaid": "1", "demoRefund": "plausible"},
        "дублированное подтверждение возврата": [
            *base.items(), ("demoCancel", "1"), ("demoPaid", "1"), ("demoRefund", "1"), ("demoRefund", "1"),
        ],
        "версия переноса без слота": {**base, "demoPaid": "1", "demoMoveAt": "1"},
        "перенос на второй версии без оплаты": {**base, "demoMove": DESTINATION, "demoMoveAt": "2"},
        "дублированная версия переноса": [
            *base.items(), ("demoPaid", "1"), ("demoMove", DESTINATION), ("demoMoveAt", "1"), ("demoMoveAt", "2"),
        ],
    }
    for name, case in cases.items():
        page.goto(ui_url("admin", "?" + urlencode(case)))
        assert state(page) is None, name
        expect(page.locator("#receipt-strip")).to_be_hidden()
    return len(cases)


def run(screenshots=None):
    with sync_playwright() as playwright:
        browser = playwright.chromium.launch()
        external, errors = [], []
        for theme, width, touch in (("court", 1440, False), ("night", 390, True), ("soft", 820, True)):
            context = browser.new_context(
                viewport={"width": width, "height": 900}, is_mobile=touch,
                has_touch=touch, reduced_motion="reduce",
            )
            context.route("http*://**/*", lambda route: route.abort())
            context.on("request", lambda req: external.append(req.url)
                       if urlparse(req.url).scheme in {"http", "https", "ws", "wss"} else None)
            page = context.new_page()
            page.on("pageerror", lambda error: errors.append(str(error)))
            verify(page, theme, touch=touch, width=width, screenshots=screenshots)
            if theme == "court":
                invalid_links = verify_invalid_refund_links(page)
                verify_move_provenance(page, pay_first=False)
                verify_move_provenance(page, pay_first=True)
            context.close()
        assert not external, external
        assert not errors, errors
        browser.close()
    print("Refund preview: three themes/desktop-touch flows, pending vs separate event, stable receipt, "
          "replay, reload both move/payment orders and legacy reload; "
          f"{invalid_links} invalid links, no network.")


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("--screenshots", type=Path)
    args = parser.parse_args()
    if args.screenshots:
        args.screenshots.mkdir(exist_ok=True, parents=True)
    run(args.screenshots)
