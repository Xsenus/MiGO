"""Optional Playwright smoke for the offline component catalogue (no network)."""
from pathlib import Path
from playwright.sync_api import expect, sync_playwright

ROOT = Path(__file__).resolve().parents[1]
URL = (ROOT / "docs/component-lab/index.html").as_uri()
MODES = {"auto": 1440, "phone": 320, "tablet": 820, "desktop": 1440, "telegram": 390, "max": 430}
THEMES = {"court": "Club Court", "night": "Urban Night", "soft": "Soft Arena"}

def setup_select(page, selector, value):
    page.locator(selector).evaluate("""(el, value) => {
      el.value=value; el.dispatchEvent(new Event("change",{bubbles:true}));
    }""", value)


# Mutate the real suggestion source, not a copied list of view models. Keep a second
# match at the next index: a deleted row must never silently select its neighbour.
PICKER_MUTATION = """async (field, [mutation, action, timing]) => {
    const source = document.querySelector("#sample-combobox datalist");
    const list = document.getElementById(field.getAttribute("aria-controls"));
    const draft = "QA-", old = "QA-old", renamed = "QA-new";
    const option = new Option(old, old), neighbour = new Option("QA-next", "QA-next");
    const required = field.required;
    const events = [];
    const record = e => events.push(e.type);
    const key = value => field.dispatchEvent(new KeyboardEvent("keydown", {
        key: value, bubbles: true, cancelable: true
    }));
    const replacement = source.cloneNode(false);
    replacement.append(new Option(renamed, renamed));
    source.append(option, neighbour);
    try {
        field.focus();
        field.value = draft;
        field.dispatchEvent(new Event("input", {bubbles: true}));
        const row = document.getElementById(field.getAttribute("aria-activedescendant"));
        if (!row || row.textContent.trim() !== old || field.getAttribute("aria-expanded") !== "true")
            throw new Error("Missing active QA suggestion");
        field.addEventListener("input", record);
        field.addEventListener("change", record);
        if (mutation === "replace") source.replaceWith(replacement);
        if (mutation === "remove") option.remove();
        if (mutation === "disable") option.disabled = true;
        if (mutation === "rename") { option.value = renamed; option.text = renamed; }
        // Check the stale snapshot both before and after the observer's delivery.
        if (timing === "refresh-before") window.MiGOPickers.refresh(field);
        if (timing.endsWith("after")) await Promise.resolve();
        if (timing === "attribute-after") {
            field.required = !required;
            await Promise.resolve();
        }
        if (timing.startsWith("input-")) {
            field.dispatchEvent(new Event("input", {bubbles: true}));
            // Only the input deliberately sent above is allowed, not an extra
            // input or change emitted by the picker while reconciling its source.
            if (events.length !== 1 || events[0] !== "input")
                throw new Error("Unexpected input/change during reconciliation: " + events);
            events.length = 0;
            await Promise.resolve();
        }
        if (timing.startsWith("composition-")) {
            field.dispatchEvent(new CompositionEvent("compositionend", {
                data: draft, bubbles: true
            }));
            await Promise.resolve();
        }
        const rows = [...list.querySelectorAll('[role="option"]')];
        const shown = rows.find(r => r.textContent.trim() === old);
        const refreshed = mutation === "disable" ? shown?.getAttribute("aria-disabled") === "true"
            : !shown && (!["rename", "replace"].includes(mutation) || rows.some(r => r.textContent.trim() === renamed));
        const noReplacement = !field.hasAttribute("aria-activedescendant");
        if (action === "enter") key("Enter"); else row.click();
        await Promise.resolve();
        const result = [field.value, document.activeElement === field, events.slice(),
                        timing === "before" || (refreshed && noReplacement)];
        if (mutation === "replace") {
            if (events.length || field.value !== draft) return result;
            if (field.getAttribute("aria-expanded") !== "true") field.click();
            key("ArrowDown");
            key("Enter");
            if (field.value !== renamed || events.join(",") !== "input,change")
                throw new Error("Cannot explicitly select the new source");
        }
        return result;
    } finally {
        field.removeEventListener("input", record);
        field.removeEventListener("change", record);
        key("Escape");
        field.required = required;
        option.remove();
        neighbour.remove();
        if (replacement.isConnected) replacement.replaceWith(source);
    }
}"""


