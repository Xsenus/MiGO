"""Exercise tariff and inbox permissions in separate phases of one disposable D2 club."""
import json
from pathlib import Path
import subprocess
from tempfile import TemporaryDirectory
import time
from uuid import uuid4

from check_club_finance_copy import evidence
from check_club_staff import customer_login, staff_client
from check_club_upgrade import credentials
from check_coach_statement import offline
from check_coach_upgrade import run
from check_local_club import Club, choice, command, require, slot
from check_notice_history import seed_review
from inspect_notice_history import Recovery, inspect_history
from run_local_club import HOST, ROOT, STAFF, clean_environment, port, web_server


def verify_tariffs(post, owner, admin, calendar, days):
    first, change, next_day, last = days
    plan = post("/tariffs", dict(actor="owner", action="read"), owner)
    view = post("/tariffs", dict(actor="admin", action="read"), admin)
    require(plan["revision"] == view["revision"] == 7 and plan["canEdit"] and not view["canEdit"]
            and not plan["policy"]["adminEdit"] and plan["rules"] == view["rules"]
            and len(plan["rules"]) == 4, "Unexpected tariff access or interval after restart")
    history = plan["history"]
    require([(r["revision"], r["actor"], r["action"]) for r in history] == [
        (7, "owner", "policy"), (6, "admin", "reprice"), (5, "owner", "reprice"),
        (4, "owner", "add"), (3, "owner", "add"), (2, "owner", "policy")],
        "A stale or duplicate tariff change reached history")
    _, revised, previous, _, original, _ = history
    require([r["author"] for r in history] == [STAFF[i][2] for i in (0, 2, 0, 0, 0, 0)]
            and revised["id"] == previous["id"] == original["id"]
            and revised["previous"] == previous["band"] and previous["previous"] == original["band"]
            and [(r["band"]["from"], r["band"]["through"], r["band"]["price"], r["band"]["coach"])
                 for r in (original, previous, revised)] == [(first, last, 160000, 50000),
                                                           (change, last, 170000, 40000),
                                                           (next_day, last, 187654, 43210)],
            "Wrong price history, author or effective dates")
    # Different court and coach amounts can give an identical total.
    for day, expected in ((first, (160000, 210000)), (change, (170000, 210000)),
                          (next_day, (187654, 230864)), (last, (187654, 230864))):
        current = slot(calendar, day, "14:00", 1)
        other = slot(calendar, day, "14:00", 3)
        require((current["price"], current["coachedPrice"]) == expected
                and (other["price"], other["coachedPrice"]) == (160000, 210000),
                "Player prices crossed courts or effective dates")


def await_player_notices(api, day, expected, actor="player"):
    """Wait for the worker's committed inbox rows before stopping the setup process."""
    deadline = time.monotonic() + 6
    while True:
        rows = [(n["kind"], n["start"], n["court"]) for n in api.read(actor)["notices"]
                if n["date"] == day]
        require(all(rows.count(key) <= 1 for key in expected), "Duplicate lesson notice")
        if expected.issubset(rows):
            return
        require(time.monotonic() < deadline, "Lesson notices not delivered during setup")
        time.sleep(0.1)


def check_booking_conflict(folder, clean, codes, day):
    """Run after the protected comparisons, on the same disposable club."""
    def conflict(api_port, key):
        api = Club(api_port, key)
        require(not api.read("player")["bookings"], "Player calendar must start empty")
        web = port()
        with web_server(clean, "staff", True, key, api_port, web, f"http://{HOST}:{web}/club/staff"):
            subprocess.run(["node", "tests/club-web/stand/calendar-conflict.mjs"], cwd=ROOT, env=clean,
                           input=json.dumps(dict(web=web, owner=codes[0], admin=codes[2], day=day)),
                           text=True, encoding="utf-8", check=True)
        calendar = api.read("player")
        require(len(calendar["bookings"]) == 1, "Expected one confirmed replacement")
        row = calendar["bookings"][0]
        require((row["date"], row["start"], row["court"], row["coachId"], row["price"],
                 row["status"], row["payment"]) == (day, "15:00", 2, 5, 220050, "confirmed", "unpaid")
                and not slot(calendar, day, "14:00", 2)["available"]
                and not slot(calendar, day, "15:00", 2)["available"]
                and slot(calendar, day, "16:00", 2)["available"]
                and slot(calendar, day, "16:00", 2)["coachedPrice"] == 200050,
                "Calendar disagrees with maintenance or the replacement booking")
        await_player_notices(api, day, {("book", "15:00", 2)})

    run(folder, clean, conflict)

    def verify_group(api_port, key):
        api = Club(api_port, key)
        post, login = staff_client(api, codes)
        plan = post("/tariffs", dict(actor="owner", action="read"), login(1))
        latest = plan["history"][0]
        require(plan["revision"] == latest["revision"] == 11 and len(plan["history"]) == 10
                and latest["author"] == STAFF[0][2] and latest["added"] == plan["rules"][-2:]
                and len({r["id"] for r in latest["added"]}) == 2, "Grouped tariff receipt changed after restart")
        calendar = api.read("player")
        for hour, expected in (("16:00", (157550, 200050)), ("17:00", (175025, 175025)),
                               ("18:00", (175025, 175025)), ("19:00", (215000, 277500)),
                               ("20:00", (215000, 277500))):
            current = slot(calendar, day, hour, 2)
            require((current["price"], current["coachedPrice"]) == expected, "Wrong grouped price at " + hour)
        require(len(calendar["bookings"]) == 1 and calendar["bookings"][0]["price"] == 220050,
                "Grouped rates changed the original quotation")
        print("D2 grouped tariffs: restored both prices after restart, original booking preserved.", flush=True)

    run(folder, clean, verify_group)
    result = offline(folder, clean, b"""BEGIN READ ONLY;
        SELECT count(*) AS total_entries FROM club.entry;
        SELECT count(*) AS total_receipts FROM club.receipt;
        SELECT count(*) AS expected_pairs FROM club.entry e
            JOIN club.receipt r ON (r.tenant,r.venue,r.entry_id,r.version)=(e.tenant,e.venue,e.id,e.version)
            WHERE (e.tenant,e.venue,e.court)=(1,1,2) AND
                  ((r.action='repair' AND e.status='maintenance') OR
                   (r.action='book' AND e.status='confirmed' AND e.price=220050 AND r.tariff_revision=9));
        SELECT count(*) AS foreign_rates FROM club.tariff_log WHERE revision>1 AND (tenant,venue)<>(1,1);
        COMMIT;""")
    require(all(row in result for row in (b'total_entries = "2"', b'total_receipts = "2"',
                                          b'expected_pairs = "2"', b'foreign_rates = "0"')),
            "A refused booking left effects or the final price came from a different revision")
    print("D2 booking receipts: one maintenance, one replacement at revision nine, no other entries.", flush=True)


def check_history_pages(folder, clean, codes):
    """Keep the original group and both reprices behind a full page, then restart."""
    earlier = []
    newest = []

    def extend(api_port, key):
        api = Club(api_port, key)
        post, login = staff_client(api, codes)
        owner = login(1)
        plan = post("/tariffs", dict(actor="owner", action="read"), owner)
        require(plan["revision"] == 11 and not plan["policy"]["adminEdit"], "Unexpected initial policy")
        earlier.extend(plan["history"])
        require([row["revision"] for row in earlier] == list(range(11, 1, -1)), "Missing original decisions")
        policy = plan["policy"]
        for revision in range(11, 23):
            policy = dict(policy, sameDay=not policy["sameDay"])
            result = post("/tariffs", dict(actor="owner", action="policy", run=plan["run"], key=str(uuid4()),
                                           revision=revision, policy=policy), owner)
            require(result["saved"] == revision + 1, "Missing policy change")
        require(result["policy"] == plan["policy"] and result["rules"] == plan["rules"]
                and [item["revision"] for item in result["history"]] == list(range(23, 11, -1)),
                "The first page must contain only the twelve new decisions")
        newest.extend(result["history"])

    def reopen(api_port, key):
        api = Club(api_port, key)
        post, login = staff_client(api, codes)
        for role, index in (("owner", 1), ("admin", 3)):
            staff = login(index)
            plan = post("/tariffs", dict(actor=role, action="read"), staff)
            require(plan["actor"] == role and plan["revision"] == 23 and plan["canEdit"] == (role == "owner")
                    and plan["history"] == newest,
                    "Wrong access or starting page on restart")
            reply = post("/tariffs", dict(actor=role, action="history", revision=23, run=plan["run"],
                                          historyThrough=11), staff)
            require(reply == dict(run=plan["run"], actor=role, revision=23, historyThrough=11, history=earlier),
                    "Wrong page, staff, times or grouped terms on restart")
            require([row["revision"] for row in plan["history"] + reply["history"]] == list(range(23, 1, -1)),
                    "Missing or repeated revision across pages")
        web = port()
        with web_server(clean, "staff", True, key, api_port, web, f"http://{HOST}:{web}/club/staff"):
            subprocess.run(["node", "tests/club-web/stand/tariff-history.mjs"], cwd=ROOT, env=clean,
                           input=json.dumps(dict(web=web, owner=codes[0], admin=codes[2])),
                           text=True, encoding="utf-8", check=True)

    before = evidence(folder, clean, ("outbox",))
    run(folder, clean, extend)
    pinned = evidence(folder, clean, ("outbox",))
    require({k for k in pinned if before[k] != pinned[k]} == {"tariff_log"}, "Unexpected setup effects")
    run(folder, clean, reopen)
    require(pinned == evidence(folder, clean, ("outbox",)), "History reads changed protected data")
    print("D2 tariff archive: 22 decisions, four staff, exact old terms after restart, 12 tables unchanged.", flush=True)


