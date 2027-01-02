"""Saved LocalClub, real PG18, distinct staff sessions and two service lifetimes."""
from concurrent.futures import ThreadPoolExecutor
from copy import copy
from dataclasses import dataclass
from datetime import date
import json
from pathlib import Path
import re
from subprocess import CalledProcessError
from tempfile import TemporaryDirectory
import sys
from threading import Barrier
from unittest.mock import patch

from check_club_staff import customer_login, require_codes, staff_client
from check_local_club import Club, choice, command, find, require, slot, visible
from club_state import installation
from check_play_coach import check_game, verify_game


def check_roster(original, actual, *, extended=False):
    """Compare every field of the same Home owner's view. Keep duplicate rows visible."""
    expected = list(original)
    if extended:
        expected.append(dict(person=9, name="Extra", role="coach", enabled=True, revision=1,
                             self=False, hours=[9, 21]*7, scheduleVersion=1))

    def canonical(rows):
        return sorted(json.dumps(row, sort_keys=True, allow_nan=False) for row in rows)

    require(canonical(actual) == canonical(expected), "Saved staff roster changed")


def exercise(api, post, login):
    calendar = api.read("player")
    # Compare complete coach calendars across restarts, including fullRefund.
    # Tomorrow's lesson can cross its 24-hour boundary between two reads.
    # Days 3 and 4 already have separate named-game and linked-account fixtures.
    day, next_day = calendar["days"][5:7]
    owner, admin, one, two = (login(n) for n in (0, 2, 4, 5))
    require([c["id"] for c in calendar["coaches"]] == [5, 6], "Wrong training staff")
    hours = [10, 14]*7
    off = 2*date.fromisoformat(next_day).weekday()
    hours[off:off+2] = [0, 0]
    shift = dict(action="hours", role="coach", person=5, revision=1, hours=hours)
    post("/staff", shift, admin, 403)
    post("/staff", dict(shift, hours=[12, 12]*7), owner, 400)
    post("/staff", dict(shift, hours=[10, 13]*6), owner, 400)
    post("/staff", dict(shift, person=3), owner, 409)
    team = post("/staff", shift, owner)["members"]
    require(team[4]["hours"] == hours and team[4]["scheduleVersion"] == 2, "Shift not saved")
    post("/staff", shift, owner, 409)
    calendar = api.read("player")
    for d, hour, ids in ((day, "09:00", [6]), (day, "10:00", [5, 6]), (day, "14:00", [6]),
                         (next_day, "11:00", [6])):
        require(slot(calendar, d, hour, 1)["availableCoaches"] == ids, "Wrong shift boundary")

    fields = choice(calendar, day, "11:00", 1, True)
    api.post("player", command("book", **fields), statuses=(400,))
    api.post("player", command("book", coachId=5, **choice(calendar, next_day, "11:00", 1, True)), statuses=(409,))
    api.post("player", command("book", coachId=3, **fields), statuses=(409,))
    first = command("book", coachId=5, customer="player", expectedCourtPrice=slot(calendar, day, "11:00", 1)["price"],
                    **fields)
    body = dict(actor="admin", run=api.run, command=first)
    receipt = post("", body, admin)["result"]
    api.post("player", command("book", coachId=5, **dict(fields, court=2)), statuses=(409,))
    second = api.write("guest", command("book", coachId=6, **dict(fields, court=2)))
    busy = api.read("player")
    require(not slot(busy, day, "11:00", 3)["withCoach"], "Trainer double booked")
    for user, own, other, person in ((one, receipt, second, 5), (two, second, receipt, 6)):
        personal = post("", dict(actor="coach"), user)["calendar"]
        require([c["id"] for c in personal["coaches"]] == [person] and
                find(personal, own)["coachId"] == person and not visible(personal, other), "Leaked lessons")
    conflict = post("/staff", dict(shift, revision=2, hours=[12, 14]*7), owner, 409)
    require(conflict["error"] == "scheduled", "Lost an assigned lesson")
    line = command("create", date=day, start="11:00", court=3, coach=True,
                   policy=dict(order="fifo", minutes=10, rejoin=False))
    queue = post("/lines", dict(actor="admin", run=api.run, command=line), admin)["board"][0]
    wait = command("wait", id=queue["id"], revision=queue["revision"])
    post("/lines", dict(actor="player", run=api.run, command=wait))
    moved = api.write("guest", command("move", second, coachId=6, **choice(calendar, next_day, "11:00", 3, True)))
    offered = post("/lines", dict(actor="player"))["board"][0]["offer"]
    require(offered and not slot(api.read("player"), day, "11:00", 3)["available"], "No invitation for released trainer")
    accepted = api.write("player", command("book", invitation=offered["id"], **dict(fields, court=3)))
    require(accepted["coachId"] == 6, "Invitation used busy trainer")
    api.write("player", command("cancel", accepted))
    require(slot(api.read("player"), day, "11:00", 2)["availableCoaches"] == [6], "Old slot held")
    api.write("guest", command("cancel", moved))

    paid = api.write("guest", command("book", coachId=6, **choice(calendar, day, "12:00", 1, True)))
    paid = api.write("guest", command("pay", paid))
    require(slot(api.read("player"), day, "12:00", 3)["availableCoaches"] == [5], "Wrong initial coach availability")
    api.post("guest", command("move", paid, coachId=6, **choice(calendar, day, "19:00", 2, True)), statuses=(409,))
    same_price = api.write("guest", command("move", paid, coachId=5, **choice(calendar, day, "12:00", 2, True)))
    require(same_price["price"] == paid["price"] and same_price["payment"] == "paid"
            and same_price["coachId"] == 5, "Paid transfer changed charge or missed coach")

    after_move = api.read("player")
    require(slot(after_move, day, "12:00", 3)["availableCoaches"] == [6]
            and slot(after_move, day, "12:00", 1)["available"]
            and not slot(after_move, day, "12:00", 2)["available"], "Wrong court or coach after paid transfer")
    require(find(post("", dict(actor="coach"), one)["calendar"], same_price)["coachId"] == 5
            and not visible(post("", dict(actor="coach"), two)["calendar"], same_price), "Wrong personal calendar after move")

    gate = Barrier(2)
    with ThreadPoolExecutor(2) as pool:
        def contender(court):
            return api.post("player", command("book", coachId=5, **choice(calendar, day, "13:00", court, True)),
                            gate=gate, statuses=(200, 409))
        race = list(pool.map(contender, [1, 2]))
    require(sum(bool(r.get("result")) for r in race) == 1, "Overlapping trainer race")
    game = command("create", date=next_day, start="18:00", court=2, coach=True, terms=dict(
        minimum=1, capacity=1, cutoffMinutes=60, fee=45000, seats=dict(order="fifo", minutes=15, rejoin=True)))
    named = check_game(api, post, admin, one, two, game)
    post("/play", dict(actor="admin", run=api.run, command=game), admin)
    require(any(b["game"] and b["coachId"] == 6 and b["date"] == next_day and b["start"] == "18:00" for b in post("", dict(actor="coach"), two)["calendar"]["bookings"]),
            "Open Play ignored shift")
    post("/staff", dict(action="access", person=6, role="coach", revision=1, enabled=False), owner)
    require(not slot(api.read("player"), next_day, "11:00", 3)["withCoach"], "Suspended trainer available")
    require_codes(api, post, owner)
    customer_login(api, post, "player")
    api.read("player")
    original = post("/staff", dict(action="team"), owner)["members"]
    require(len(original) == 8 and next(m for m in original if m["person"] == 5)["hours"] == hours,
            "Unexpected starting roster")
    # Keep one posted cancellation, including its original rule and command, across restarts.
    rule = command("set", actor="owner", run=api.run, revision=0,
                   terms=dict(lesson=dict(kind="percent", value=5000), cancellation=dict(kind="fixed", value=7000)),
                   **{"from": day})
    post("/coach-pay", rule, owner)
    record = command("record", actor="owner", run=api.run, day=day, revision=1, entry=accepted["id"],
                     version=accepted["version"]+1, sequence=0, amount=7000)
    post("/coach-pay", record, owner)
    audit = dict(action="journal", actor="owner", entry=accepted["id"])
    journal = post("/coach-pay", audit, owner)["journal"]
    require(len(journal) == 1 and journal[0]["amount"] == 7000, "Original cancellation missing")
    partition = post("/coach-pay", dict(action="read", actor="owner", day=day), owner)["coachPayPartition"]
    return admin, first, receipt, original, api.headers["X-Club-Session"], named, (rule, record, audit, journal, partition)


