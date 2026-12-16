"""MIGO-D02: конфликт переноса, повтор, отмена, отказ календаря и история."""
import argparse
import re
from pathlib import Path
from urllib.parse import urlencode, urlparse

from playwright.sync_api import expect, sync_playwright

from smoke_product_preview import follow_surface_link, ui_url

ORIGINAL = "2026-12-19/court-1/10:00"
UNAVAILABLE_NOW = "2026-12-20/court-2/10:00"
DESTINATION = "2026-12-20/court-2/11:00"
REFERENCE = "MG-19-1-1000"
PRICE = "2 100 ₽"


def state_of(page, slot):
    return page.evaluate(
        "id => MiGO.slots(id.slice(0, 10)).find(slot => slot.id === id).status", slot
    )


def assert_selected_calendar(page, *, date="2026-12-19", view):
    expect(page.locator("#filter")).to_have_value("unpaid")
    expect(page.locator("[data-day][aria-pressed=true]")).to_have_attribute("data-day", date)
    expect(page.locator("[data-view][aria-pressed=true]")).to_have_attribute("data-view", view)


def assert_focus_and_layout(page):
    assert page.evaluate("document.documentElement.scrollWidth <= innerWidth + 1")
    assert page.evaluate("matchMedia('(prefers-reduced-motion: reduce)').matches")
    assert page.evaluate("getComputedStyle(document.querySelector('#booking-operation')).animationName") == "none"


def fixture_action(page, revision, target):
    return page.evaluate(
        "([number, revision, target]) => MiGO.changeBooking(number, revision, target).outcome",
        [REFERENCE, revision, target],
    )