def check_original_cost(folder, clean, codes, day):
    """After the archive checks, move an unpaid lesson through a peer's staff profile."""
    saved = {}
    tab = {}
    original = dict(currency="RUB", court=187654, coach=43210, total=230864)

    def transfer(api_port, key):
        api = Club(api_port, key)
        calendar = api.read("player")
        post, login = staff_client(api, codes)
        author, peer = login(2), login(3)

        def lesson(start, court):
            offer = slot(calendar, day, start, court)
            require(5 in offer["availableCoaches"], "Need a free coach on the selected court")
            return dict(date=day, start=start, court=court, coach=True, coachId=5,
                        price=offer["coachedPrice"], expectedCourtPrice=offer["price"])

        book = command("book", customer="player", **lesson("14:00", 1))
        partition = post("/staff", dict(action="current"), author)["calendarPartition"]
        tab.update(partition=partition, pending=dict(command=book, run=api.run))
        reply = post("", dict(actor="admin", run=api.run, command=book), author)
        require(reply["receiptPrice"] == original, "Missing original lesson breakdown")
        saved.update(reply["result"])
        move = command("move", saved, **lesson("16:00", 3))
        moved = post("", dict(actor="admin", run=api.run, command=move), peer)
        require(moved["result"] == dict(saved, version=2) and
                moved["receiptPrice"] == dict(currency="RUB", court=160000, coach=50000, total=210000),
                "Peer did not move the original lesson to the second price")
        # Claiming a job updates outbox. Delivery and the acknowledgement commit
        # together, so both visible notices are a barrier for the comparison.
        await_player_notices(api, day, {("book", "14:00", 1), ("move", "16:00", 3)})

    def read(api_port, key):
        api = Club(api_port, key)
        api.read("player")
        post, login = staff_client(api, codes)
        peer = login(3)
        query = dict(run=api.run, number=saved["number"])
        require(post("/staff/receipt", query, peer) == dict(run=api.run, receipt=None),
                "Move author gained access to the first receipt")
        require(api.run != tab["pending"]["run"], "Receipt proof requires a new process")
        lookup = dict(actor="admin", run=api.run, lookup=tab["pending"]["command"])
        require(post("", lookup, peer)["result"] is None, "A peer recovered the author's request")
        web = port()
        with web_server(clean, "staff", True, key, api_port, web, f"http://{HOST}:{web}/club/staff"):
            subprocess.run(["node", "tests/club-web/stand/original-cost.mjs"], cwd=ROOT, env=clean,
                           input=json.dumps(dict(web=web, admin=codes[2], day=day, number=saved["number"],
                                                 current=api.run, **tab)),
                           text=True, encoding="utf-8", check=True)

    run(folder, clean, transfer)
    protected = ("outbox", "inbox")
    pinned = evidence(folder, clean, protected)
    run(folder, clean, read)
    after = evidence(folder, clean, protected)
    changed = [name for name in pinned if pinned[name] != after[name]]
    require(not changed, "Receipt lookup changed protected data in " + ", ".join(changed))
    print("D2 original cost: 187654 + 43210 preserved after peer move to 210000 and restart, "
          "peer denied, 13 tables unchanged including both inbox and outbox.", flush=True)


def check_moved_hours(calendar, day, moved_prices):
    for court, hour, amounts in [(2, "18:00", (180000, 260000)), (2, "19:00", (215000, 277500)),
                                 (3, "18:00", moved_prices), (3, "19:00", moved_prices),
                                 (3, "20:00", (180000, 260000))]:
        offer = slot(calendar, day, hour, court)
        require((offer["price"], offer["coachedPrice"]) == amounts, "Unexpected calendar after replacement")
    require(sorted(row["price"] for row in calendar["bookings"]) == [210000, 220050],
            "Replacement changed prior bookings")


def verify_tariff_restart(folder, clean, change, reopen):
    protected = ("outbox", "inbox")
    before = evidence(folder, clean, protected)
    run(folder, clean, change)
    saved = evidence(folder, clean, protected)
    require({k for k in saved if saved[k] != before[k]} == {"tariff_log"}, "Unexpected replacement side effects")
    run(folder, clean, reopen)
    require(saved == evidence(folder, clean, protected), "Restart or history read changed protected data")


def check_tariff_replacement(folder, clean, codes, day):
    """Replace only the first grouped interval. Compare all other records after restart."""
    snapshot = {}

    def replace(api_port, key):
        api = Club(api_port, key)
        post, login = staff_client(api, codes)
        snapshot.update(post("/tariffs", dict(actor="owner", action="read"), login(1)))
        require(snapshot["revision"] == 23 and snapshot["rules"][-2]["band"]["price"] == 175025,
                "Missing grouped evening rate before replacement")
        web = port()
        with web_server(clean, "staff", True, key, api_port, web, f"http://{HOST}:{web}/club/staff"):
            subprocess.run(["node", "tests/club-web/stand/tariff-replace.mjs"], cwd=ROOT, env=clean,
                           input=json.dumps(dict(web=web, owner=codes[0], day=day)),
                           text=True, encoding="utf-8", check=True)

    def reopen(api_port, key):
        api = Club(api_port, key)
        post, login = staff_client(api, codes)
        admin = login(3)
        plan = post("/tariffs", dict(actor="admin", action="read"), admin)
        old, other = snapshot["rules"][-2:]
        new = dict(old["band"], court=3, start=18, end=20, price=198075, coach=51000)
        row = plan["history"][0]
        require(plan["revision"] == row["revision"] == 24 and not plan["canEdit"]
                and plan["rules"] == snapshot["rules"][:-2] + [other, dict(old, band=new)]
                and row["id"] == old["id"] and row["author"] == STAFF[0][2]
                and row["previous"] == old["band"] and row["band"] == new
                and plan["history"][1:] == snapshot["history"][:-1], "Replacement history or adjacent rate changed")
        earlier = post("/tariffs", dict(actor="admin", action="history", run=plan["run"],
                                        revision=24, historyThrough=11), admin)
        require(earlier["history"][0]["added"] == [old, other], "Original grouped terms rewritten")
        check_moved_hours(api.read("player"), day, (198075, 249075))

    verify_tariff_restart(folder, clean, replace, reopen)
    print("D2 tariff replacement after restart: both courts, original group, two bookings, "
          "only tariff_log changed in 13 tables.", flush=True)


def check_historical_prices(folder, clean, codes, day):
    """Keep the replacement schedule, using only the two prices from the original group."""
    snapshot = {}

    def select(api_port, key):
        post, login = staff_client(Club(api_port, key), codes)
        snapshot.update(post("/tariffs", dict(actor="owner", action="read"), login(1)))
        require(snapshot["revision"] == 24, "Missing replacement before price selection")
        web = port()
        with web_server(clean, "staff", True, key, api_port, web, f"http://{HOST}:{web}/club/staff"):
            subprocess.run(["node", "tests/club-web/stand/tariff-previous.mjs"], cwd=ROOT, env=clean,
                           input=json.dumps(dict(web=web, owner=codes[0], admin=codes[2], day=day)),
                           text=True, encoding="utf-8", check=True)

    def reopen(api_port, key):
        api = Club(api_port, key)
        post, login = staff_client(api, codes)
        admin = login(3)
        plan = post("/tariffs", dict(actor="admin", action="read"), admin)
        moved = snapshot["rules"][-1]
        updated = dict(moved["band"], price=175025, coach=0)
        row = plan["history"][0]
        require(plan["revision"] == row["revision"] == 25 and not plan["canEdit"]
                and plan["rules"] == snapshot["rules"][:-1] + [dict(moved, band=updated)]
                and row["id"] == moved["id"] and row["author"] == STAFF[0][2]
                and row["action"] == "reprice" and row["previous"] == moved["band"] and row["band"] == updated
                and plan["history"][1:] == snapshot["history"][:-1], "Unexpected price change or history")
        old = post("/tariffs", dict(actor="admin", action="history", run=plan["run"],
                                    revision=25, historyThrough=11), admin)
        original = dict(moved, band=snapshot["history"][0]["previous"])
        require(old["history"][0]["added"] == [original, snapshot["rules"][-2]], "Source group changed")
        check_moved_hours(api.read("player"), day, (175025, 175025))

    verify_tariff_restart(folder, clean, select, reopen)
    print("D2 historical prices after restart: current schedule, original group, zero surcharge, "
          "two bookings intact, only tariff_log changed in 13 tables.", flush=True)