@dataclass(frozen=True)
class PaidTariff:
    tariff: dict
    payment: dict
    receipt: dict
    lesson: dict
    booking: dict


SAVED_AMOUNT = dict(currency="RUB", court=157500, coach=62500, total=220000)


def capture_tariff(api, post, owner, day):
    # Existing fixture: coach 5 starts at 10, with later bookings on the same day.
    read = dict(actor="owner", action="read", run=api.run)
    previous = post("/tariffs", read, owner)
    band = {"from": day, "through": day, "days": [date.fromisoformat(day).isoweekday()],
            "court": 3, "start": 10, "end": 11, "price": 157500, "coach": 62500}
    changed = post("/tariffs", dict(actor="owner", run=api.run, revision=previous["revision"],
                                    **command("add", band=band)), owner)
    require(changed["saved"] == previous["revision"] + 1 and changed["history"][0]["band"] == band,
            "Missing saved tariff")
    calendar = api.read("player")
    fields = choice(calendar, day, "10:00", 3, True)
    require(fields["price"] == 220000 and 5 in slot(calendar, day, "10:00", 3)["availableCoaches"],
            "Wrong price or coach at start of shift")
    booking = command("book", coachId=5, **fields)
    confirmed = api.post("player", booking)
    require(confirmed.get("receiptPrice") == SAVED_AMOUNT, "Wrong breakdown at confirmation")
    pay = command("pay", confirmed["result"])
    paid = api.post("player", pay)
    receipt = paid["result"]
    lesson = find(paid["calendar"], receipt)
    require(lesson["price"] == 220000 and lesson["payment"] == "paid" and lesson["coachId"] == 5,
            "Test payment did not match the quote")
    return PaidTariff(
        {k: changed[k] for k in ("revision", "rules", "history")}, pay, receipt,
        {k: lesson[k] for k in ("id", "number", "version", "date", "start", "court", "coachId", "price", "payment")}, booking)