def check_live_datalist(page, mode, theme):
    field = page.locator("#sample-combobox input")
    field.scroll_into_view_if_needed()
    for mutation in ("replace", "remove", "disable", "rename"):
        for action in ("enter", "click"):
            for timing in ("before", "after", "refresh-before", "attribute-after",
                           "input-before", "input-after", "composition-before", "composition-after"):
                actual = field.evaluate(PICKER_MUTATION, [mutation, action, timing])
                assert actual == ["QA-", True, [], True], (mode, theme, mutation, action, timing, actual)

    # Real pointer/keyboard controls: accepting a live suggestion still works, free
    # input does not require a suggestion, and a readonly field cannot reopen.
    field.fill("Тренер")
    page.get_by_role("option", name="Тренер А", exact=True).click()
    expect(field).to_have_value("Тренер А")
    expect(field).to_be_focused()
    field.fill("нер Б")
    field.press("Enter")
    expect(field).to_have_value("Тренер Б")
    # A genuine IME change must still permit applying the newly queried suggestion.
    field.fill("Свободный ввод QA")
    field.evaluate("""el => {
        el.value = "нер Б";
        el.dispatchEvent(new InputEvent("input", {bubbles: true, isComposing: true}));
        el.dispatchEvent(new CompositionEvent("compositionend", {data: "нер Б", bubbles: true}));
    }""")
    field.press("Enter")
    expect(field).to_have_value("Тренер Б")
    field.fill("Свободный ввод QA")
    field.press("Enter")
    expect(field).to_have_value("Свободный ввод QA")
    field.evaluate("el => { el.readOnly = true; }")
    try:
        field.click()
        field.press("ArrowDown")
        expect(field).to_have_attribute("aria-expanded", "false")
        expect(field).to_have_value("Свободный ввод QA")
    finally:
        field.evaluate("el => { el.readOnly = false; }")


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
        setup_select(page, "#mode", mode)
        for theme, name in THEMES.items():
            setup_select(page, "#theme", theme)
            expect(page.get_by_role("heading", name=name, exact=True)).to_be_visible()
            expect(page.locator(".specimen:not([hidden])")).to_have_count(50)
            assert page.evaluate("document.documentElement.scrollWidth <= window.innerWidth"), (mode, theme)
            # Audit every specimen, not just the page viewport. Tables may scroll inside their own wrapper.
            rhythm = page.locator(".example").evaluate_all("""boxes => boxes.map(e => {
                const c=getComputedStyle(e);
                const outer=e.getBoundingClientRect();
                const children=[...e.children].filter(x => x.getBoundingClientRect().height && x.getBoundingClientRect().width)
                  .map(x=>x.getBoundingClientRect());
                return [e.parentElement.id,parseFloat(c.paddingTop),parseFloat(c.rowGap),e.scrollWidth-e.clientWidth,
                    children.some((r,i)=>i && r.top>=children[i-1].top+1 && r.top-children[i-1].bottom<5),
                    outer.width];
              })""")
            assert len(rhythm) == 50
            assert all(row[1]>=12 and row[2]>=8 and row[3]<=2 and not row[4] and row[5]>0 for row in rhythm), (
                mode, theme, [row for row in rhythm if row[1]<12 or row[2]<8 or row[3]>2 or row[4] or row[5]<=0]
            )
            for state in ("loading", "empty", "error", "offline", "readonly", "disabled", "success"):
                setup_select(page, "#state", state)
                expect(page.locator("#state-preview")).to_be_visible()
                expect(page.locator("#state-preview")).to_have_attribute("data-state", state)
            setup_select(page, "#state", "default")
            expect(page.locator("#state-preview")).to_be_hidden()
            check_live_datalist(page, mode, theme)
            # Spoken names must include the same date the user sees.
            dates = page.locator('.mp-trigger[role="button"], #sample-calendar-grid [data-day]')
            assert dates.count() >= 11
            assert dates.evaluate_all("""items => items.every(item =>
                item.getAttribute("aria-label")?.includes(item.textContent.trim()))"""), (mode, theme)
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
    # Visible interactions, not just programmatic setup: menu/combobox/calendar/feedback in three themes.
    for theme, name in THEMES.items():
        setup_select(page, "#theme", theme)
        setup_select(page, "#mode", "phone")
        page.set_viewport_size({"width": 320, "height": 680})
        select = page.locator("#sample-select .mp-trigger")
        select.click()
        expect(page.get_by_role("option", name="Тренировка с тренером", exact=True)).to_be_visible()
        select.press("ArrowDown")
        select.press("Enter")
        expect(page.locator("#sample-select select")).to_have_value("Тренировка с тренером")
        expect(select).to_be_focused()
        combo = page.locator("#sample-combobox input")
        combo.fill("Б")
        expect(page.get_by_role("option", name="Тренер Б", exact=True)).to_be_visible()
        combo.press("ArrowDown")
        combo.press("Enter")
        expect(combo).to_have_value("Тренер Б")
        combo.fill("zzzz")
        expect(page.locator(".mp-popup").filter(has_text="Ничего")).to_be_visible()
        combo.press("Escape")
        date = page.locator("#sample-date .mp-trigger[aria-haspopup=dialog]")
        date.click()
        expect(page.locator(".mp-calendar[open]")).to_be_visible()
        popup = page.locator(".mp-calendar[open]")
        assert popup.evaluate("(el) => { const r=el.getBoundingClientRect(); return r.left>=0&&r.right<=innerWidth+1&&r.top>=0&&r.bottom<=innerHeight+1; }")
        popup.locator('[data-date="2026-10-14"]').click()
        expect(page.locator("#sample-date input[type=date]")).to_have_value("2026-10-14")
        expect(date).to_be_focused()
        note = page.locator("#bad-mail")
        mail = page.locator("[data-demo-email]")
        mail.fill("player@example.com")
        expect(note).to_have_attribute("data-kind","success")
        mail.fill("player")
        expect(mail).to_have_attribute("aria-invalid","true")
        page.locator('[data-notice="error"]').click()
        expect(page.locator("[data-notice-demo]")).to_contain_text("Не удалось загрузить")
        page.locator('[data-demo-toast="error"]').click()
        expect(page.get_by_text("Не удалось сохранить бронь",exact=True)).to_be_visible()
        toast_close = page.get_by_role("button", name="Закрыть уведомление",exact=True)
        expect(toast_close).to_be_visible()
        open_again = page.locator("#sample-combobox input")
        open_again.fill("Тренер")
        expect(page.get_by_role("option",name="Тренер А",exact=True)).to_be_visible()
        expect(page.locator(".ui-toast-region")).to_be_hidden()
        open_again.press("Escape")
        expect(page.get_by_text("Не удалось сохранить бронь",exact=True)).to_be_visible()
        toast_close.click()
    # Range validation retains both values and binds actionable error to the ending field.
    end = page.locator("[data-end]")
    end.evaluate("""el => {
        el.value="2026-10-10"; el.dispatchEvent(new Event("change",{bubbles:true}));
    }""")
    expect(end).to_have_attribute("aria-invalid","true")
    expect(end).to_have_attribute("aria-describedby","range-date-note")
    expect(page.locator("[data-start]")).to_have_value("2026-10-12")
    expect(page.locator("#range-date-note")).to_contain_text("Конец раньше начала")
    assert not errors, errors
    assert not outgoing, outgoing
    browser.close()
print("Component lab: 50 samples in 18 theme/mode pairs, 126 state switches, filtering, pagination, 50x18 spacing checks, mixed checkbox, dialog focus and themed popups passed.")