def check_scheduled_stop(folder, clean, codes, days):
    """Keep earlier hours on court three, leaving the adjacent rate and both prior bookings intact."""
    snapshot = {}
    until, day = days[-2:]

    def stop(api_port, key):
        post, login = staff_client(Club(api_port, key), codes)
        snapshot.update(post("/tariffs", dict(actor="owner", action="read"), login(1)))
        require(snapshot["revision"] == 25, "Missing price selection before scheduled stop")
        web = port()
        with web_server(clean, "staff", True, key, api_port, web, f"http://{HOST}:{web}/club/staff"):
            subprocess.run(["node", "tests/club-web/stand/tariff-stop.mjs"], cwd=ROOT, env=clean,
                           input=json.dumps(dict(web=web, owner=codes[0], day=day, until=until)),
                           text=True, encoding="utf-8", check=True)

    def reopen(api_port, key):
        api = Club(api_port, key)
        post, login = staff_client(api, codes)
        admin = login(3)
        plan = post("/tariffs", dict(actor="admin", action="read"), admin)
        old, = [r for r in snapshot["rules"] if r["band"]["court"] == 3 and r["band"]["start"] == 9]
        kept = dict(old, band=dict(old["band"], through=until))
        row = plan["history"][0]
        require(plan["revision"] == row["revision"] == 26 and not plan["canEdit"]
                and plan["rules"] == [r for r in snapshot["rules"] if r != old] + [kept]
                and row["action"] == "stop" and row["author"] == STAFF[0][2] and row["id"] == old["id"]
                and row["band"] == old["band"] and row["retainedThrough"] == until
                and plan["history"][1:] == snapshot["history"][:-1], "Wrong rule, cutover or history after restart")
        history = post("/tariffs", dict(actor="admin", action="history", run=plan["run"],
                                        revision=26, historyThrough=26), admin)
        require(history["history"] == plan["history"], "Paged history lost the scheduled stop")
        calendar = api.read("player")
        for date in days:
            offer = slot(calendar, date, "14:00", 3)
            expected = (120000, 200000) if date == day else (160000, 210000)
            require((offer["price"], offer["coachedPrice"]) == expected, "Wrong effective day for base prices")
        check_moved_hours(calendar, until, (175025, 175025))

    verify_tariff_restart(folder, clean, stop, reopen)
    print("D2 scheduled stop after restart: four club dates, base price on the last day, adjacent rate, "
          "two bookings intact, only tariff_log changed in 13 tables.", flush=True)


def check_signed_race(folder, clean):
    """Reuse the two active clients only after the restart proof has finished."""
    codes = credentials(folder.with_suffix(".txt"))
    hours = ("14:00", "15:00", "16:00")
    court = 3
    saved = {}

    def inspect(api_port, key, day):
        post, login = staff_client(Club(api_port, key), codes)
        desk = post("", dict(actor="admin"), login(2))["calendar"]
        rows = [r for r in desk["bookings"] if r["date"] == day]
        require(len(rows) == 3 and {r["start"] for r in rows} == set(hours)
                and len({r["number"] for r in rows}) == 3, "Duplicate or missing competing record")
        for r in rows:
            require(r["court"] == court and r["version"] == 1 and r["payment"] == "unpaid"
                    and r["status"] == ("maintenance" if r["repair"] else "confirmed")
                    and r["price"] == (0 if r["repair"] else slot(desk, day, r["start"], court)["price"])
                    and (not r["repair"] or r["start"] == hours[-1]), "Unexpected current occupation")
        clients, bindings = {}, {}
        for role in ("player", "guest"):
            client = Club(api_port, key)
            read, _ = staff_client(client, codes)
            customer_login(client, read, role)
            calendar = read("", dict(actor=role, requireClient=True))["calendar"]
            bindings[role] = calendar["clientPartition"]
            require(all(not slot(calendar, day, hour, court)["available"] for hour in hours),
                    "A client calendar offers an occupied hour")
            clients[role] = [r for r in calendar["bookings"] if r["date"] == day]
        require(all(bindings.values()) and bindings["player"] != bindings["guest"], "Shared browser identity")
        player, guest = ({r["id"] for r in clients[role]} for role in ("player", "guest"))
        require(player and guest and player.isdisjoint(guest)
                and player | guest == {r["id"] for r in rows if not r["repair"]},
                "Wrong client scope for signed bookings")
        return {"admin": rows, "bindings": bindings, **clients}

    def race(api_port, key):
        api = Club(api_port, key)
        calendar = api.read("player")
        day = calendar["days"][3]
        offers = [choice(calendar, day, hour, court) for hour in hours]
        web = port()
        with web_server(clean, "staff", True, key, api_port, web, f"http://{HOST}:{web}/club"):
            subprocess.run(["node", "tests/club-web/stand/signed-race.mjs"], cwd=ROOT, env=clean,
                           input=json.dumps(dict(web=web, admin=codes[2], day=day, court=court, hours=offers)),
                           text=True, encoding="utf-8", check=True)
        snapshots = inspect(api_port, key, day)
        for role in ("player", "guest"):
            await_player_notices(api, day, {("book", r["start"], court) for r in snapshots[role]}, role)
        saved.update(day=day, rows=snapshots)

    def verify(api_port, key):
        require(inspect(api_port, key, saved["day"]) == saved["rows"],
                "Signed calendar changed across restart")

    run(folder, clean, race)
    protected = ("inbox", "outbox")
    before = evidence(folder, clean, protected)
    run(folder, clean, verify)
    require(before == evidence(folder, clean, protected), "Reopening the calendars changed protected tables")
    # Two prior bookings and one test payment belong to the client restart exercise.
    totals = offline(folder, clean, b"""BEGIN READ ONLY;
        SELECT count(*) AS entries FROM club.entry;
        SELECT count(*) AS receipts FROM club.receipt;
        SELECT count(*) AS matched FROM club.entry e JOIN club.receipt r
            ON (e.tenant,e.venue,e.id,e.version)=(r.tenant,r.venue,r.entry_id,r.version)
            WHERE (e.tenant,e.venue)=(1,1) AND e.court=3 AND NOT e.coach AND e.version=1 AND
              ((r.actor='player' AND r.action='book' AND e.customer='player') OR
               (r.actor='admin' AND r.staff_id>0 AND
                 ((r.action='book' AND e.customer='guest') OR (r.action='repair' AND e.customer='admin'))));
        COMMIT;""")
    require(all(row in totals for row in (b'entries = "5"', b'receipts = "6"', b'matched = "3"')),
            "Unexpected extra entry, receipt or author for concurrent bookings")
    print("D2 signed competition: three new entries and receipts, three calendars and 13 tables stable after restart.",
          flush=True)
    original, = [r for r in saved["rows"]["player"] if r["start"] in hours[:2]]
    check_signed_transfer(folder, clean, codes, original, saved["rows"]["bindings"])