def verify_tariff(api, post, owner, saved):
    actual = post("/tariffs", dict(actor="owner", action="read", run=api.run), owner)
    require({k: actual[k] for k in saved.tariff} == saved.tariff, "Tariff rules or audit changed on restart")
    # Read the original receipt. Sending a payment again could mask a lost entry.
    reply = api.post("player", saved.payment, lookup=True)
    require(reply["result"] == saved.receipt and "receiptPrice" not in reply, "Payment receipt changed on restart")
    original = api.post("player", saved.booking, lookup=True)
    require(original["result"] == dict(saved.receipt, version=1) and original.get("receiptPrice") == SAVED_AMOUNT,
            "Booking price changed on restart")
    lesson = find(reply["calendar"], saved.receipt)
    require({k: lesson[k] for k in saved.lesson} == saved.lesson, "Paid lesson changed on restart")


def linked_roles(post, owner, admin, code, namesake, saved):
    current = dict(action="current")
    coach = dict(actor="coach")
    finance = dict(actor="finance")
    select = dict(action="login", code=code)
    switch = dict(action="switch", code=code)
    if saved:
        old, team, lesson = saved
        post("/staff", current, old, 403)
        check_roster(team, post("/staff", dict(action="team"), owner)["members"])
        fresh = post("/staff", dict(select, assignment="coach"))
        require(post("", coach, fresh)["calendar"]["bookings"] == lesson, "Linked lessons lost after restart")
        post("/staff", dict(switch, assignment="finance"), fresh)
        return
    require(post("/staff", select) == dict(signedIn=False, roles=["coach", "finance"]), "Implicit role selection")
    post("/staff", dict(select, assignment="owner"), expected=403)
    post("/staff", dict(select, assignment="player"), expected=400)
    first = post("/staff", dict(select, assignment="coach"))
    peer = post("/staff", dict(select, assignment="finance"))
    require(post("/staff", current, first) == dict(signedIn=True, actor="coach", name="Анна Белова",
            view=first[1], roles=["coach", "finance"], personalDevices=True), "Wrong assignments")
    post("/staff", dict(switch, assignment="owner", code=namesake), first, 403)
    post("/staff", dict(switch, assignment="coach"), first, 403)
    post("/staff", dict(switch, assignment="finance"), (first[0], peer[1]), 403)
    post("/staff", dict(switch, assignment="finance"), None, 403)
    post("/staff", dict(action="team"), first, 403)
    post("/report", finance, first, 403)
    schedule = post("", coach, first)["calendar"]
    require([c["id"] for c in schedule["coaches"]] == [10], "Namesake calendar")
    response = post("", dict(actor="admin"), admin)
    board = response["calendar"]
    book = command("book", coachId=10, customer="player", **choice(board, board["days"][4], "15:00", 3, True))
    result = post("", dict(actor="admin", run=response["run"], command=book), admin)["result"]
    schedule = post("", coach, first)["calendar"]
    require(find(schedule, result)["coachId"] == 10, "Linked lesson missing")
    gate = Barrier(2)

    def competing_switch(_):
        gate.wait(timeout=5)
        return post("/staff", dict(switch, assignment="finance"), first, (200, 403))

    with ThreadPoolExecutor(max_workers=2) as pool:
        results = list(pool.map(competing_switch, range(2)))
    require(results.count({"error": "denied"}) == 1, "Two switches consumed the same device")
    second, = [result for result in results if isinstance(result, tuple)]
    post("", coach, first, 403)
    post("", coach, second, 403)
    post("/report", finance, (second[0], first[1]), 403)
    post("/staff", dict(switch, assignment="coach"), (second[0], first[1]), 403)
    post("/report", finance, second)
    again = post("/staff", dict(switch, assignment="coach"), second)
    post("/report", finance, second, 403)
    require(len({first[0], second[0], again[0], peer[0]}) == 4 and len({first[1], second[1], again[1], peer[1]}) == 4,
            "Device or view reused")
    change = dict(action="access", person=10, role="coach", enabled=False, revision=1)
    before = post("/staff", dict(action="team"), owner)["members"]
    paused = post("/staff", change, owner)["members"]
    check_roster([dict(m, enabled=False, revision=2) if m["person"] == 10 else m for m in before], paused)
    post("", coach, again, 403)
    post("/staff", dict(switch, assignment="finance"), again, 403)
    post("/staff", dict(select, assignment="coach"), expected=403)
    post("/staff", dict(switch, assignment="coach"), peer, 403)
    require("roles" not in post("/staff", current, peer) and
            post("/staff", select) == dict(signedIn=False, roles=["finance"]), "Suspended role offered")
    post("/report", finance, peer)
    restored = post("/staff", dict(change, revision=2, enabled=True), owner)["members"]
    post("", coach, again, 403)
    post("/report", finance, peer)
    fresh = post("/staff", dict(switch, assignment="coach"), peer)
    require(post("", coach, fresh)["calendar"]["bookings"] == schedule["bookings"], "Role swap lost schedule")
    saved.extend([fresh, restored, schedule["bookings"]])