def run_path(page, theme, *, touch, screenshots):
    # Календарь получает снимок ровно так же, как при переходе с квитанции игрока.
    query = urlencode({"demoBooking": ORIGINAL, "demoQuote": "v2", "demoFrom": "player", "theme": theme})
    page.goto(ui_url("player", "?" + query))
    follow_surface_link(page, page.get_by_role("link", name="Запись в демо-расписании клуба"), "admin")
    view = "list" if page.viewport_size["width"] < 700 or theme == "court" else "grid"
    working_day = "2026-12-21"  # Не день исходной записи и не день назначения.
    expect(page.locator("html")).to_have_attribute("data-theme", theme)
    expect(page.locator("#receipt-reference")).to_have_text(REFERENCE)
    expect(page.locator("#receipt-summary")).to_contain_text(PRICE)
    filter_box = page.get_by_role("combobox", name="Состояние слотов")
    filter_box.click()
    page.get_by_role("option", name="Без оплаты", exact=False).click()
    page.locator(f'[data-view="{view}"]').click()
    page.locator(f'[data-day="{working_day}"]').click()
    assert_selected_calendar(page, date=working_day, view=view)
    assert state_of(page, ORIGINAL) == "booked"
    original_record = page.evaluate("MiGO.receipt()")

    move = page.get_by_role("button", name="Перенести", exact=True)
    cancel = page.get_by_role("button", name="Отменить бронь", exact=True)
    page.get_by_text("Демонстрация сбоя", exact=True).click()
    page.get_by_role("button", name="Показать сбой календаря").click()
    expect(page.locator("#board-count")).to_contain_text("Расписание не загрузилось")
    expect(page.locator("#board")).not_to_be_visible()
    expect(move).to_be_disabled()
    expect(cancel).to_be_disabled()
    assert_selected_calendar(page, date=working_day, view=view)
    assert page.evaluate("MiGO.receipt()") == original_record
    retry = page.get_by_role("button", name="Повторить загрузку")
    expect(retry).to_be_focused()
    if screenshots and touch and theme == "court":
        page.screenshot(path=screenshots / "calendar-retry.png", full_page=True)
    retry.press("Enter")
    expect(page.locator("#board")).to_be_visible()
    expect(retry).to_be_hidden()
    expect(page.locator("#schedule")).to_be_focused()
    assert_selected_calendar(page, date=working_day, view=view)
    assert state_of(page, ORIGINAL) == "booked"
    expect(page.locator(".slot").first).to_have_attribute("data-slot", re.compile(r"^" + working_day + r"/"))

    if touch:
        move.tap()
    else:
        move.press("Enter")
    transfer = page.get_by_role("dialog", name="Перенос демо-брони")
    expect(transfer).to_be_visible()
    expect(transfer.get_by_role("button", name="Назад")).to_be_focused()
    confirm = transfer.get_by_role("button", name="Подтвердить перенос")
    expect(confirm).to_be_disabled()
    expect(transfer.locator("#operation-current")).to_contain_text(PRICE)
    assert_focus_and_layout(page)
    page.keyboard.press("Escape")
    expect(transfer).to_be_hidden()
    expect(move).to_be_focused()
    assert page.evaluate("MiGO.receipt()") == original_record

    move.click()
    target_day = transfer.get_by_role("combobox", name="Дата", exact=True)
    target_court = transfer.get_by_role("combobox", name="Корт", exact=True)
    target_slot = transfer.get_by_role("combobox", name="Время", exact=True)
    target_day.select_option("2026-12-20")
    target_court.select_option("court-2")
    target_slot.select_option(UNAVAILABLE_NOW)
    expect(confirm).to_be_enabled()
    transfer.get_by_role("checkbox", name="Показать конфликт в момент переноса").check()
    confirm.click()
    expect(transfer).to_be_visible()
    expect(transfer.get_by_role("status")).to_contain_text("Прежняя бронь сохранена")
    expect(target_slot).to_be_focused()
    expect(target_slot).to_have_value(UNAVAILABLE_NOW)
    expect(target_day).to_have_value("2026-12-20")
    expect(target_court).to_have_value("court-2")
    expect(confirm).to_be_disabled()
    assert page.evaluate("MiGO.receipt()") == original_record
    assert state_of(page, ORIGINAL) == "booked"
    assert state_of(page, UNAVAILABLE_NOW) == "free"  # Имитация конфликта не создаёт чужую бронь.
    assert_selected_calendar(page, date=working_day, view=view)
    if screenshots and touch and theme == "court":
        page.screenshot(path=screenshots / "transfer-conflict.png")

    target_slot.select_option(DESTINATION)
    confirm.click()
    expect(transfer).to_be_hidden()
    expect(page.locator("#receipt-strip")).to_be_focused()
    expect(page.locator("#receipt-reference")).to_have_text(REFERENCE)
    expect(page.locator("#receipt-summary")).to_contain_text(f"20 декабря · 11:00–12:00 · Корт 2 · {PRICE}")
    expect(page.locator("#receipt-state")).to_have_text("Перенесена · Не оплачено")
    expect(move).to_be_hidden()
    assert_selected_calendar(page, date=working_day, view=view)
    assert state_of(page, ORIGINAL) == "free"
    assert state_of(page, DESTINATION) == "booked"
    moved_record = page.evaluate("MiGO.receipt()")
    assert moved_record["revision"] == 2 and moved_record["reference"] == REFERENCE and moved_record["price"] == 2100
    assert fixture_action(page, 1, DESTINATION) == "repeat"
    assert fixture_action(page, 1, UNAVAILABLE_NOW) == "stale"
    assert page.evaluate("MiGO.receipt()") == moved_record

    page.locator('[data-day="2026-12-20"]').click()
    expect(page.locator(f'[data-slot="{DESTINATION}"]')).to_have_attribute("data-status", "booked")
    assert_selected_calendar(page, date="2026-12-20", view=view)
    cancel.click()
    cancellation = page.get_by_role("dialog", name="Отмена демо-брони")
    expect(cancellation).to_be_visible()
    expect(cancellation.get_by_role("button", name="Назад")).to_be_focused()
    # Оба close отложены: проверяем фокус после доставки обоих, а не между ними.
    cancellation.evaluate("""dialog => {
        window.cancelCloseCount = 0;
        dialog.addEventListener('close', function count() {
            if (++window.cancelCloseCount === 2) dialog.removeEventListener('close', count);
        });
        dialog.querySelector('#operation-close').click();
        document.querySelector('#cancel-booking').click();
        dialog.querySelector('#operation-close').click();
    }""")
    page.wait_for_function("window.cancelCloseCount === 2")
    expect(cancellation).to_be_hidden()
    expect(cancel).to_be_focused()
    assert state_of(page, DESTINATION) == "booked"
    assert page.evaluate("MiGO.receipt()") == moved_record

    if touch:
        cancel.tap()
    else:
        cancel.press("Enter")
    # В рамках одного browser task ставим старое событие close в очередь и сразу открываем новое окно.
    cancellation.evaluate("""dialog => {
        dialog.querySelector('#operation-close').click();
        document.querySelector('#cancel-booking').click();
    }""")
    expect(cancellation).to_be_visible()
    cancellation.get_by_role("button", name="Подтвердить отмену").click()
    expect(cancellation).to_be_hidden()
    expect(page.locator("#receipt-strip")).to_be_focused()
    expect(page.locator("#receipt-state")).to_have_text("Отменена · Не оплачено, возврат не нужен")
    assert_selected_calendar(page, date="2026-12-20", view=view)
    assert state_of(page, ORIGINAL) == state_of(page, DESTINATION) == "free"
    cancelled_record = page.evaluate("MiGO.receipt()")
    assert cancelled_record["revision"] == 3 and cancelled_record["id"] == DESTINATION
    assert fixture_action(page, 2, None) == "repeat"
    assert fixture_action(page, 1, None) == "stale"
    assert page.evaluate("MiGO.receipt()") == cancelled_record

    page.reload()
    assert page.evaluate("MiGO.receipt()") == cancelled_record
    follow_surface_link(page, page.get_by_role("link", name="Для игрока").first, "player")
    expect(page.locator("#receipt-title")).to_have_text("Запись отменена в демо")
    expect(page.locator("#receipt-reference")).to_have_text(REFERENCE)
    follow_surface_link(page, page.get_by_role("link", name="Открыть мои брони"), "account")
    expect(page.get_by_role("radio", name="История")).to_be_checked()
    archived = page.locator(".record").filter(has_text=REFERENCE)
    expect(archived).to_have_count(1)
    expect(archived.locator(".time")).to_have_text("20 декабря · 11:00–12:00")
    expect(archived.locator(".price")).to_have_text(PRICE)
    expect(archived.locator("dd")).to_have_text(["Отменена в демо", "Не оплачено", "Нет"])
    archived.get_by_role("button").click()
    expect(page.get_by_role("dialog").locator("dd").last).to_have_text("Не выпущен")
    if screenshots and touch and theme == "court":
        page.screenshot(path=screenshots / "cancelled-in-history.png")


