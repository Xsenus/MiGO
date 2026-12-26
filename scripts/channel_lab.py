"""Interactive test client for one disposable LocalClub. No external channels."""
from contextlib import contextmanager
from copy import copy
from datetime import datetime
from http.client import HTTPException
import json
import os
from pathlib import Path
from queue import Empty, SimpleQueue
import re
import sys
from tempfile import TemporaryDirectory
from threading import Thread
from uuid import UUID

from check_club_staff import staff_client
from check_local_club import Club
from check_recovery_approvals import TestChannels

ROLES = {"owner": "Владелец", "admin": "Администратор", "coach": "Тренер", "finance": "Финансы"}
CHANNELS = {"1": "Max", "2": "Telegram"}
ACTIONS = {"1": "Привязать профиль", "2": "Подтвердить восстановление в кабинете",
           "3": "Подтвердить вход", "4": "Восстановить код после выхода"}
RECOVERY = "/staff/recovery/client"
LOGIN = "/staff/channel/client"


def expect_fields(reply, *names):
    if not isinstance(reply, dict) or set(reply) != set(names):
        raise ValueError("Unexpected response fields")


def preview(reply, *extra):
    expect_fields(reply, "request", "expires", *extra)
    request = reply["request"]
    if not isinstance(request, str) or str(UUID(request)) != request:
        raise ValueError("Invalid request number")
    for key in ("expires", "notBefore"):
        if key in reply:
            value = reply[key]
            if not isinstance(value, str) or datetime.fromisoformat(value).tzinfo is None:
                raise ValueError("Invalid response time")


def accepted(reply, key):
    expect_fields(reply, key)
    if reply[key] is not True:
        raise ValueError("Unconfirmed decision")


def directory(rows):
    # Match the order of role assignments in enrollment(), including shared codes.
    return [(role, name) for roles, _, name in rows
            for role in ((roles,) if isinstance(roles, str) else roles)]


def operate(post, client, people, ask, show, reveal):
    """One explicit decision. Only reveal() can display a replacement code."""
    for key, title in ACTIONS.items():
        show(f"{key} — {title}")
    action = ask("Действие (0 — завершить стенд) > ").strip()
    if action == "0":
        return False
    if action not in ACTIONS:
        show("Выберите пункт меню.")
        return True
    if action == "4" and reveal is None:
        show("Выдача кода доступна только в интерактивном терминале.")
        return True
    provider = CHANNELS.get(ask("1 — MAX, 2 — Telegram > ").strip())
    if not provider:
        show("Канал не выбран.")
        return True
    for i, (role, name) in enumerate(people, 1):
        show(f"{i} — {name} · {ROLES[role]}")
    value = ask("Номер учебного профиля > ").strip()
    if value not in {str(i) for i in range(1, len(people) + 1)}:
        show("Профиль не выбран.")
        return True
    person = int(value)
    actor, name = people[person - 1]
    if action in ("1", "2"):
        value = ask("Номер запроса из кабинета > ").strip()
        try:
            if str(UUID(value)) != value:
                raise ValueError
        except ValueError:
            show("Скопируйте номер запроса целиком из кабинета.")
            return True
    elif action == "3":
        value = ask("Восемь цифр из окна входа > ").strip()
        if not re.fullmatch(r"[0-9]{4} ?[0-9]{4}", value):
            show("Нужны восемь цифр из окна входа.")
            return True
        value = value.replace(" ", "")
    show(f"{ACTIONS[action]} · {'MAX' if provider == 'Max' else provider} · {name} · {ROLES[actor]}")
    if ask("Введите «да», чтобы продолжить > ").strip().casefold() != "да":
        show("Отменено.")
        return True
    if action == "4":
        recover(post, client, provider, person, ask, show, reveal)
        return True
    if action == "3":
        fields = dict(provider=provider, actor=actor, number=value)
        step = post(LOGIN, dict(fields, action="start"))
        preview(step, "notBefore")
        launch = client.launch(provider, step, person, "signin_")
        result = post(LOGIN, dict(fields, **launch, action="approve", confirmed=True))
    else:
        path, purpose = ("/staff/links/approve", "") if action == "1" else ("/staff/recovery/approve", "recover_")
        result = post(path, client.link(provider, value, person, purpose=purpose))
    accepted(result, "accepted")
    show("Подтверждение принято. Проверьте результат в исходном окне браузера.")
    return True