def check_staff_update(run, args, clean, repo, root, access, team, lessons, check_extra, paid):
    """Update an isolated copy while the primary coach is suspended. Keep the original for resume."""
    from uuid import uuid4
    from upgrade_local_club import upgrade

    stage, target = root.parent / "with-channels", root.parent / "updated"
    settings = "/staff/channel/settings"
    rules = dict(revision=2, rules=["Max/admin/code"], temporary=False)
    links, recovery = "/staff/links", "/staff/recovery"
    pair = dict(actor="finance", provider="Telegram")
    saved = {}

    def prepare(port, key):
        post, login = staff_client(Club(port, key), access)
        owner = login(0)
        check_roster(team, post("/staff", dict(action="team"), owner)["members"])
        require(post(settings, dict(action="save", revision=1, rules=rules["rules"]), owner) == rules,
                "Failed to save sign-in preference")
        post(links, dict(actor="owner", action="policy", revision=1, allowed=False), owner)
        money = post("/staff", dict(action="login", assignment="finance", code=access[4]))
        require(not post("/staff", dict(action="current"), money).get("staffRecovery"), "Expected partial update")
        pending = post(links, dict(pair, action="start", request=str(uuid4())), money)["channels"][1]
        binding = post(links, dict(pair, action="simulate", intent=pending["intent"]), money)
        require(binding["policy"] == dict(allowed=False, revision=2) and binding["channels"][1]["confirmed"],
                "Missing initial channel or removal rule")
        saved.update(binding=binding, old=money)

    def verify(port, key):
        api = Club(port, key)
        post, login = staff_client(api, access)
        owner = login(0)
        post("/staff", dict(action="current"), saved["old"], 403)
        require(post(settings, dict(action="options")) == rules, "Update reset existing login choices")
        before = post("/staff", dict(action="team"), owner)["members"]
        check_roster(saved.get("restored", team), before)
        select = dict(action="login", code=saved.get("code", access[4]))
        money = post("/staff", dict(select, assignment="finance"))
        require(post(links, dict(action="status", actor="finance"), money) == saved["binding"],
                "Updated copy lost the binding or removal rule")
        policy = post(recovery, dict(action="policy", actor="finance"), money)
        if "code" not in saved:
            require(policy == dict(allowed=False, revision=1), "Recovery must be off after an update")
            post("/staff", dict(select, assignment="coach"), expected=403)
            admin = post("/staff", dict(select, assignment="admin"))
            preview = dict(pair, action="preview", version=saved["binding"]["channels"][1]["version"])
            post(recovery, preview, money, 403)
            post(recovery, dict(actor="owner", action="save", allowed=True, revision=1, code=access[0]), owner)
            review = post(recovery, preview, money)
            require([(m["role"], m["enabled"]) for m in review["members"]] ==
                    [("admin", True), ("coach", False), ("finance", True)], "Wrong recovery scope on copy")
            confirm = dict(preview, action="simulate", request=review["request"], confirmed=True)
            saved["code"] = post(recovery, confirm, money)["code"]
            for prior in (money, admin):
                post("/staff", dict(action="current"), prior, 403)
            select["code"] = saved["code"]
            post("/staff", dict(select, assignment="coach"), expected=403)
            check_roster(team, post("/staff", dict(action="team"), owner)["members"])
            primary = next(m for m in team if m["person"] == 5)
            resume = dict(action="access", person=5, role="coach", enabled=True, revision=primary["revision"])
            saved["restored"] = post("/staff", resume, owner)["members"]
            check_roster([dict(m, enabled=True, revision=m["revision"]+1) if m is primary else m for m in team],
                         saved["restored"])
        else:
            require(policy == dict(allowed=True, revision=2), "Owner opt-in lost on restart")
        for i in (2, 4, 6):
            login(i, 403)
        trainer = post("/staff", dict(select, assignment="coach"))
        require(post("", dict(actor="coach"), trainer)["calendar"]["bookings"] == lessons,
                "Wrong personal schedule after recovery")
        check_extra(port, key)
        customer_login(api, post, "player")
        verify_tariff(api, post, owner, paid)

    require(upgrade(root, stage, channels=True) == 5, "Channel copy failed")
    with installation(stage, None, repo) as state:
        run(args, clean, stage, state=state, verify=prepare)
    require(upgrade(stage, target, staff_format=5) == 5, "Staff update failed")
    for _ in range(2):
        with installation(target, None, repo) as state:
            run(args, clean, target, state=state, verify=verify)
    print("D2 3 to 5: prior policy, 3 roles, suspended coach, recovery, both schedules and paid receipt OK.")