def check_signed_transfer(folder, clean, codes, original, bindings):
    """Only now may the two admins change a booking from the completed client race."""
    plan = {}

    def transfer(api_port, key):
        api = Club(api_port, key)
        calendar = api.read("player")
        day = original["date"]
        next_day = calendar["days"][calendar["days"].index(day) + 1]
        plan.update(proposed=choice(calendar, day, "11:00", 2),
                    first=choice(calendar, next_day, "12:00", 1),
                    last=choice(calendar, next_day, "12:00", 2))
        web = port()
        source = {k: original[k] for k in ("id", "number", "date", "start", "court")}
        with web_server(clean, "staff", True, key, api_port, web, f"http://{HOST}:{web}/club"):
            subprocess.run(["node", "tests/club-web/stand/signed-transfer.mjs"], cwd=ROOT, env=clean,
                           input=json.dumps(dict(web=web, admin=codes[2], peer=codes[3], original=source, **plan)),
                           text=True, encoding="utf-8", check=True)
        await_player_notices(api, next_day, {("move", "12:00", 1), ("move", "12:00", 2)})

    def verify(api_port, key, destination, version):
        for actor in ("admin", "player", "guest"):
            api = Club(api_port, key)
            post, login = staff_client(api, codes)
            if actor == "admin":
                calendar = post("", dict(actor=actor), login(3))["calendar"]
            else:
                customer_login(api, post, actor)
                calendar = post("", dict(actor=actor, requireClient=True))["calendar"]
                require(calendar["clientPartition"] == bindings[actor], "Client changed after transfer")
            for time in (original, *plan.values()):
                offer = slot(calendar, time["date"], time["start"], time["court"])
                require(offer["available"] == (time != destination), "Unexpected occupied hour after transfer")
            rows = [r for r in calendar["bookings"] if r["id"] == original["id"] or r["number"] == original["number"]]
            if actor == "guest":
                require(not rows and not any(n["kind"] == "move" for n in calendar["notices"]),
                        "Guest can see another player's transfer")
                continue
            expected = dict(destination, id=original["id"], number=original["number"],
                            status="confirmed", payment="unpaid", version=version)
            require(len(rows) == 1 and all(rows[0][k] == v for k, v in expected.items()),
                    "Staff race changed the wrong version or cancelled the new booking")

    def verify_restart(destination, version, receipts, delivered):
        protected = ("inbox", "outbox")
        before = evidence(folder, clean, protected)
        run(folder, clean, lambda port, key: verify(port, key, destination, version))
        require(before == evidence(folder, clean, protected), "Reopening the transfer changed protected tables")
        # Each pair of consecutive moves belongs to two distinct administrators.
        totals = offline(folder, clean, b"""BEGIN READ ONLY;
            SELECT count(*) AS entries FROM club.entry;
            SELECT count(*) AS receipts FROM club.receipt;
            SELECT count(*) AS moves, count(DISTINCT r.staff_id) AS authors, min(e.version) AS revision
              FROM club.entry e JOIN club.receipt r ON (e.tenant,e.venue,e.id)=(r.tenant,r.venue,r.entry_id)
              WHERE (e.tenant,e.venue)=(1,1) AND e.customer='player' AND (e.version,e.court) IN ((3,2),(5,1))
                AND r.action='move' AND r.actor='admin' AND r.staff_id>0 AND r.version IN (e.version-1,e.version);
            SELECT count(*) AS delivered FROM club.inbox WHERE recipient='player' AND kind='move';
            SELECT count(*) AS cancelled FROM club.outbox WHERE kind='cancel';
            COMMIT;""")
        expected = dict(entries=5, receipts=receipts, moves=2, authors=2, revision=version, delivered=delivered, cancelled=0)
        require(all(f'{label} = "{value}"'.encode("ascii") in totals for label, value in expected.items()),
                "Unexpected transfer receipt, author or notice")

    run(folder, clean, transfer)
    verify_restart(plan["last"], version=3, receipts=8, delivered=2)
    print("D2 staff transfer: two Chrome sessions, two moves, two conflicts, two authors, "
          "two player notices and 13 tables stable across restart.", flush=True)

    def delayed_reply(api_port, key):
        api = Club(api_port, key)
        calendar = api.read("player")
        delayed = choice(calendar, plan["last"]["date"], "13:00", 3)
        latest = choice(calendar, original["date"], "19:00", 1)
        require(delayed["price"] != latest["price"], "Late transfer needs two different rates")
        plan.update(delayed=delayed, latest=latest)
        web = port()
        args = dict(web=web, admin=codes[2], peer=codes[3], id=original["id"], number=original["number"],
                    delayed=delayed, latest=latest)
        with web_server(clean, "staff", True, key, api_port, web, f"http://{HOST}:{web}/club"):
            subprocess.run(["node", "tests/club-web/stand/signed-late.mjs"], cwd=ROOT, env=clean,
                           input=json.dumps(args), text=True, encoding="utf-8", check=True)
        for time in (delayed, latest):
            await_player_notices(api, time["date"], {("move", time["start"], time["court"])})

    run(folder, clean, delayed_reply)
    verify_restart(plan["latest"], version=5, receipts=10, delivered=4)
    print("D2 late reply: original price on version 4, current booking on version 5, two staff moves, "
          "two reads on simulated tab returns, one manual recheck, no replay and 13 tables stable across restart.",
          flush=True)


def start_restart_browser(clean, script, data):
    browser = subprocess.Popen(["node", f"tests/club-web/stand/{script}.mjs"], cwd=ROOT, env=clean,
                               stdin=subprocess.PIPE, text=True, encoding="utf-8")
    try:
        with browser.stdin as stream:
            stream.write(json.dumps(data))
        deadline = time.monotonic() + 60
        while not (Path(data["markers"]) / "submitted").exists():
            require(browser.poll() is None, "Client tabs closed before losing the response")
            require(time.monotonic() < deadline, "Client submissions timed out")
            time.sleep(0.1)
        return browser
    except BaseException:
        stop_restart_browser(browser, data["markers"])
        raise


def stop_restart_browser(browser, markers):
    if browser is not None and browser.poll() is None:
        (Path(markers) / "stop").touch()
        try:
            browser.wait(timeout=10)
        except subprocess.TimeoutExpired:
            browser.kill()
            browser.wait()


def seat_providers(desk, owner, run, *, accepting):
    settings = desk("/options", dict(actor="owner", action="read"), owner)
    choices = dict(settings["choices"], localPay=accepting, tBank=accepting, yooKassa=not accepting)
    desk("/options", dict(actor="owner", run=run, revision=settings["revision"],
                          **command("save", choices=choices)), owner)


def prepare_paid_invitation(desk, admin, guest, player, run, fresh, terms):
    free = next(s for s in fresh["slots"] if s["date"] == fresh["days"][5] and s["available"])
    at = {k: free[k] for k in ("date", "start", "court")}
    fee = 100050
    create = command("create", **at, coach=False, terms=dict(terms, fee=fee))
    game = desk("/play", dict(actor="admin", run=run, command=create), admin)["changed"]

    def send(post, actor, action, revision, **fields):
        cmd = command(action, id=game, revision=revision, **fields)
        return post("/play", dict(actor=actor, run=run, requireClient=True, command=cmd))

    send(guest, "guest", "join", 1, fee=fee, provider="local")
    send(player, "player", "wait", 2)
    send(guest, "guest", "leave", 3)
    board = player("/play", dict(actor="player", requireClient=True))
    offered, = [g for g in board["board"] if g["id"] == game]
    require(offered["offer"] and offered["count"] == 0 and offered["revision"] == 4,
            "The player must hold the only available seat")
    return dict(**at, game=game, offer=offered["offer"]["id"], fee=fee)


def seat_statement(desk, finance, paid, *, wait=False):
    # Compare both sides of the handoff. The first customer is refunded asynchronously.
    deadline = time.monotonic() + 32
    while True:
        report = desk("/report", dict(actor="finance", date=paid["date"]), finance)
        rows = [r for r in report["rows"] if r["seat"] and r["start"] == paid["start"]]
        require(len(rows) == 2 and len({r["number"] for r in rows}) == 2
                and all(r["matched"] and r["price"] == paid["fee"] for r in rows),
                "Expected two separate, reconciled seat records")
        status = sorted((r["provider"], r["payment"]) for r in rows)
        if status == [("local", "refunded"), ("tbank", "paid")]:
            return rows
        require(wait and status == [("local", "requested"), ("tbank", "paid")] and time.monotonic() < deadline,
                "Wrong seat payment or missing refund")
        time.sleep(0.3)


def check_seat_orders(folder, clean):
    # Count the actual commitments, independently of the current roster and the finance projection.
    result = offline(folder, clean, b"""BEGIN READ ONLY;
        SELECT count(*) AS seat_orders FROM club.payment_order WHERE kind='seat';
        SELECT count(*) FILTER (WHERE l.actor='guest' AND l.action='join' AND l.revision=2
                    AND o.provider='local' AND o.closed AND a.amount=o.amount) AS returned,
               count(*) FILTER (WHERE l.actor='player' AND l.action='accept' AND l.revision=5
                    AND o.provider='tbank' AND NOT o.closed AND a.seat_id IS NULL) AS accepted,
               count(DISTINCT l.game_id) AS games
        FROM club.play_log l
        JOIN club.payment_order o ON (o.tenant,o.venue,o.entry_id,o.item_id,o.customer,o.request_id,o.revision)
            =(l.tenant,l.venue,l.game_id,l.seat_id,l.actor,l.request_id,l.revision)
        JOIN club.payment_event e ON (e.tenant,e.venue,e.order_id)=(o.tenant,o.venue,o.id)
        LEFT JOIN club.game_refund_ack a ON (a.tenant,a.venue,a.game_id,a.seat_id)=(l.tenant,l.venue,l.game_id,l.seat_id)
        WHERE (l.tenant,l.venue,l.amount)=(1,1,100050) AND o.kind='seat' AND o.state='confirmed'
          AND l.provider=o.provider AND l.amount=o.amount AND o.currency='RUB'
          AND (e.provider,e.provider_payment,e.amount,e.currency)=(o.provider,o.provider_payment,o.amount,o.currency)
          AND e.outcome='confirmed' AND e.decision='applied';
        COMMIT;""")
    require(all(field in result for field in (b'seat_orders = "2"', b'returned = "1"', b'accepted = "1"',
                                              b'games = "1"')), "Wrong seat payment, event or refund count")