def recover(post, client, provider, person, ask, show, reveal):
    first = post(RECOVERY, dict(action="start", provider=provider))
    preview(first)
    proof = client.launch(provider, first, person, "recover_view_")
    review, ticket = post(RECOVERY, dict(action="review", **proof))
    preview(review, "notBefore", "members")
    members = review["members"]
    if not isinstance(members, list) or not members or review["request"] == first["request"]:
        raise ValueError("Invalid recovery preview")
    seen = set()
    for member in members:
        expect_fields(member, "role", "enabled")
        role = member["role"]
        if (not isinstance(role, str) or role not in ROLES or role in seen
                or not isinstance(member["enabled"], bool)):
            raise ValueError("Invalid recovery role")
        seen.add(role)
    for member in members:
        show(ROLES[member["role"]] + (" · доступ открыт" if member["enabled"] else " · доступ приостановлен"))
    show("Старый код перестанет действовать. Все сеансы этих ролей завершатся. Занятия и графики сохранятся.")
    if ask("Введите «заменить», чтобы получить новый код один раз > ").strip().casefold() != "заменить":
        reply = post(RECOVERY, dict(action="cancel", request=review["request"]), recovery=ticket)
        accepted(reply, "cancelled")
        show("Отменено. Код не изменился.")
        return
    launch = client.launch(provider, review, person, "recover_new_")
    issued = post(RECOVERY, dict(action="replace", confirmed=True, **launch), recovery=ticket)
    expect_fields(issued, "code")
    if not isinstance(issued["code"], str) or not re.fullmatch(r"[0-9a-f]{24}", issued["code"]):
        raise ValueError("Unexpected replacement response")
    reveal(issued["code"])


@contextmanager
def monitored_input(api_poll, web_poll):
    requests, replies = SimpleQueue(), SimpleQueue()

    def read():
        # One reader keeps prefetched lines across prompts. It owns a duplicate
        # so a blocked read cannot hold sys.stdin's lock at interpreter shutdown.
        try:
            with os.fdopen(os.dup(sys.stdin.fileno()), encoding=sys.stdin.encoding, errors=sys.stdin.errors) as stream:
                while requests.get():
                    line = stream.readline()
                    replies.put(line)
                    if not line:
                        return
        except (OSError, ValueError):
            replies.put(None)

    def check():
        for label, poll in (("API", api_poll), ("веб-сервер", web_poll)):
            if poll() is not None:
                raise SystemExit(f"Учебный клуб остановлен. Завершился процесс {label}.")

    def ask(prompt):
        check()
        print(prompt, end="", flush=True)
        requests.put(True)
        while True:
            try:
                line = replies.get(timeout=0.25)
            except Empty:
                check()
                continue
            check()
            if line is None:
                raise SystemExit("Учебный клуб остановлен. Ошибка чтения из терминала.")
            if not line:
                raise EOFError
            return line.rstrip("\r\n")

    reader = Thread(target=read, daemon=True)
    reader.start()
    try:
        yield ask
    finally:
        requests.put(False)
        # A dead service must not leave the main thread waiting for Enter.
        reader.join(timeout=0.25)


def console(api_port, key, client, people, ask):
    post, _ = staff_client(Club(api_port, key), [])
    reveal = None
    if sys.stdin.isatty() and sys.stdout.isatty():
        def reveal(code):
            print("Новый учебный код (не передавайте его в чат или журнал)\n" + code)
    while True:
        try:
            if not operate(post, client, people, ask, print, reveal):
                return
        except EOFError:
            return
        except (AssertionError, ValueError, HTTPException, OSError):
            # Never include the request, private headers or response in the diagnostic.
            print("Нет подтверждения результата. Проверьте профиль, канал, настройки и срок запроса.")
            print("Перед повтором проверьте состояние в кабинете. При потере кода обратитесь к владельцу.")


def run_lab(run, options, clean, root, web_server, port, staff_roster):
    args = copy(options)
    args.port = port
    args.channel_links = True
    args.staff_roster = root / "tests/club-web/linked-roster.json"
    people = directory(staff_roster(json.loads(args.staff_roster.read_text(encoding="utf-8"))))
    client = TestChannels()

    def verify(api_port, key, api_poll):
        url = f"http://127.0.0.1:{port}/club/staff"
        with web_server(clean, "staff", True, key, api_port, port, url) as web:
            print(f"Учебный клуб · {url}\nФайл начальных кодов · {args.staff_codes}")
            print("Только вымышленные профили. Для входа и восстановления через канал нужно разрешение владельца.")
            with monitored_input(api_poll, web.poll) as ask:
                console(api_port, key, client, people, ask)

    with TemporaryDirectory(prefix="migo-channel-lab-") as temp:
        if Path(temp).resolve().is_relative_to(root):
            raise ValueError("Use a private temporary directory outside the repository")
        args.staff_codes = Path(temp) / "staff.txt"
        run(args, clean, temp, recovery_fixture=client.configure, verify=verify)