def check_existing_links(run, args, clean, repo, root, codes, linked_codes, roster, extra_codes, lesson, paid_tariff, named):
    """Use only the synthetic club above. Exercise the real private issuer with no HTTP during maintenance."""
    launcher = sys.modules[run.__module__]
    marker = root / "state.json"
    access = re.findall(r"^[0-9a-f]{24}$", codes.read_text(encoding="utf-8"), re.MULTILINE)
    bundle, = re.findall(r"^[0-9a-f]{24}$", linked_codes.read_text(encoding="utf-8"), re.MULTILINE)
    access.append(bundle)
    added = re.findall(r"^[0-9a-f]{24}$", extra_codes.read_text(encoding="utf-8"), re.MULTILINE)
    require(len(added) == 1, "Missing extra coach fixture")
    separate = []
    extra_lessons = []
    current = dict(action="current")
    coach = dict(actor="coach")
    finance = dict(actor="finance")
    select = dict(action="login", code=access[4])
    switch = dict(action="switch", code=access[4])

    def change(indices, *, unlink=False, refuse=False, cancel=False):
        before = marker.read_bytes()
        op = copy(args)
        op.link_staff, op.unlink_staff = not unlink, unlink
        with installation(root, None, repo) as config, \
                patch.object(launcher, "link_inputs", return_value=[access[i] for i in indices]), \
                patch.object(launcher, "confirm_links", return_value=not cancel) as confirm:
            try:
                run(op, clean, root, state=config)
                require(not refuse, "Accepted an invalid staff link")
            except ValueError as exc:
                require(refuse and "both active staff codes" in str(exc), "Unexpected staff link failure")
        if refuse:
            require(not confirm.called, "Unverified staff names disclosed")
        else:
            summary, direction = confirm.call_args.args
            require(direction == unlink and len(summary) >= 3 and
                    all(code not in str(summary) for code in access), "Invalid confirmation")
        after = marker.read_bytes()
        require((before == after) == (refuse or cancel), "Unexpected profile write")
        require(all(code.encode() not in after for code in access), "Stored raw credential")

    def serve(verify):
        with installation(root, None, repo) as config:
            run(args, clean, root, state=config, verify=verify)

    def read_extra(port, key):
        post, login = staff_client(Club(port, key), added)
        calendar = post("", coach, login(0))["calendar"]
        require([c["id"] for c in calendar["coaches"]] == [9], "Wrong extra coach calendar")
        return calendar

    def check_extra(port, key):
        require(read_extra(port, key)["bookings"] == extra_lessons,
                "Extra coach lessons changed during link lifecycle")

    def baseline(port, key):
        post, login = staff_client(Club(port, key), access)
        old = login(4)
        personal = post("", coach, old)["calendar"]
        separate.extend([old, login(6), personal["bookings"]])
        require(separate[2], "No assigned lesson for linked staff")
        require(all(row["fullRefund"] is True for row in separate[2]),
                "Linked coach calendar must start outside the refund cutoff")
        first = find(personal, lesson)
        require(first["coachId"] == 5, "Wrong primary lesson fixture")
        admin = login(2)
        response = post("", dict(actor="admin"), admin)
        require(read_extra(port, key)["bookings"] == [], "Extra coach fixture must start empty")
        fields = choice(response["calendar"], first["date"], first["start"], 2, True)
        book = command("book", coachId=9, customer="guest", **fields)
        receipt = post("", dict(actor="admin", run=response["run"], command=book), admin)["result"]
        second_calendar = read_extra(port, key)
        second = find(second_calendar, receipt)
        require(len(second_calendar["bookings"]) == 1
                and second["coachId"] == 9 and second["id"] != first["id"]
                and (second["date"], second["start"], second["court"]) ==
                (first["date"], first["start"], 2), "Wrong same-day second lesson fixture")
        extra_lessons.extend(second_calendar["bookings"])
        require(post("", coach, old)["calendar"]["bookings"] == separate[2],
                "Second lesson changed the primary schedule")

    def joined(port, key):
        post, login = staff_client(Club(port, key), access)
        for previous in separate[:2]:
            post("/staff", current, previous, 403)
        owner = login(0)
        check_roster(roster, post("/staff", dict(action="team"), owner)["members"])
        roles = ["admin", "coach", "finance"]
        require(login(4) == dict(signedIn=False, roles=roles), "Missing linked assignments")
        for i in (2, 6):
            login(i, 403)
            post("/staff", dict(select, assignment="finance", code=access[i]), expected=403)
        post("/staff", dict(select, assignment="owner"), expected=403)
        user = post("/staff", dict(select, assignment="coach"))
        other = post("/staff", dict(select, assignment="finance"))
        require(post("/staff", current, user)["roles"] == roles, "Incomplete linked view")
        require(post("", coach, user)["calendar"]["bookings"] == separate[2], "Changed linked lessons")
        check_extra(port, key)
        post("/report", finance, user, 403)
        post("/staff", dict(switch, assignment="finance", code=access[6]), user, 403)
        admin = post("/staff", dict(switch, assignment="admin"), user)
        post("", coach, user, 403)
        post("", dict(actor="admin"), admin)
        post("/staff", dict(action="team"), admin, 403)
        post("/report", finance, other)
        pause = dict(action="access", person=7, role="finance", enabled=False, revision=1)
        post("/staff", pause, owner)
        post("/report", finance, other, 403)
        post("/staff", dict(switch, assignment="finance"), admin, 403)
        require(post("/staff", current, admin)["roles"] == ["admin", "coach"]
                and login(4)["roles"] == ["admin", "coach"], "Paused role still offered")
        post("/staff", dict(select, assignment="finance"), expected=403)
        restored = post("/staff", dict(pause, enabled=True, revision=2), owner)["members"]
        check_roster([dict(m, revision=3) if m["person"] == 7 else m for m in roster], restored)
        post("/report", finance, other, 403)
        fresh = post("/staff", dict(switch, assignment="finance"), admin)
        post("/report", finance, fresh)
        # Suspending the primary coach must preserve the linked finance assignment.
        trainer = post("/staff", dict(select, assignment="coach"))
        calendar = post("", coach, trainer)["calendar"]
        require([c["id"] for c in calendar["coaches"]] == [5]
                and calendar["bookings"] == separate[2], "Primary lessons changed before suspension")
        primary = next(m for m in restored if m["person"] == 5 and m["role"] == "coach")
        pause_coach = dict(action="access", person=5, role="coach",
                           enabled=False, revision=primary["revision"])
        paused = post("/staff", pause_coach, owner)["members"]
        check_roster([dict(m, enabled=False, revision=primary["revision"] + 1)
                      if m is primary else m for m in restored], paused)
        post("", coach, trainer, 403)
        require(post("/staff", current, fresh)["roles"] == ["admin", "finance"],
                "Primary suspension changed other linked assignments")
        post("/report", finance, fresh)
        separate.extend([fresh, paused])

    def resume_primary(port, key):
        post, login = staff_client(Club(port, key), access)
        owner = login(0)
        before = post("/staff", dict(action="team"), owner)["members"]
        check_roster(separate[4], before)
        primary = next(m for m in before if m["person"] == 5 and m["role"] == "coach")
        require(not primary["enabled"], "Primary suspension did not survive maintenance")
        other = post("/staff", dict(select, assignment="finance"))
        post("/report", finance, other)
        restore_coach = dict(action="access", person=5, role="coach",
                             enabled=True, revision=primary["revision"])
        restored = post("/staff", restore_coach, owner)["members"]
        check_roster([dict(m, enabled=True, revision=primary["revision"] + 1)
                      if m is primary else m for m in before], restored)
        trainer = post("/staff", dict(select, assignment="coach"))
        calendar = post("", coach, trainer)["calendar"]
        require([c["id"] for c in calendar["coaches"]] == [5]
                and calendar["bookings"] == separate[2], "Primary restoration changed assigned lessons")
        check_extra(port, key)
        post("/report", finance, other)
        separate[3:5] = [other, restored]

    def partial(port, key):
        post, login = staff_client(Club(port, key), access)
        post("/staff", current, separate[3], 403)
        require(login(4)["roles"] == ["coach", "finance"], "Lost remaining link")
        check_roster(separate[4], post("/staff", dict(action="team"), login(0))["members"])
        trainer = post("/staff", dict(select, assignment="coach"))
        calendar = post("", coach, trainer)["calendar"]
        require([c["id"] for c in calendar["coaches"]] == [5]
                and calendar["bookings"] == separate[2], "Partial split changed assigned lessons")
        check_extra(port, key)
        post("", dict(actor="admin"), login(2))
        login(6, 403)

    def restored(port, key):
        api = Club(port, key)
        post, login = staff_client(api, access)
        owner = login(0)
        check_roster(separate[4], post("/staff", dict(action="team"), owner)["members"])
        customer_login(api, post, "player")
        verify_tariff(api, post, owner, paid_tariff)
        post("/report", finance, login(6))
        user = login(4)
        require(post("", coach, user)["calendar"]["bookings"] == separate[2], "Lost lessons after unlink")
        check_extra(port, key)
        post("/staff", dict(switch, assignment="finance"), user, 403)
        require(login(8)["roles"] == ["coach", "finance"], "Unrelated bundle changed")

    # A second installation has the very same labels, roles and local staff numbers.
    foreign = root.parent / "other"
    issued = root.parent / "other-codes.txt"
    another = copy(args)
    another.staff_codes = issued

    def other_club(port, key):
        peers = re.findall(r"^[0-9a-f]{24}$", issued.read_text(encoding="utf-8"), re.MULTILINE)
        api = Club(port, key)
        post, login = staff_client(api, peers)
        owner = login(0)
        team = post("/staff", dict(action="team"), owner)["members"]
        require(team[6]["name"] == roster[6]["name"], "Different namesake fixture")
        access.extend([peers[0], peers[6]])
        api.read("player")
        admin = login(2)
        verify_game(api, post, admin, named, other=True)
        by_number = dict(run=api.run, number=lesson["number"])
        require(post("/staff/receipt", by_number, admin) == dict(run=api.run, receipt=None),
                "Another installation inherited a namesake administrator's receipt")
        print("D2 original receipt: second installation with the same staff number saw no lesson.")
        require_codes(api, post, owner)
        customer_login(api, post, "player")
        initial = post("/tariffs", dict(actor="owner", action="read", run=api.run), owner)
        require(initial["revision"] == 1 and not initial["rules"] and not initial["history"],
                "Other club inherited a tariff")
        other = api.post("player", paid_tariff.booking, lookup=True)
        require(other["result"] is None and "receiptPrice" not in other, "Other club inherited a booking price")
        lookup = api.post("player", paid_tariff.payment, lookup=True)
        require(lookup["result"] is None and not visible(lookup["calendar"], paid_tariff.receipt),
                "Other club inherited the receipt or paid lesson")

    with installation(foreign, issued, repo) as config:
        run(another, clean, foreign, state=config, verify=other_club)
    serve(baseline)
    change((9, 4, 6), refuse=True)
    change((0, 4, 10), refuse=True)
    for indices in [(2, 4, 6), (0, 4, 4), (0, 5, 6), (0, 4, 0), (0, 4, 8)]:
        change(indices, refuse=True)
    change((0, 4, 6), cancel=True)
    change((0, 4, 6))
    change((0, 6, 2), refuse=True)
    change((0, 4, 7), unlink=True, refuse=True)
    change((0, 4, 2))
    serve(joined)
    check_staff_update(run, args, clean, repo, root, access, separate[4], separate[2], check_extra, paid_tariff)
    change((0, 4, 2), unlink=True, refuse=True)
    serve(resume_primary)
    change((0, 4, 2), unlink=True)
    serve(partial)
    change((0, 4, 6), unlink=True)
    serve(restored)

    def owner_bundle(port, key):
        post, login = staff_client(Club(port, key), access)
        require(login(0)["roles"] == ["coach", "finance", "owner"], "Split a native credential")
        login(8, 403)
        owner = post("/staff", dict(action="login", assignment="owner", code=access[0]))
        check_roster(separate[4], post("/staff", dict(action="team"), owner)["members"])
        trainer = post("/staff", dict(action="switch", assignment="coach", code=access[0]), owner)
        post("/staff", dict(action="team"), trainer, 403)
        require([c["id"] for c in post("", coach, trainer)["calendar"]["coaches"]] == [10],
                "Namesake received a different calendar")

    change((0, 0, 8))
    serve(owner_bundle)
    change((0, 0, 8), unlink=True)
    serve(restored)
    print("Existing staff: offline D2 owner approval, rollback, 3 roles, suspension, split and saved lessons OK.")