def check_signed_queues(folder, clean):
    """Run after the calendar totals have been verified. Keep the two games on separate days."""
    codes = credentials(folder.with_suffix(".txt"))
    targets = {}
    lesson = {}
    paid = {}
    requests = {}
    web = port()
    url = f"http://{HOST}:{web}/club"
    browser = None

    def matching(calendar):
        return [r for r in calendar["bookings"] if all(r[k] == lesson[k] for k in ("date", "start", "court"))]

    def prepare(api_port, key):
        nonlocal browser
        api = Club(api_port, key)
        calendar = api.read("player")
        post, login = staff_client(api, codes)
        admin = login(2)
        target = dict(date=calendar["days"][2], start="10:00", court=1, coach=False)
        policy = dict(order="fifo", minutes=15, rejoin=True)
        terms = dict(minimum=1, capacity=1, cutoffMinutes=60, fee=0, seats=policy)
        for path, rules in (("/play", dict(terms=terms)), ("/lines", dict(policy=policy))):
            cmd = command("create", **target, **rules)
            targets[path] = post(path, dict(actor="admin", run=api.run, command=cmd), admin)["changed"]
        customer_login(api, post, "guest")
        join = command("join", id=targets["/play"], revision=1, fee=0)
        post("/play", dict(actor="guest", run=api.run, command=join, requireClient=True))
        requests["/play"] = ("guest", join)
        args = dict(web=web, game=targets["/play"], line=targets["/lines"])
        with web_server(clean, "staff", True, key, api_port, web, url):
            subprocess.run(["node", "tests/club-web/stand/signed-queues.mjs"], cwd=ROOT, env=clean,
                           input=json.dumps(args), text=True, encoding="utf-8", check=True)

            # Only add a second line after the two public tabs have finished their checks.
            client = Club(api_port, key)
            player, _ = staff_client(client, codes)
            customer_login(client, player, "player")
            fresh = client.read("player")
            free = next(s for s in fresh["slots"] if s["date"] in fresh["days"][1:5] and s["available"]
                        and s["withCoach"] and s.get("availableCoaches") and s["coachedPrice"] > s["price"])
            at = {k: free[k] for k in ("date", "start", "court")}
            desk, access = staff_client(Club(api_port, key), codes)
            owner = access(0)
            seat_providers(desk, owner, api.run, accepting=True)
            paid.update(prepare_paid_invitation(desk, admin, post, player, api.run, fresh, terms))
            repair = desk("", dict(actor="admin", run=api.run, command=command("repair", **at)), admin)["result"]
            create = command("create", **at, coach=True, policy=policy)
            line = desk("/lines", dict(actor="admin", run=api.run, command=create), admin)["changed"]
            wait = command("wait", id=line, revision=1)
            player("/lines", dict(actor="player", run=client.run, requireClient=True, command=wait))
            requests["/lines"] = ("player", wait)
            desk("", dict(actor="admin", run=api.run, command=command("cancel", repair)), admin)
            lesson.update(**at, line=line, price=free["coachedPrice"], courtPrice=free["price"])
            browser = start_restart_browser(clean, "wait-restart",
                                            dict(web=web, markers=markers, requests=requests, paid=paid, **lesson))
            await_player_notices(client, at["date"], {("book", at["start"], at["court"])})
            saved, = matching(client.read("player"))
            require(saved["coach"] and saved["price"] == lesson["price"] and saved["status"] == "confirmed"
                    and saved["payment"] == "unpaid", "Unexpected invitation booking")
            lesson["number"] = saved["number"]

            seat_providers(desk, owner, api.run, accepting=False)
            paid["statement"] = seat_statement(desk, access(6), paid, wait=True)
            # The live total stays the same, but the original receipt must still show a coach surcharge.
            plan = desk("/tariffs", dict(actor="owner", action="read"), owner)
            hour = int(at["start"][:2])
            band = {"from": at["date"], "through": at["date"], "days": list(range(1, 8)), "court": at["court"],
                    "start": hour, "end": hour + 1, "price": lesson["price"], "coach": 0}
            desk("/tariffs", dict(actor="owner", run=api.run, revision=plan["revision"],
                                  **command("add", band=band)), owner)

    def verify(api_port, key):
        with web_server(clean, "staff", True, key, api_port, web, url):
            (Path(markers) / "ready").touch(exist_ok=False)
            require(browser.wait(timeout=60) == 0, "Invitation receipt recovery failed")
        desk, access = staff_client(Club(api_port, key), codes)
        require(seat_statement(desk, access(6), paid) == paid["statement"], "Seat finance changed after verification")
        for actor in ("player", "guest"):
            api = Club(api_port, key)
            post, _ = staff_client(api, codes)
            customer_login(api, post, actor)
            calendar = post("", dict(actor=actor, requireClient=True))["calendar"]
            partition = calendar["clientPartition"]
            require([(r["number"], r["payment"]) for r in matching(calendar)] ==
                    ([(lesson["number"], "unpaid")] if actor == "player" else []), "Wrong invitation calendar")
            for path, target in targets.items():
                author, cmd = requests[path]
                check = dict(actor=actor, run=api.run, requireClient=True, lookup=cmd)
                expected = dict(run=api.run, key=cmd["key"], lookup=True, clientPartition=partition,
                                confirmed=cmd["id"] if actor == author else None)
                require(post(path, check) == expected, "Wrong queue receipt or additional fields")
                unknown = dict(cmd, key=str(uuid4()))
                require(post(path, dict(check, lookup=unknown)) == dict(expected, key=unknown["key"], confirmed=None),
                        "A missing lookup changed the queue")
                post(path, dict(check, command=cmd), expected=400)
                post(path, dict(check, requireClient=False), expected=400)
                post(path, dict(check, run=str(uuid4())), expected=409)
                if actor == author:
                    post(path, dict(check, lookup=dict(cmd, revision=cmd["revision"] + 1)), expected=400)
                    unsigned, _ = staff_client(Club(api_port, key), codes)
                    unsigned(path, check, expected=403)
                board = post(path, dict(actor=actor, requireClient=True))
                require(len(board["board"]) == 2, "Unexpected board after restart")
                row, = [r for r in board["board"] if r["id"] == target]
                require(board["clientPartition"] == partition and row["id"] == target
                        and row["waitingCount"] == 1 and row["waiting"] == (actor == "player")
                        and row["revision"] == (3 if path == "/play" else 2), "Wrong queue after restart")
                if path == "/play":
                    require(row["count"] == 1 and row["registered"] == (actor == "guest"), "Seat changed")
                    seat, = [r for r in board["board"] if r["id"] == paid["game"]]
                    require(board["providers"] == ["yookassa"] and seat["count"] == 1 and seat["revision"] == 5
                            and seat["registered"] == (actor == "player") and not seat.get("offer")
                            and seat["refunded"] == (paid["fee"] if actor == "guest" else 0),
                            "Wrong payment option, seat or private refund after restart")
                else:
                    invite, = [r for r in board["board"] if r["id"] == lesson["line"]]
                    require(invite["booked"] == (actor == "player") and not invite.get("offer")
                            and invite["courtPrice"] == invite["price"] == lesson["price"], "Wrong live quote")

    with TemporaryDirectory(prefix="migo-invitation-") as markers:
        try:
            run(folder, clean, prepare)
            check_seat_orders(folder, clean)
            protected = ("court_line", "line_log", "game", "play_log", "game_refund", "game_refund_ack",
                         "options", "payment_issue")
            before = evidence(folder, clean, protected)
            run(folder, clean, verify)
            require(before == evidence(folder, clean, protected), "Invitation recovery changed protected tables")
        finally:
            stop_restart_browser(browser, markers)
    print("D2 invitation restart: new live split, one unpaid lesson and 19 tables unchanged.", flush=True)
    print("D2 paid handoff: original simulator refund for guest and T-Bank seat for player, two finance rows intact.",
          flush=True)
    print("D2 queue journals: both authors, unknown keys, guest isolation, mixed requests, unsigned and stale reads OK.",
          flush=True)
    print("D2 queues after restart: one player in each queue and one guest in the game.", flush=True)


