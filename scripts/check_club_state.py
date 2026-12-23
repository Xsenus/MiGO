"""Saved LocalClub, real PG18, distinct staff sessions and two service lifetimes."""
from concurrent.futures import ThreadPoolExecutor
from copy import copy
from datetime import date
import json
from pathlib import Path
import re
from subprocess import CalledProcessError
from tempfile import TemporaryDirectory
from threading import Barrier

from check_club_staff import customer_login, require_codes, staff_client
from check_local_club import Club, choice, command, find, require, slot, visible
from club_state import installation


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
    day, next_day = calendar["days"][1:3]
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
    first = command("book", coachId=5, customer="player", **fields)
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
    post("/play", dict(actor="admin", run=api.run, command=game), admin)
    require(any(b["game"] and b["coachId"] == 6 for b in post("", dict(actor="coach"), two)["calendar"]["bookings"]),
            "Open Play ignored shift")
    post("/staff", dict(action="access", person=6, role="coach", revision=1, enabled=False), owner)
    require(not slot(api.read("player"), next_day, "11:00", 3)["withCoach"], "Suspended trainer available")
    require_codes(api, post, owner)
    customer_login(api, post, "player")
    api.read("player")
    original = post("/staff", dict(action="team"), owner)["members"]
    require(len(original) == 8 and next(m for m in original if m["person"] == 5)["hours"] == hours,
            "Unexpected starting roster")
    return admin, first, receipt, original, api.headers["X-Club-Session"]


def check_state(run, options, clean, repo):
    args = copy(options)
    with TemporaryDirectory(prefix="migo-restart-") as directory:
        root = Path(directory).resolve() / "private"
        codes = root.parent / "codes.txt"
        args.staff_codes = codes
        saved = []
        extended = False

        def check(port, key):
            api = Club(port, key)
            access = re.findall(r"^[0-9a-f]{24}$", codes.read_text(encoding="utf-8"), re.MULTILINE)
            require(len(access) == 8, "Missing credentials")
            post, login = staff_client(api, access)
            if not saved:
                saved.extend(exercise(api, post, login))
                return
            previous, first, receipt, roster, former = saved
            api.headers["X-Club-Session"] = former
            api.post("player", statuses=(403,))
            require(post("/options", dict(actor="player", action="read"))["signedIn"] is None, "Restored player ticket")
            customer_login(api, post, "player")
            post("/staff", dict(action="current"), previous, 403)
            login(5, 403)
            owner, admin, peer = login(0), login(2), login(3)
            check_roster(roster, post("/staff", dict(action="team"), owner)["members"], extended=extended)
            calendar = api.read("player")
            require(find(calendar, receipt)["coachId"] == 5, "Lost assignment")
            coach = login(4)
            personal = post("", dict(actor="coach"), coach)["calendar"]
            post("/staff", dict(action="logout"), coach)
            post("", dict(actor="coach"), coach, 403)
            fresh = login(4)
            current = post("", dict(actor="coach"), fresh)["calendar"]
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
        require(marker.read_bytes() == original, "Restart rewrote settings")
    print("Saved club: shift bounds, conflict, coach isolation, race, game, move, suspension, restart, full roster, append, rollback and replay OK.")
