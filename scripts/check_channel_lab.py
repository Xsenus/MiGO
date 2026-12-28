"""Exercise the same interactive decisions against a disposable PostgreSQL club."""
from copy import copy
import json
from pathlib import Path
from tempfile import TemporaryDirectory
from uuid import uuid4

from channel_lab import directory, operate
from check_club_staff import staff_client
from check_club_upgrade import credentials
from check_local_club import Club, require
from check_recovery_approvals import TestChannels


def check_lab(run, options, clean, root, staff_roster):
    args = copy(options)
    args.channel_links = True
    args.staff_roster = root / "tests/club-web/linked-roster.json"
    people = directory(staff_roster(json.loads(args.staff_roster.read_text(encoding="utf-8"))))
    require([role for role, _ in people[8:]] == ["coach", "finance"], "Wrong shared profile")
    client = TestChannels()

    def verify(port, key):
        codes = credentials(args.staff_codes)
        post, login = staff_client(Club(port, key), codes)
        owner = login(0)
        personal = codes[8]
        signin = dict(action="login", assignment="coach")
        recovery = "/staff/recovery"
        post(recovery, dict(action="save", actor="owner", allowed=True, revision=1, code=codes[0]), owner)
        post("/staff/channel/settings", dict(action="save", revision=1,
             rules=["Max/coach/linked", "Telegram/coach/code"]), owner)
        post("/staff", dict(action="logout"), owner)
        for index, provider in enumerate(("Max", "Telegram")):
            output, revealed = [], []

            def step(action, *answers):
                lines = iter([action, str(index + 1), "9", *answers])
                require(operate(post, client, people, lambda _: next(lines), output.append, revealed.append)
                        and next(lines, None) is None, "Unexpected interactive flow")

            staff = post("/staff", dict(signin, code=personal))
            scope = dict(actor="coach", provider=provider)
            pending = post("/staff/links", dict(scope, action="start", request=str(uuid4())), staff)
            intent = pending["channels"][index]["intent"]
            step("1", intent, "")
            status = dict(actor="coach", action="status")
            require(post("/staff/links", status, staff) == pending, "Blank confirmation changed the binding")
            step("1", intent, "да")
            profile = post("/staff/links", status, staff)["channels"][index]
            require(profile["confirmed"], "Lab binding missing")
            review = dict(scope, version=profile["version"])
            number = post(recovery, dict(review, action="preview"), staff)["request"]
            step("2", number, "да")
            require(post(recovery, dict(review, action="check", request=number), staff) == {"approved": True},
                    "Open browser confirmation missing")
            post(recovery, dict(review, action="cancel", request=number), staff)
            post("/staff", dict(action="logout"), staff)
            ticket, digits = post("/staff/channel/request", scope, require_code=bool(index))
            step("3", digits[:4] + " " + digits[4:], "да")
            login_body = dict(signin, code=personal) if index else signin
            staff = post("/staff/channel", login_body, channel=ticket, pair=digits)
            post("/staff", dict(action="logout"), staff)
            step("4", "да", "нет")
            require(not revealed, "Cancelled recovery disclosed a code")
            still_valid = post("/staff", dict(signin, code=personal))
            post("/staff", dict(action="logout"), still_valid)
            step("4", "да", "заменить")
            replacement, = revealed
            post("/staff", dict(signin, code=personal), expected=403)
            for role in ("coach", "finance"):
                fresh = post("/staff", dict(signin, assignment=role, code=replacement))
                post("/staff", dict(action="logout"), fresh)
            require(not any(value in "\n".join(output) for value in (intent, number, digits, personal, replacement)),
                    "Private value in ordinary console messages")
            personal = replacement
            print(provider, "interactive link, login, browser approval, cancel and one replacement OK.")

    with TemporaryDirectory(prefix="migo-lab-check-") as temp:
        args.staff_codes = Path(temp) / "staff.txt"
        run(args, clean, temp, recovery_fixture=client.configure, verify=verify)