def check_client_restart(clean):
    """Keep the original Chrome tabs open while both the local API and web process restart."""
    web = port()
    url = f"http://{HOST}:{web}/club"
    browser = None

    def submit(api_port, key):
        nonlocal browser
        api = Club(api_port, key)
        calendar = api.read("player")
        require(not calendar.get("clientPartition") and not api.read("guest").get("clientPartition"),
                "Both demo profiles must start without a personal binding")
        day = calendar["days"][-1]
        free = [s for s in calendar["slots"] if s["date"] == day and s["available"]]
        require(len(free) >= 2 and calendar["providers"] == ["local"], "Need two free courts and a simulator")
        offered = [s for s in free if s["withCoach"] and s.get("availableCoaches")]
        require(offered, "A signed player needs a lesson with a named trainer")
        first = offered[0]
        second = next(s for s in free if s != first)
        coach_id = first["availableCoaches"][0]
        trainer, = [t for t in calendar["coaches"] if t["id"] == coach_id and t["enabled"]]
        guest = api.write("guest", command("book", **choice(calendar, day, second["start"], second["court"])))
        data = dict(web=web, markers=markers, day=day, start=first["start"], court=first["court"],
                    price=first["coachedPrice"], courtPrice=first["price"], coachId=coach_id,
                    coachName=trainer["name"], guestNumber=guest["number"], guestPrice=second["price"])
        with web_server(clean, "staff", True, key, api_port, web, url):
            browser = start_restart_browser(clean, "client-restart", data)
            await_player_notices(api, day, {("book", first["start"], first["court"])})
            saved, = api.read("player")["bookings"]
            require((saved["date"], saved["start"], saved["court"], saved["coachId"], saved["price"]) ==
                    (day, first["start"], first["court"], coach_id, first["coachedPrice"]),
                    "The committed lesson differs from the signed player's selection")
            await_player_notices(api, day, {("book", second["start"], second["court"]),
                                            ("pay", second["start"], second["court"])}, "guest")

    def recover(api_port, key):
        with web_server(clean, "staff", True, key, api_port, web, url):
            (Path(markers) / "ready").touch(exist_ok=False)
            require(browser.wait(timeout=60) == 0, "Client receipt recovery failed")

    with TemporaryDirectory(prefix="migo-client-tabs-") as markers:
        # seed_review deliberately archives the guest in the notice fixture. Keep that proof intact.
        folder = Path(markers).resolve() / "clients"
        try:
            run(folder, clean, submit, version=5)
            protected = ("outbox", "inbox")
            before = evidence(folder, clean, protected)
            run(folder, clean, recover)
            require(before == evidence(folder, clean, protected), "Client recovery changed protected tables")
            check_signed_race(folder, clean)
            check_signed_queues(folder, clean)
        finally:
            stop_restart_browser(browser, markers)
    print("D2 client restart: 13 tables unchanged after both clients signed in again and recovered receipts.", flush=True)


def check_admin_decision_restart(clean):
    """Keep separate administrator tabs for an unacknowledged cancellation and creation across restart."""
    browser = None
    web = port()
    url = f"http://{HOST}:{web}/club"
    saved = {}

    def check_creation(api, post, login, target):
        games = post("/play", dict(actor="admin"), login(2))["board"]
        require(len(games) == 2, "Expected the original game and one new game")
        created, = [g for g in games if g["date"] == target]
        require(created["phase"] == "open" and created["revision"] == 1 and created["count"] == 0
                and (created["start"], created["court"], created["coachId"]) == ("13:00", 1, 6)
                and created["terms"] == dict(minimum=2, capacity=4, fee=75000, cutoffMinutes=60,
                                             seats=dict(order="manual", minutes=15, rejoin=False)),
                "Wrong game settings after loss of reply")
        trainer, = post("", dict(actor="coach"), login(5))["calendar"]["bookings"]
        require(trainer["id"] == created["id"] and trainer["status"] == "confirmed"
                and not post("", dict(actor="coach"), login(4))["calendar"]["bookings"]
                and not slot(api.read("player"), target, "13:00", 1)["available"]
                and 6 not in slot(api.read("player"), target, "13:00", 2)["availableCoaches"],
                "Named game missing from its trainer schedule or resources reused")
        return games, trainer

    def prepare(api_port, key):
        nonlocal browser
        codes = credentials(folder.with_suffix(".txt"))
        api = Club(api_port, key)
        day, target = api.read("player")["days"][3:5]
        post, login = staff_client(api, codes)
        admin, finance = login(2), login(6)
        partition = post("/staff", dict(action="current"), admin)["calendarPartition"]
        terms = dict(minimum=2, capacity=2, cutoffMinutes=60, fee=47000,
                     seats=dict(order="fifo", minutes=15, rejoin=True))
        create = command("create", date=day, start="14:00", court=2, coach=False, shortWindow=True, terms=terms)
        game = post("/play", dict(actor="admin", run=api.run, command=create), admin)["changed"]
        join = command("join", id=game, revision=1, fee=terms["fee"], provider="local")
        post("/play", dict(actor="player", run=api.run, command=join))

        def board():
            row, = [g for g in post("/play", dict(actor="admin"), admin)["board"] if g["id"] == game]
            return row

        # Use the same one-minute club deadline as check_play_queues, without editing the database clock.
        deadline = time.monotonic() + 70
        while (row := board())["phase"] == "open":
            require(time.monotonic() < deadline, "Missing administrator decision window")
            time.sleep(0.5)
        require(row["id"] == game and row["phase"] == "decision" and row["count"] == 1 and row["canHold"],
                "Expected one confirmed participant and both decisions")
        with web_server(clean, "staff", True, key, api_port, web, url):
            browser = start_restart_browser(clean, "play-decision", dict(
                web=web, markers=markers, admin=codes[2], peer=codes[3], partition=partition,
                game=game, revision=row["revision"], run=api.run, target=target))
            deadline = time.monotonic() + 32
            while not (closed := board())["refunded"]:
                require(time.monotonic() < deadline, "Training refund not acknowledged")
                time.sleep(0.3)
            require(closed["phase"] == "cancelled" and closed["count"] == closed["waitingCount"] == 0
                    and closed["revision"] == row["revision"] + 1 and not closed["reserved"]
                    and closed["refunded"] == 47000 and closed["refunds"] == 0
                    and slot(api.read("player"), day, "14:00", 2)["available"], "Wrong outcome for the cancellation")
            ticket, = post("/report", dict(actor="finance", date=day), finance)["rows"]
            require(ticket["seat"] and ticket["price"] == 47000 and ticket["matched"]
                    and ticket["payment"] == "refunded", "Expected one reconciled seat refund")
            games, trainer = check_creation(api, post, login, target)
            require(games[0] == closed, "Lost cancellation after creation")
            saved.update(day=day, ticket=ticket, board=games, trainer=trainer, target=target)

    def verify(api_port, key):
        with web_server(clean, "staff", True, key, api_port, web, url):
            (Path(markers) / "ready").touch(exist_ok=False)
            require(browser.wait(timeout=60) == 0, "Administrator decision recovery failed")
        api = Club(api_port, key)
        post, login = staff_client(api, credentials(folder.with_suffix(".txt")))
        games, trainer = check_creation(api, post, login, saved["target"])
        require(games == saved["board"] and trainer == saved["trainer"]
                and post("/report", dict(actor="finance", date=saved["day"]), login(6))["rows"] == [saved["ticket"]]
                and slot(api.read("player"), saved["day"], "14:00", 2)["available"],
                "Decision recovery changed the game, court availability or refund")

    with TemporaryDirectory(prefix="migo-underfill-") as markers:
        folder = Path(markers).resolve() / "club"
        try:
            run(folder, clean, prepare, version=5)
            tables = ("game", "play_log", "game_refund", "game_refund_ack", "payment_issue", "court_line", "line_log")
            before = evidence(folder, clean, tables)
            run(folder, clean, verify)
            require(before == evidence(folder, clean, tables), "Decision recovery changed protected data")
        finally:
            stop_restart_browser(browser, markers)
    print("D2 decision restart: one reconciled refund, court released and 18 tables unchanged.", flush=True)
    print("D2 creation restart: one game on the selected court and trainer schedule, no duplicate reservation.", flush=True)