def check_bad_handoffs(page):
    original = {"demoBooking": ORIGINAL, "demoFrom": "admin", "demoQuote": "v1"}
    checks = [
        {**original, "demoMove": ORIGINAL},
        {**original, "demoMove": "2026-12-19/court-1/11:00"},
        {**original, "demoCancel": "true"},
        list(original.items()) + [("demoMove", DESTINATION), ("demoMove", DESTINATION)],
    ]
    for query in checks:
        page.goto(ui_url("admin", "?" + urlencode(query)))
        assert page.evaluate("MiGO.receipt()") is None
        expect(page.locator("#receipt-strip")).to_be_hidden()


def run(screenshots=None):
    with sync_playwright() as p:
        browser = p.chromium.launch()
        network, errors = [], []
        for theme, width, touch in (("court", 1440, False), ("court", 390, True), ("night", 820, True), ("soft", 1440, False)):
            context = browser.new_context(
                viewport={"width": width, "height": 900}, reduced_motion="reduce",
                has_touch=touch, is_mobile=touch,
            )
            context.route("http*://**/*", lambda route: route.abort())
            context.on("request", lambda req: network.append(req.url)
                       if urlparse(req.url).scheme in {"http", "https", "ws", "wss"} else None)
            page = context.new_page()
            page.on("pageerror", lambda error: errors.append(str(error)))
            run_path(page, theme, touch=touch, screenshots=screenshots)
            if width == 1440 and theme == "court":
                check_bad_handoffs(page)
            context.close()
        assert not network, network
        assert not errors, errors
        browser.close()
    print("Operations: four mobile/tablet/desktop journeys, failure and Retry, preserved state on conflict, revision replay, cancellation and history; no network.")


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("--screenshots", type=Path)
    args = parser.parse_args()
    if args.screenshots:
        args.screenshots.mkdir(exist_ok=True, parents=True)
    run(args.screenshots)