def check_state(run, options, clean, repo):
    args = copy(options)
    with TemporaryDirectory(prefix="migo-restart-") as directory:
        root = Path(directory).resolve() / "private"
        codes = root.parent / "codes.txt"
        args.staff_codes = codes
        saved = []
        paid_tariff = None
        extended = False

        def check(port, key):
            nonlocal paid_tariff
            api = Club(port, key)
            access = re.findall(r"^[0-9a-f]{24}$", codes.read_text(encoding="utf-8"), re.MULTILINE)
            require(len(access) == 8, "Missing credentials")
            post, login = staff_client(api, access)
            if not saved:
                saved.extend(exercise(api, post, login))
                paid_tariff = capture_tariff(api, post, login(0), saved[1]["date"])
                return
            previous, first, receipt, roster, former, named, accrual = saved
            api.headers["X-Club-Session"] = former
            api.post("player", statuses=(403,))
            status = post("/options", dict(actor="player", action="read"))
            require(status["signedIn"] is None, "Restored player ticket")
            api.run = status["run"]
            api.post("player", paid_tariff.payment, lookup=True, statuses=(403,))
            customer_login(api, post, "player")
            post("/staff", dict(action="current"), previous, 403)
            login(5, 403)
            owner, admin, peer = login(0), login(2), login(3)
            # Recover a coached lesson without replay or the pre-restart tab, before any command.
            where = {k: first[k] for k in ("date", "start", "court")}
            court_price = first["expectedCourtPrice"]
            price = dict(currency="RUB", court=court_price, coach=first["price"] - court_price, total=first["price"])
            expected = dict(id=receipt["id"], number=receipt["number"], currentVersion=1,
                            kind="book", price=price, **where)
            for fields in (dict(number=receipt["number"]), where):
                query = dict(run=api.run, **fields)
                require(post("/staff/receipt", query, admin) == dict(run=api.run, receipt=expected),
                        "Restart lost the original court and coach breakdown")
                require(post("/staff/receipt", query, peer) == dict(run=api.run, receipt=None),
                        "A peer recovered a saved receipt after restart")
            post("/staff/receipt", query, previous, 403)
            require(post("/staff/receipt", dict(run=api.run, number=paid_tariff.receipt["number"]), admin)
                    == dict(run=api.run, receipt=None), "Administrator inherited the player's own purchase")
            print("D2 original receipt: restart, court and coach split, stale session, player and peer isolated.")
            rule, record, audit, journal, partition = accrual
            post("/coach-pay", audit, admin, 403)
            for operation, field in ((rule, "revision"), (record, "sequence")):
                lookup = dict(actor="owner", action="lookup", lookup=operation["action"], run=api.run,
                              key=operation["key"], **{field: 0})
                post("/coach-pay", lookup, admin, 403)
                post("/coach-pay", lookup, previous, 403)
                post("/coach-pay", dict(lookup, run=operation["run"]), owner, 409)
                require(post("/coach-pay", lookup, owner) == dict(run=api.run, key=operation["key"],
                        lookup=operation["action"], coachPayPartition=partition, saved=1),
                        "A saved coach receipt or the owner's scope changed on restart")
            require(post("/coach-pay", audit, owner)["journal"] == journal, "Reading receipts changed the journal")
            print("Coach receipts after restart: both matched before replay, old session and administrator denied.")
            for operation in (rule, record):
                post("/coach-pay", operation, owner, 409)
                require(post("/coach-pay", dict(operation, run=api.run), owner)["saved"] == 1,
                        "A saved operation was not recovered")
            require(post("/coach-pay", audit, owner)["journal"] == journal, "Accrual history changed on restart")
            print("Coach pay restart: previous run rejected, current replay, formula and posting unchanged.")
            verify_tariff(api, post, owner, paid_tariff)
            verify_game(api, post, admin, named)
            guest = Club(port, key)
            guest_post, _ = staff_client(guest, access)
            customer_login(guest, guest_post, "guest")
            other = guest.post("guest", paid_tariff.booking, lookup=True)
            require(other["result"] is None and "receiptPrice" not in other, "Guest saw the original booking price")
            require(guest.post("guest", paid_tariff.payment, lookup=True)["result"] is None,
                    "Guest saw the original payer's receipt")
            check_roster(roster, post("/staff", dict(action="team"), owner)["members"], extended=extended)
            calendar = api.read("player")
            require(find(calendar, receipt)["coachId"] == 5, "Lost assignment")
            coach = login(4)
            personal = post("", dict(actor="coach"), coach)["calendar"]
            post("/staff", dict(action="logout"), coach)
            post("", dict(actor="coach"), coach, 403)
            fresh = login(4)
            current = post("", dict(actor="coach"), fresh)["calendar"]
            require(find(current, paid_tariff.receipt)["coachId"] == 5, "Paid lesson missing from coach schedule")
            require(coach != fresh and current["bookings"] == personal["bookings"]
                    and find(current, receipt)["coachId"] == 5, "Re-login changed personal schedule")
            expected = [5, 9] if extended else [5]
            require([t["id"] for t in calendar["coaches"]] == expected, "Wrong restored staff")
            if len(expected) == 2:
                added = re.findall(r"^[0-9a-f]{24}$", extra.read_text(encoding="utf-8"), re.MULTILINE)
                _, sign_in = staff_client(api, added)
                new = post("", dict(actor="coach"), sign_in(0))["calendar"]
                require(new["bookings"] == [] and [t["id"] for t in new["coaches"]] == [9], "Mixed accounts")
            require(post("", dict(actor="admin", run=api.run, command=first), admin)["result"] == receipt,
                    "Duplicate after restart")
            require(post("", dict(actor="admin", run=api.run, lookup=first), peer)["result"] is None,
                    "Peer saw saved receipt")

        with installation(root, codes, repo) as config:
            run(args, clean, root, state=config, verify=check)
            try:
                with installation(root, None, repo):
                    raise AssertionError("Concurrent launcher admitted")
            except OSError:
                pass
        args.staff_codes = None
        marker = root / "state.json"
        original = marker.read_bytes()
        for version in ("local-club/1", "future", None):
            if version:
                marker.write_text(json.dumps(dict(config, format=version)), encoding="utf-8")
            try:
                with installation(root, None if version else root.parent / "new.txt", repo):
                    raise AssertionError("Reinitialized saved profile")
            except ValueError:
                pass
            finally:
                marker.write_bytes(original)
        with installation(root, None, repo) as config:
            run(args, clean, root, state=config, verify=check)
        new_staff = root.parent / "staff.json"
        args.append_staff = new_staff
        args.staff_codes = root.parent / "rejected.txt"
        new_staff.write_text(json.dumps({"coach": ["Extra", "елена соколова"]}), encoding="utf-8")
        with installation(root, None, repo) as config:
            try:
                run(args, clean, root, state=config, verify=check)
                raise AssertionError("Duplicate account accepted")
            except CalledProcessError as e:
                require(e.returncode == 2, "Unexpected enrollment failure")
        # Reopen before retrying. A later successful enrollment must not mask
        # any partial changes left behind by the rejected batch.
        args.append_staff, args.staff_codes = None, None
        with installation(root, None, repo) as config:
            run(args, clean, root, state=config, verify=check)
        args.append_staff = new_staff
        extra = root.parent / "new-codes.txt"
        args.staff_codes = extra
        extended = True
        new_staff.write_text(json.dumps({"coach": ["Extra"]}), encoding="utf-8")
        with installation(root, None, repo) as config:
            run(args, clean, root, state=config, verify=check)
        args.append_staff, args.staff_codes = None, None
        with installation(root, None, repo) as config:
            run(args, clean, root, state=config, verify=check)
        # A separate enrollment deliberately repeats an existing owner's name.
        args.append_staff = new_staff
        args.staff_codes = root.parent / "multi-codes.txt"
        new_staff.write_text(json.dumps({"people": [{"name": "Анна Белова", "roles": ["coach", "finance"]}]}),
                             encoding="utf-8")
        linked_codes = args.staff_codes
        linked = []

        def choices(port, key):
            api = Club(port, key)
            def read_codes(path):
                return re.findall(r"^[0-9a-f]{24}$", path.read_text(encoding="utf-8"), re.MULTILINE)
            access = read_codes(codes)
            post, login = staff_client(api, access)
            single, = read_codes(linked_codes)
            linked_roles(post, login(0), login(2), single, access[0], linked)

        with installation(root, None, repo) as config:
            run(args, clean, root, state=config, verify=choices)
        args.append_staff, args.staff_codes = None, None
        with installation(root, None, repo) as config:
            run(args, clean, root, state=config, verify=choices)
        print("D2 linked roles: namesake, A-B-A, old views, separate devices, revoke, rollback and restart OK.")
        require(marker.read_bytes() == original, "Restart rewrote settings")
        check_existing_links(run, args, clean, repo, root, codes, linked_codes, linked[1], extra, saved[2], paid_tariff, saved[5])
        print("Saved price: 157500 + 62500 after restart, guest and second club isolated.")
        print("Saved tariff: quote, audit, paid lesson, read-only receipt, old device, guest and second club OK.")
    print("Saved club: shift bounds, conflict, coach isolation, race, game, move, suspension, restart, full roster, append, rollback and replay OK.")