def check_manual_restart(clean):
    """Two pending invitations in one administrator tab. Only the game seat is taken before restart."""
    browser = None
    web = port()
    url = f"http://{HOST}:{web}/club"
    saved = {}
    paths = (("play", "/play", "seat"), ("wait", "/lines", "court"))

    def prepare(api_port, key):
        nonlocal browser
        codes = credentials(folder.with_suffix(".txt"))
        api = Club(api_port, key)
        day = api.read("player")["days"][3]
        post, login = staff_client(api, codes)
        admin = login(2)
        partition = post("/staff", dict(action="current"), admin)["calendarPartition"]

        def send(path, actor, cmd):
            result = post(path, dict(actor=actor, run=api.run, command=cmd), admin if actor == "admin" else None)
            if not path:
                return result["result"]
            row, = result["board"]
            return row

        policy = dict(order="manual", minutes=15, rejoin=True)
        terms = dict(minimum=1, capacity=1, cutoffMinutes=60, fee=0, seats=policy)
        game = send("/play", "admin", command("create", date=day, start="14:00", court=1, coach=False, terms=terms))
        send("/play", "player", command("join", id=game["id"], revision=1, fee=0))
        send("/play", "guest", command("wait", id=game["id"], revision=2))
        left = send("/play", "player", command("leave", id=game["id"], revision=3))
        at = dict(date=day, start="16:00", court=2)
        repair = send("", "admin", command("repair", **at))
        line = send("/lines", "admin", command("create", **at, coach=False, policy=policy))
        queued = send("/lines", "guest", command("wait", id=line["id"], revision=1))
        send("", "admin", command("cancel", repair))
        targets = {section: dict(queue=queue, id=row["id"], revision=row["revision"])
                   for (section, _, queue), row in zip(paths, (left, queued), strict=True)}
        with web_server(clean, "staff", True, key, api_port, web, url):
            browser = start_restart_browser(clean, "manual-invite", dict(
                web=web, markers=markers, admin=codes[2], peer=codes[3], targets=targets, run=api.run, partition=partition))
            commands = json.loads((Path(markers) / "commands.json").read_text(encoding="utf-8"))
            saved.update(partition=partition, commands=commands, admin=admin, day=day)
            saved["created"] = created_line(post)
            for section, path, _ in paths:
                row, = [r for r in post(path, dict(actor="guest"))["board"] if r["id"] == targets[section]["id"]]
                require(row["offer"] and row["id"] == targets[section]["id"] and
                        row["revision"] == targets[section]["revision"] + 1 and
                        not any(r["offer"] for r in post(path, dict(actor="player"))["board"]),
                        "Missing or misdirected offer")
                if path == "/play":
                    row = send(path, "guest", command("accept", id=row["id"], revision=row["revision"],
                                                       offer=row["offer"]["id"], fee=0))
                    require(row["registered"] and not row["reserved"] and row["count"] == 1, "Seat not taken")
                saved[section] = row

    def created_line(post):
        lines = post("/lines", dict(actor="guest"))["board"]
        row, = [r for r in lines if r["id"] == saved["commands"]["creation"]["id"]]
        require(len(lines) == 2 and row["date"] == saved["day"] and row["start"] == "14:00" and row["court"] == 1
                and row["coach"] and not row["free"] and row["revision"] == 1 and row["waitingCount"] == 0
                and row["policy"] == dict(order="manual", minutes=25, rejoin=False), "Wrong new court queue")
        return row

    def journal(post, run_id, who, *, author):
        partition = post("/staff", dict(action="current"), who)["calendarPartition"]
        require((partition == saved["partition"]) == author, "Wrong administrator namespace")
        creation = saved["commands"]["creation"]
        cmd = creation["command"]
        read = dict(actor="admin", run=run_id, lookup=cmd)
        expected = dict(key=cmd["key"], lookup=True, run=run_id, calendarPartition=partition,
                        confirmed=creation["id"] if author else None, queue="court")
        require(post("/lines", read, who) == expected, "Court queue creation leaked or missing")
        for changed in (dict(cmd, coach=False), dict(cmd, court=2), dict(cmd, start="15:00"),
                        dict(cmd, policy=dict(cmd["policy"], minutes=10)),
                        dict(cmd, policy=dict(cmd["policy"], order="fifo")),
                        dict(cmd, policy=dict(cmd["policy"], rejoin=True))):
            reply = post("/lines", dict(read, lookup=changed), who, 400 if author else 200)
            if not author:
                require(reply == expected, "Foreign creator identified a court queue")
        if author:
            post("/lines", read, expected=403)
            post("/lines", read, saved["admin"], 403)
            post("/lines", dict(read, command=cmd), who, 400)
            post("/lines", dict(read, run=str(uuid4())), who, 409)
        for section, path, queue in paths:
            cmd = saved["commands"][section]
            read = dict(actor="admin", run=run_id, lookup=cmd)
            expected = dict(key=cmd["key"], lookup=True, run=run_id, calendarPartition=partition,
                            confirmed=cmd["id"] if author else None,
                            invitation=dict(queue=queue, nominee="guest", revision=cmd["revision"]))
            require(post(path, read, who) == expected, "Wrong invitation lookup")
            other = "/play" if section == "wait" else "/lines"
            require(post(other, read, who)["confirmed"] is None, "Invitation crossed queues")
            for changed in (dict(cmd, nominee="player"), dict(cmd, revision=cmd["revision"] + 1),
                            dict(cmd, id=str(uuid4()))):
                reply = post(path, dict(read, lookup=changed), who, 400 if author else 200)
                if not author:
                    require(reply == dict(expected, invitation=dict(queue=queue, nominee=changed["nominee"],
                                                                   revision=changed["revision"])),
                            "Different author identified an invitation")
            if author:
                post(path, read, expected=403)
                post(path, read, saved["admin"], 403)
                post(path, dict(read, command=cmd), who, 400)
                post(path, dict(read, run=str(uuid4())), who, 409)

    def verify(api_port, key):
        with web_server(clean, "staff", True, key, api_port, web, url):
            (Path(markers) / "ready").touch(exist_ok=False)
            require(browser.wait(timeout=60) == 0, "Manual invitation recovery failed")
        api = Club(api_port, key)
        api.read("player")
        post, login = staff_client(api, credentials(folder.with_suffix(".txt")))
        journal(post, api.run, login(2), author=True)
        journal(post, api.run, login(3), author=False)
        coach = login(5)
        require(created_line(post) == saved["created"], "Changed queue after recovering a lost creation")
        post("/lines", dict(actor="admin", run=api.run, lookup=saved["commands"]["creation"]["command"]), coach, 403)
        for section, path, _ in paths:
            post(path, dict(actor="admin", run=api.run, lookup=saved["commands"][section]), coach, 403)
            board = post(path, dict(actor="guest"))["board"]
            require(len(board) == (1 if section == "play" else 2) and saved[section] in board and
                    not any(r["offer"] for r in post(path, dict(actor="player"))["board"]),
                    "Changed recipient, accepted seat, offer token or deadline")

    def foreign(api_port, key):
        api = Club(api_port, key)
        api.read("player")
        post, login = staff_client(api, credentials(other.with_suffix(".txt")))
        admin = login(2)
        journal(post, api.run, admin, author=False)
        for _, path, _ in paths:
            require(not post(path, dict(actor="admin"), admin)["board"], "Foreign queue materialized")

    with TemporaryDirectory(prefix="migo-invitations-") as markers:
        folder, other = (Path(markers).resolve() / name for name in ("club", "other"))
        try:
            run(folder, clean, prepare, version=5)
            tables = ("game", "play_log", "game_refund", "game_refund_ack", "payment_issue", "court_line", "line_log")
            before = evidence(folder, clean, tables)
            run(folder, clean, verify)
            require(before == evidence(folder, clean, tables), "Invitation recovery changed protected data")
            run(other, clean, foreign, version=5)
        finally:
            stop_restart_browser(browser, markers)
    print("D2 invitation restart: seat taken, court offer unchanged, 18 tables stable, peer and second club isolated.",
          flush=True)
    print("D2 court queue restart: one coached line, exact policy, peer and second club isolated.", flush=True)


