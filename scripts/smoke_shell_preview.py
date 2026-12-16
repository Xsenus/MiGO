"""Browser smoke of the built Next shell. No SDK, database, credentials or external requests."""
import argparse
from contextlib import contextmanager
import os
from pathlib import Path
import re
import subprocess
import tempfile
import time
from urllib.parse import urlsplit

from playwright.sync_api import expect, sync_playwright

ROOT = Path(__file__).resolve().parents[1]
WEB = ROOT / "src" / "web"


@contextmanager
def start_web():
    if not (WEB / ".next" / "BUILD_ID").is_file():
        raise RuntimeError("Сначала выполните npm --prefix src/web run build")
    with tempfile.TemporaryDirectory(prefix="migo-shell-") as directory:
        log = Path(directory) / "next.log"
        with log.open("wb") as output:
            process = subprocess.Popen(
                ["node", "node_modules/next/dist/bin/next", "start", "--hostname", "127.0.0.1", "--port", "0"],
                cwd=WEB, stdout=output, stderr=subprocess.STDOUT, stdin=subprocess.DEVNULL,
                env={**os.environ, "NEXT_TELEMETRY_DISABLED": "1", "MIGO_STAND_API_URL": ""},
            )
        try:
            deadline = time.monotonic() + 20
            while time.monotonic() < deadline:
                output = log.read_text(encoding="utf-8", errors="replace")
                local = re.search(r"\bLocal:\s*http://(?:127\.0\.0\.1|localhost):([1-9][0-9]*)\b", output)
                if process.poll() is None and local and "Ready" in output:
                    yield "http://127.0.0.1:" + local.group(1)
                    return
                if process.poll() is not None:
                    break
                time.sleep(.05)
            raise RuntimeError("Next не запустился на loopback:\n" + log.read_text(encoding="utf-8"))
        finally:
            if process.poll() is None:
                process.terminate()
                try:
                    process.wait(5)
                except subprocess.TimeoutExpired:
                    process.kill()
                    process.wait()


def run_case(browser, base, width, height, output):
    context = browser.new_context(viewport={"width": width, "height": height},
                                  is_mobile=width <= 390, has_touch=width <= 390,
                                  color_scheme="light", reduced_motion="reduce",
                                  service_workers="block")
    external = []

    def route_only_own_loopback(route):
        if urlsplit(route.request.url).scheme == "http" and urlsplit(route.request.url).netloc == urlsplit(base).netloc:
            route.continue_()
        else:
            external.append(route.request.url)
            route.abort()

    context.route("**/*", route_only_own_loopback)
    context.add_init_script("""
        for (const property of ["Telegram", "MAX", "WebApp"]) {
            Object.defineProperty(window, property, { get() { throw Error("Real Bridge must not be read"); } });
        }
    """)
    try:
        page = context.new_page()
        errors = []
        page.on("pageerror", lambda error: errors.append(str(error)))
        page.goto(base)
        page.get_by_role("link", name="Проверить оболочки").click()
        expect(page.get_by_role("heading", level=1, name="Оболочки MiGO")).to_be_visible()
        expect(page).to_have_title("MiGO · оболочки стенда")
        expect(page.get_by_text(str(height) + " пкс", exact=True)).to_be_visible()
        button = lambda name: page.get_by_role("button", name=name, exact=True)
        mode = page.get_by_role("status")
        opener = button("Открыть учебную карточку")
        card = page.get_by_role("heading", name="Учебная карточка")
        expect(button("Браузер")).to_have_attribute("aria-pressed", "true")
        expect(mode).to_contain_text("Браузер")
        assert page.evaluate("document.documentElement.scrollWidth === innerWidth")
        assert page.evaluate("matchMedia('(prefers-reduced-motion: reduce)').matches")
        for control in page.locator(".shell-action").all():
            box = control.bounding_box()
            assert box and box["height"] >= 44 and box["width"] >= 44, (width, box)
        if width == 390 and output:
            page.screenshot(path=output / "390-browser.png", full_page=True)

        button("Браузер").focus()
        page.keyboard.press("Tab")
        expect(button("Telegram")).to_be_focused()
        assert button("Telegram").evaluate("e => getComputedStyle(e).outlineStyle === 'solid'")
        page.keyboard.press("Enter")
        expect(mode).to_contain_text("Заглушка Telegram")
        expect(button("Telegram")).to_have_attribute("aria-pressed", "true")
        expect(page.get_by_text("680 пкс, нижний отступ 16 пкс")).to_be_visible()
        button("Проверить внешнее открытие").click()
        expect(mode).to_contain_text("Окно не открывалось")
        assert len(context.pages) == 1
        opener.focus()
        page.keyboard.press("Enter")
        expect(card).to_be_focused()
        button("Событие «Назад» в заглушке").click()
        expect(opener).to_be_focused()
        if width == 1440 and output:
            page.screenshot(path=output / "1440-telegram.png", full_page=True)

        opener.click()
        expect(card).to_be_focused()
        button("MAX").click()
        expect(mode).to_contain_text("Заглушка MAX")
        expect(button("Проверить внешнее открытие")).to_have_count(0)
        expect(card).to_be_visible()
        expect(button("Событие «Назад» в заглушке")).to_have_count(0)
        if width == 820 and output:
            page.screenshot(path=output / "820-max.png", full_page=True)
        button("Назад").click()
        expect(opener).to_be_focused()

        for unavailable in ("Нет Bridge", "Сбой Bridge"):
            button(unavailable).click()
            expect(mode).to_contain_text("Обычный браузер продолжает работать")
            expect(button("Проверить внешнее открытие")).to_have_count(0)
            opener.click()
            expect(card).to_be_focused()
            button("Назад").click()
            expect(opener).to_be_focused()
        if width == 390 and output:
            page.screenshot(path=output / "390-fallback.png", full_page=True)
        assert page.evaluate("document.documentElement.scrollWidth === innerWidth")

        page.get_by_role("link", name="На главную стенда").click()
        expect(page.get_by_role("heading", level=1, name="Внутренний стенд")).to_be_visible()
        expect(page).to_have_title("MiGO · внутренний стенд")
        page.get_by_role("link", name="Проверить оболочки").click()
        expect(button("Браузер")).to_have_attribute("aria-pressed", "true")
        expect(opener).to_be_visible()
        expect(mode).not_to_contain_text("Заглушка недоступна")
        page.emulate_media(color_scheme="dark")
        expect(page.get_by_text("Тёмная", exact=True)).to_be_visible()
        page.reload()
        expect(button("Браузер")).to_have_attribute("aria-pressed", "true")
        expect(opener).to_be_visible()
        assert not errors and not external, (width, errors, external)
    finally:
        context.close()


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--browser", choices=("chromium", "webkit"), default="chromium")
    parser.add_argument("--executable", type=Path)
    parser.add_argument("--screenshots", type=Path)
    args = parser.parse_args()
    if args.screenshots:
        args.screenshots.mkdir(exist_ok=True, parents=True)
    with start_web() as base, sync_playwright() as playwright:
        options = {}
        if args.executable:
            options["executable_path"] = str(args.executable)
        browser = getattr(playwright, args.browser).launch(**options)
        try:
            for width, height in ((320, 720), (390, 844), (820, 960), (1440, 900)):
                run_case(browser, base, width, height, args.screenshots)
                print(args.browser, str(width) + "x" + str(height), "browser, Telegram, MAX, absent/error, focus, reload, no external requests")
        finally:
            browser.close()


if __name__ == "__main__":
    main()