def check_tariff_restart(clean):
    """Keep the original reprice outside the latest twelve decisions and restart the D2 stand."""
    browser = None
    web = port()
    url = f"http://{HOST}:{web}/club"
    saved = {}

    def policy(post, owner, run_id, revision, enabled):
        body = dict(actor="owner", action="policy", run=run_id, revision=revision, key=str(uuid4()),
                    policy=dict(adminEdit=enabled, sameDay=False))
        require(post("/tariffs", body, owner)["saved"] == revision + 1, "Missing owner decision")

    def check_request(run_id):
        ref = saved["ref"]
        return dict(actor="admin", action="lookup", lookup=ref["action"], revision=ref["revision"],
                    key=ref["key"], run=run_id)

    def prepare(api_port, key):
        nonlocal browser
        codes = credentials(folder.with_suffix(".txt"))
        api = Club(api_port, key)
        day = api.read("player")["days"][3]
        post, login = staff_client(api, codes)
        owner, admin = login(0), login(2)
        policy(post, owner, api.run, 1, True)
        band = {"from": day, "through": day, "days": list(range(1, 8)), "start": 10, "end": 11,
                "court": 1, "price": 160000, "coach": 50000}
        post("/tariffs", dict(actor="owner", action="add", revision=2, key=str(uuid4()), run=api.run,
                              band=band), owner)
        partition = post("/tariffs", dict(actor="admin", action="read"), admin)["tariffPartition"]
        with web_server(clean, "staff", True, key, api_port, web, url):
            browser = start_restart_browser(clean, "tariff-recovery", dict(web=web, markers=markers,
                admin=codes[2], peer=codes[3], run=api.run, partition=partition))
            ref = json.loads((Path(markers) / "commands.json").read_text(encoding="utf-8"))
            saved.update(partition=partition, ref=ref, admin=admin, run=api.run)
            for revision in range(4, 18):
                policy(post, owner, api.run, revision, revision % 2 == 1)
                if revision == 4:
                    post("/tariffs", check_request(api.run), admin, 403)

    def inspect(post, run_id, who, version, *, author=False):
        view = post("/tariffs", dict(actor="admin", action="read"), who)
        scope = view["tariffPartition"]
        require((scope == saved["partition"]) == author and view["canEdit"], "Unexpected tariff editor")
        body = check_request(run_id)
        expected = dict(actor="admin", tariffPartition=scope, run=run_id, key=body["key"], lookup="reprice",
                        saved=4 if author else None, revision=version)
        require(post("/tariffs", body, who) == expected, "Wrong personal tariff receipt")
        if author:
            require(view["rules"][0]["band"]["price"] == 187654 and
                    [row["revision"] for row in view["history"]] == list(range(18, 6, -1)), "Changed tariff")
            post("/tariffs", body, expected=403)
            post("/tariffs", body, saved["admin"], 403)
            post("/tariffs", dict(body, run=saved["run"]), who, 409)
            post("/tariffs", dict(body, lookup="add"), who, 400)
            post("/tariffs", dict(body, band=view["rules"][0]["band"]), who, 400)

    def verify(api_port, key):
        with web_server(clean, "staff", True, key, api_port, web, url):
            (Path(markers) / "ready").touch(exist_ok=False)
            require(browser.wait(timeout=60) == 0, "Tariff recovery failed")
        api = Club(api_port, key)
        api.read("player")
        post, login = staff_client(api, credentials(folder.with_suffix(".txt")))
        inspect(post, api.run, login(2), 18, author=True)
        inspect(post, api.run, login(3), 18)
        post("/tariffs", check_request(api.run), login(5), 403)

    def foreign(api_port, key):
        api = Club(api_port, key)
        api.read("player")
        post, login = staff_client(api, credentials(other.with_suffix(".txt")))
        policy(post, login(0), api.run, 1, True)
        inspect(post, api.run, login(2), 2)

    with TemporaryDirectory(prefix="migo-tariff-recovery-") as markers:
        folder, other = (Path(markers).resolve() / name for name in ("club", "other"))
        try:
            run(folder, clean, prepare, version=5)
            before = evidence(folder, clean)
            run(folder, clean, verify)
            require(before == evidence(folder, clean), "Tariff recovery changed protected data")
            run(other, clean, foreign, version=5)
        finally:
            stop_restart_browser(browser, markers)
    print("D2 tariff restart: revocation, author, peer and second club checked, 11 tables stable.", flush=True)


def check():
    clean = clean_environment()
    for name in ("NODE_PATH", "NODE_OPTIONS", "DEBUG", "PWDEBUG"):
        clean.pop(name, None)
    with TemporaryDirectory(prefix="migo-inbox-browser-") as temp:
        folder = Path(temp).resolve() / "club"
        run(folder, clean, lambda *_: None, version=5)
        codes = credentials(folder.with_suffix(".txt"))
        require(len(codes) == 8, "Unexpected test roster")
        days = []

        def prices(api_port, key):
            days.extend(Club(api_port, key).read("player")["days"][2:6])
            require(len(days) == 4, "Four future club dates required")
            web = port()
            with web_server(clean, "staff", True, key, api_port, web, f"http://{HOST}:{web}/club/staff"):
                subprocess.run(["node", "tests/club-web/stand/tariff-revisions.mjs"], cwd=ROOT, env=clean,
                               input=json.dumps(dict(web=web, owner=codes[0], admin=codes[2], days=days)),
                               text=True, encoding="utf-8", check=True)

        # The inbox proof protects the entire tariff log too. Finish all price
        # writes before its baseline and compare every table across both restarts.
        original = evidence(folder, clean, ("outbox",))
        run(folder, clean, prices)
        priced = evidence(folder, clean, ("outbox",))
        require({name for name in original if original[name] != priced[name]} == {"tariff_log"},
                "Tariff edits must change only the tariff log among protected tables")
        seed_review(folder, clean)
        before = evidence(folder, clean, ("outbox",))
        require(before["tariff_log"] == priced["tariff_log"], "Seeding changed tariff history")

        def browser(api_port, key):
            api = Club(api_port, key)
            post, login = staff_client(api, codes)
            notices = api.read("player")["notices"]
            require(len(notices) == 7 and all(n["court"] == 1 for n in notices) and
                    not post("", dict(actor="admin"), login(3))["calendar"]["notices"],
                    "Mismatched or missing starting notice")
            web = port()
            with web_server(clean, "staff", True, key, api_port, web, f"http://{HOST}:{web}/club/staff"):
                subprocess.run(["node", "tests/club-web/stand/notice-recovery.mjs"], cwd=ROOT, env=clean,
                               input=json.dumps(dict(web=web, owner=codes[0], admin=codes[2])),
                               text=True, encoding="utf-8", check=True)

        def restart(api_port, key):
            api = Club(api_port, key)
            post, login = staff_client(api, codes)
            reviewer, recipient = login(1), login(3)
            path = "/staff/notice"
            policy = post(path, dict(actor="owner", action="options"), reviewer)
            require(policy["revision"] == 2 and not policy["admin"], "Notice policy lost")
            query = dict(actor="owner", action="list", run=policy["run"], revision=2)
            post(path, dict(query, actor="admin"), recipient, 403)
            head = post(path, query, reviewer)
            tail = post(path, dict(query, before=head["items"][-1]["handle"]), reviewer)
            restored = [x for x in head["items"] + tail["items"] if x["status"] == "repeated"]
            require([(x["recipient"], x["byRole"], x["own"]) for x in restored] ==
                    [("admin", "owner", False), ("player", "admin", False)], "Wrong restoration authors")
            # Losing review access must not remove access to the ordinary admin inbox.
            calendar = api.read("player")
            verify_tariffs(post, reviewer, recipient, calendar, days)
            inboxes = {"player": calendar["notices"],
                       "admin": post("", dict(actor="admin"), recipient)["calendar"]["notices"]}
            require(len(inboxes["player"]) == 8 and len(inboxes["admin"]) == 1 and
                    all(n["court"] == 1 for rows in inboxes.values() for n in rows), "Wrong calendar contents")
            for item in restored:
                hits = [n for n in inboxes[item["recipient"]] if n["date"] == item["starts"][:10]
                        and n["start"] == item["starts"][11:16] and n["kind"] == item["kind"]
                        and n["court"] == item["court"]]
                require(len(hits) == 1 and not hits[0]["deliveries"], "Missing, duplicate or routed message")

        run(folder, clean, browser)
        run(folder, clean, restart)
        require(before == evidence(folder, clean, ("outbox",)), "Inbox recovery changed protected history")
        result = offline(folder, clean, b"""BEGIN READ ONLY;
            SELECT count(*) AS all_messages FROM club.inbox;
            SELECT count(*) AS all_repeats FROM club.notice_repeat;
            SELECT count(*) AS foreign_writes FROM club.inbox WHERE (tenant,venue)<>(1,1);
            SELECT count(*) AS tariff_changes FROM club.tariff_log WHERE revision>1;
            SELECT count(*) AS foreign_prices FROM club.tariff_log WHERE revision>1 AND (tenant,venue)<>(1,1);
            COMMIT;""")
        require(all(row in result for row in (b'all_messages = "10"', b'all_repeats = "2"', b'foreign_writes = "0"')),
                "Browser affected the wrong inbox or site")
        require(b'tariff_changes = "6"' in result and b'foreign_prices = "0"' in result,
                "Unexpected tariff revision in the club, another venue or another club")
        require(inspect_history(folder).recovery == Recovery(1, 1, 0), "Recovery totals or policy disagree")
        print("D2 tariffs after restart: six changes, both authors, two courts, four player days, "
              "no changes at other sites OK.", flush=True)
        print("D2 browser notices after restart: player and admin calendars, two recoveries, "
              "original queue unchanged, two clubs and a branch OK.", flush=True)
        check_booking_conflict(folder, clean, codes, days[2])
        check_history_pages(folder, clean, codes)
        check_original_cost(folder, clean, codes, days[2])
        check_tariff_replacement(folder, clean, codes, days[2])
        check_historical_prices(folder, clean, codes, days[2])
        check_scheduled_stop(folder, clean, codes, days)
    check_client_restart(clean)
    check_admin_decision_restart(clean)
    check_manual_restart(clean)
    check_tariff_restart(clean)


if __name__ == "__main__":
    check()
