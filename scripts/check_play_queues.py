"""Two disposable D2 clubs: seat, court, underfill and confirmed refund across restart."""
from concurrent.futures import ThreadPoolExecutor
from datetime import datetime, timezone
import os
from pathlib import Path
import re
from tempfile import TemporaryDirectory
from threading import Barrier
import time
from types import SimpleNamespace
from uuid import uuid4

import run_local_club as launcher
from check_club_staff import customer_login, staff_client
from check_local_club import Club, choice, command, require, slot
from club_state import installation


def action(name, row, **fields):
    return command(name, id=row["id"], revision=row["revision"], **fields)


def signed_player(port, key, codes):
    client = Club(port, key)
    post, _ = staff_client(client, codes)
    customer_login(client, post, "player")
    return post, dict(actor="player", run=client.run, requireClient=True)


def check_paid_join(port, key, codes, cmd, *, local):
    post, profile = signed_player(port, key, codes)
    partition = post("", dict(actor="player", requireClient=True))["calendar"]["clientPartition"]
    expected = dict(run=profile["run"], clientPartition=partition, key=cmd["key"], lookup=True,
                    confirmed=cmd["id"] if local else None)
    if local:
        expected["seatCharge"] = dict(currency="RUB", amount=47000, provider="local")
    require(partition and post("/play", dict(profile, lookup=cmd)) == expected,
            "Missing original price for a refunded seat or disclosure in a different club")


def check_decision_journal(post, run, who, saved, *, author):
    profile = post("/staff", dict(action="current"), who)
    partition = profile["calendarPartition"]
    require(profile["actor"] == "admin" and partition and (partition == saved["partition"]) == author,
            "Decision namespace must follow its author only")
    # The original game is already cancelled. The staff journal still identifies its creation exactly.
    create = saved["create"]
    query = dict(actor="admin", run=run, lookup=create)
    expected = dict(key=create["key"], lookup=True, run=run, calendarPartition=partition,
                    confirmed=saved["cancel"]["id"] if author else None)
    require(post("/play", query, who) == expected, "Wrong game creation receipt")
    for changed in (dict(create, coachId=5), dict(create, court=1), dict(create, shortWindow=False),
                    dict(create, terms=dict(create["terms"], fee=46000)),
                    dict(create, terms=dict(create["terms"], seats=dict(create["terms"]["seats"], order="manual")))):
        altered = dict(query, lookup=changed)
        if author:
            post("/play", altered, who, 400)
        else:
            require(post("/play", altered, who) == expected, "Another administrator could identify a creation")
    if author:
        post("/play", query, expected=403)
        post("/play", query, saved["admin"], 403)
        post("/play", dict(query, command=create), who, 400)
        post("/play", dict(query, run=str(uuid4())), who, 409)
    for action, alternative in (("hold", "cancel"), ("cancel", "hold")):
        cmd = saved[action]
        read = dict(actor="admin", run=run, lookup=cmd)
        expected = dict(key=cmd["key"], lookup=True, run=run, calendarPartition=partition,
                        confirmed=cmd["id"] if author else None)
        require(post("/play", read, who) == expected, "Wrong administrator decision receipt")
        changed = dict(read, lookup=dict(cmd, action=alternative))
        if author:
            post("/play", changed, who, 400)
            post("/play", dict(read, lookup=dict(cmd, revision=cmd["revision"] + 1)), who, 400)
            post("/play", dict(read, requireClient=True), who, 400)
            post("/play", dict(read, command=cmd), who, 400)
            post("/play", dict(read, run=str(uuid4())), who, 409)
            post("/play", read, expected=403)
            post("/play", read, saved["admin"], 403)
        else:
            require(post("/play", changed, who) == expected, "Decision leak through a modified command")


def enable_test_routes(post, owner, run):
    """Local simulator only. Guest and admin use just the club inbox."""
    for actor, who, telegram, maximum in (("owner", owner, "failed", "delivered"),
                                         ("player", None, "allow", "allow")):
        plan = post("/channels", dict(actor=actor, action="read"), who)["plan"]
        request = dict(plan, actor=actor, action="save", key=str(uuid4()), run=run,
                       preferred="telegram", telegram=telegram, max=maximum)
        updated = post("/channels", request, who)["plan"]
        require(updated == dict(plan, revision=plan["revision"] + 1, preferred="telegram",
                                telegram=telegram, max=maximum), "Wrong simulated route or consent")


def decision_inboxes(api, post, admin, day):
    """After refund settlement seat invitations have expired. Court offers have their own deadline."""
    inboxes = {actor: api.read(actor)["notices"] for actor in ("player", "guest")}
    inboxes["admin"] = post("", dict(actor="admin"), admin)["calendar"]["notices"]
    expected = {
        "player": [("11:00", "game_cancelled"), ("11:00", "refund_requested"), ("12:00", "hold")],
        "guest": [("11:00", "book"), ("11:00", "court_offer")],
        "admin": [(f"{hour}:00", "decision") for hour in (11, 12, 14)],
    }
    fallback = [dict(channel="telegram", outcome="failed"), dict(channel="max", outcome="delivered")]
    for actor, rows in inboxes.items():
        require(sorted((n["start"], n["kind"]) for n in rows) == expected[actor],
                f"Missing, duplicate, expired or misdirected Open Play notice for {actor}")
        for notice in rows:
            require(set(notice) == {"kind", "date", "start", "court", "created", "deliveries"}
                    and notice["date"] == day and notice["court"] == 2,
                    "Wrong notification scope or extra fields")
            require(notice["deliveries"] == (fallback if actor == "player" else []),
                    f"Wrong delivery order or missing consent for {actor}")
    return inboxes


def check_offer_deadlines(club, clean, day, seat, handoff, court):
    """Compare the four private offers with both queues after the last restart."""
    from check_coach_statement import offline

    def expiry(value):
        instant = datetime.fromisoformat(value)
        require(instant.utcoffset() is not None, "Missing offset in offer deadline")
        return instant.astimezone(timezone.utc).strftime("%Y-%m-%d %H:%M:%S.%f")

    expected = [
        f"guest|seat_offer|{day} 10:00|{expiry(seat)}",
        f"guest|seat_offer|{day} 14:00|{expiry(handoff)}",
        f"player|seat_offer|{day} 14:00|{expiry(handoff)}",
        f"guest|court_offer|{day} 11:00|{expiry(court)}",
    ]
    # Expired seats must be absent from the live calendar but still accounted
    # for here. Match by event id so repeated offers cannot stand in for one another.
    output = offline(club, clean, b"""BEGIN READ ONLY;
        SELECT CASE WHEN q.state='done' AND q.court=2 AND q.created<q.expires
                 AND (i.recipient,i.kind,i.starts,i.court,i.created,i.expires)
                   = (q.recipient,q.kind,q.starts,q.court,q.created,q.expires)
            THEN q.recipient || '|' || q.kind || '|' ||
                 to_char(q.starts AT TIME ZONE 'Asia/Novosibirsk','YYYY-MM-DD HH24:MI') || '|' ||
                 to_char(q.expires AT TIME ZONE 'UTC','YYYY-MM-DD HH24:MI:SS.US')
            ELSE 'inconsistent' END AS offer_snapshot
        FROM club.outbox q LEFT JOIN club.inbox i USING (tenant,venue,id)
        WHERE (q.tenant,q.venue)=(1,1) AND q.kind IN ('seat_offer','court_offer');
        COMMIT;""")
    actual = re.findall(rb'offer_snapshot = "([^"]*)"', output)
    require(sorted(actual) == sorted(row.encode("ascii") for row in expected),
            "Stored seat or court notice disagrees with the offer shown to its recipient")


def usage(post, owner, days, day, booked, cancelled, *, week=False):
    """Seats, holds and invitations never count as additional court hours."""
    selected = None if week else day
    data = post("/report", dict(actor="owner", date=selected), owner)
    dates = days if week else [day]
    expected = []
    lines = ["Дата игры;Корт;Часы брони;Посещения;Часы ремонта;Отмены;Часы без ремонта"]
    for date in dates:
        for court in range(1, 4):
            hours, lost = (booked, cancelled) if date == day and court == 2 else (0, 0)
            expected.append(dict(date=date, court=court, booked=hours, attended=0,
                                 maintenance=0, cancelled=lost, capacity=12))
            lines.append(f"{date};{court};{hours};0;0;{lost};12")
    require(data["actor"] == "owner" and data["date"] == selected and data["days"] == days,
            "Wrong court report period")
    require(data["rows"] == expected and data["csv"].splitlines() == lines,
            f"Court rows or export disagree with {booked} bookings and {cancelled} cancellations")
    require(data["total"] == dict(booked=booked, attended=0, maintenance=0, cancelled=cancelled,
                                  capacity=36*len(dates)), "Wrong court summary")
    return data


def check_court_ownership(api, post, admin, day):
    """Court and coaching must come from the same reservation, even at the same hour."""
    calendar = api.read("guest")
    moment = dict(date=day, start="11:00")
    plain = choice(calendar, day, "11:00", 2)
    coached = choice(calendar, day, "11:00", 2, True)
    lesson = choice(calendar, day, "11:00", 1, True)
    first = api.write("guest", command("book", **plain))
    coached_elsewhere = api.write("guest", command("book", **lesson, coachId=5))

    def lines(actor, cmd=None, status=200):
        return post("/lines", dict(actor=actor, run=api.run, command=cmd), admin if actor == "admin" else None, status)

    def targets(actor):
        return {(r["court"], r["coach"]): r for r in lines(actor)["board"]}

    for court in (1, 2):
        for coach in (False, True):
            lines("admin", command("create", **moment, court=court, coach=coach,
                                   policy=dict(order="fifo", minutes=10, rejoin=True)))
    mine = targets("guest")
    require(len(mine) == 4 and {k for k, r in mine.items() if r["booked"]} == {(1, True), (1, False), (2, False)},
            "A lesson on another court was combined with the plain booking")
    require(not any(r["booked"] for r in targets("player").values()), "Another player inherited court ownership")
    for covered in ((1, True), (1, False), (2, False)):
        require(lines("guest", action("wait", mine[covered]), 409) == {"error": "stale"},
                "A player could queue for their own reservation")
    lines("guest", action("wait", mine[2, True]))
    queued = targets("guest")[2, True]
    require(queued["waiting"] and not queued["booked"] and not queued["offer"], "Missing bundle wait")
    api.write("guest", command("cancel", first))
    offer = targets("guest")[2, True]["offer"]
    require(offer and not targets("player")[2, True]["offer"], "Second trainer failed to release a private offer")
    api.post("player", command("book", **plain), statuses=(409,))
    accept = command("book", **coached, invitation=offer["id"])
    api.post("guest", dict(accept, key=str(uuid4()), coachId=5), statuses=(400,))
    api.post("guest", dict(accept, key=str(uuid4()), price=coached["price"] + 1), statuses=(409,))
    require(targets("guest")[2, True]["offer"] == offer, "Rejected command consumed the coached invitation")
    booking = api.write("guest", accept)
    require(booking["coachId"] == 6 and booking["payment"] == "unpaid" and
            api.write("guest", accept)["id"] == booking["id"], "Wrong trainer or duplicate acceptance")
    lessons = {r["id"]: r["coachId"] for r in api.read("guest")["bookings"] if r["status"] == "confirmed"}
    require(lessons == {coached_elsewhere["id"]: 5, booking["id"]: 6}, "Another court's lesson changed")
    require(all(r["booked"] and not r["waiting"] and not r["reserved"] for r in targets("guest").values()),
            "Accepted bundle did not cover its own court")
    print("D2 court lines: split bookings, own bundle, second coach, private offer and replay OK.")
    return accept


def prepare_seat_handoff(play, at, day, fifo):
    """Keep one active invitation and one waiting player until the registration cutoff."""
    def game(actor, cmd=None):
        return at(play(actor, cmd)["board"], 14)

    create = command("create", date=day, start="14:00", court=2, coach=False, shortWindow=True,
                     terms=dict(minimum=1, capacity=1, fee=0, cutoffMinutes=60, seats=fifo))
    full = game("player", action("join", game("admin", create), fee=0))
    queued = game("guest", action("wait", full))
    game("player", action("leave", queued))
    offered = game("guest")
    require(offered["offer"] and not offered["count"] and offered["offer"]["until"] == offered["deadline"],
            "Missing first seat invitation or wrong cutoff")
    waiting = game("player", action("wait", offered))
    require(waiting["waiting"] and waiting["waitingCount"] == 1 and waiting["reserved"]
            and waiting["offer"] is None, "Next player could see or bypass the invitation")

    old_id = offered["offer"]["id"]
    decline = action("decline", waiting, offer=old_id)
    refused = game("guest", decline)
    next_player = game("player")
    require(refused["revision"] == waiting["revision"] + 1 == next_player["revision"]
            and refused["reserved"] and refused["offer"] is None and refused["canRejoin"]
            and next_player["offer"] and next_player["offer"]["id"] != old_id
            and next_player["offer"]["until"] == next_player["deadline"]
            and next_player["deadline"] == offered["deadline"]
            and not next_player["waitingCount"] and not next_player["count"],
            "Decline did not hand the place to the next player in one revision")
    require(game("guest", decline) == refused, "Replaying the decline changed the queue")
    # Match the current revision so the old invitation itself must be rejected.
    for actor in ("player", "guest"):
        require(play(actor, action("accept", next_player, offer=old_id, fee=0), 409) == {"error": "stale"},
                "A declined invitation still granted a seat")
    require(game("player") == next_player, "A late answer changed the next invitation")
    returned = game("guest", action("wait", refused))
    pending = game("player")
    require(returned["waiting"] and returned["offer"] is None and pending["waitingCount"] == 1
            and pending["offer"] == next_player["offer"] and pending["count"] == 0,
            "Rejoining displaced the current recipient")
    return decline, pending


def check_underfilled_queue(api, play, at, board, pending):
    paused = at(board, 14)
    require(paused["phase"] == "decision" and paused["revision"] == pending["revision"] + 1
            and not paused["reserved"] and not paused["nominees"] and paused["waitingCount"] == 0
            and not slot(api.read("player"), paused["date"], "14:00", 2)["available"],
            "Underfill must stop the seat queue but keep the court")
    for actor in ("player", "guest"):
        card = at(play(actor)["board"], 14)
        require(not card["canHold"] and not card["registered"] and not card["waiting"]
                and card["offer"] is None and not card["reserved"], "Player retained an offer or decision")
    require(play("player", action("accept", paused, offer=pending["offer"]["id"], fee=0), 409)
            == {"error": "stale"}, "An invitation survived the cutoff")
    cancelled = at(play("admin", action("cancel", paused))["board"], 14)
    require(cancelled["phase"] == "cancelled" and cancelled["revision"] == paused["revision"] + 1
            and not cancelled["canHold"] and not cancelled["reserved"] and cancelled["count"] == cancelled["waitingCount"] == 0
            and slot(api.read("player"), paused["date"], "14:00", 2)["available"],
            "Cancelling the empty game failed to release only the court")
    play("player", action("accept", cancelled, offer=pending["offer"]["id"], fee=0), 409)
    play("guest", action("wait", cancelled), 409)
    require(at(play()["board"], 14) == cancelled, "Late commands reopened the cancelled game")
    print("D2 seats: decline, private handoff, rejoin, cutoff with a pending offer and court release OK.")


def check_decision_race(play, at, paused, decision, fee):
    """The same seat request must fail on either side of the decision and during it."""
    hour = int(paused["start"][:2])
    stale = action("join", paused, fee=fee)
    require(play("guest", stale, 409) == {"error": "stale"}, "Registration open before decision")
    gate = Barrier(2)

    def submit(actor, cmd, status):
        gate.wait(timeout=5)
        return play(actor, cmd, status)

    with ThreadPoolExecutor(2) as pool:
        signup = pool.submit(submit, "guest", dict(stale, key=str(uuid4())), 409)
        ruling = pool.submit(submit, "admin", decision, 200)
        require(signup.result() == {"error": "stale"}, "Concurrent request granted a seat")
        result = at(ruling.result()["board"], hour)
    require(play("guest", stale, 409) == {"error": "stale"}, "Old request granted a seat after decision")
    require(result["revision"] == paused["revision"] + 1 and not result["canHold"]
            and not result["reserved"] and result["waitingCount"] == 0
            and result == at(play("admin", decision)["board"], hour), "Decision replay changed the game")
    return result


def check_usage_audit(folder, clean, day, days, expected):
    """Run the same command as an operator, including the refusal path."""
    import subprocess
    import sys
    from check_club_upgrade import snapshot
    from inspect_court_usage import report

    before = snapshot(folder)
    args = [sys.executable, "-B", "-X", "utf8", launcher.ROOT / "scripts/inspect_court_usage.py",
            "--state-dir", folder, "--date", day]
    if days == 7:
        args.append("--week")
    result = subprocess.run(args, env=clean, capture_output=True, timeout=60)
    require(snapshot(folder) == before and not list(folder.parent.glob(".migo-court-usage-*")),
            "Court inspection changed the source or retained a copy")
    if expected is None:
        require(result.returncode == 1 and not result.stdout
                and result.stderr.decode().startswith("Сверка не завершена."), "Expected refusal without totals")
    else:
        require(result.returncode == (0 if expected.consistent else 3) and not result.stderr
                and result.stdout.decode().splitlines() == report(expected, day, days).splitlines(),
                f"Wrong court inspection for {folder.name}, {days} days, status {result.returncode}")


def check_stopped_hours(club, clean, saved):
    from check_coach_statement import offline
    import inspect_court_usage as audit
    from inspect_court_usage import Usage
    from unittest.mock import patch

    day = saved["day"]
    first = saved["week"]["days"][0]
    game_hours = Usage(6, 4, 0, 0, 2, 0, 5, 0, 0, 0)
    with installation(club, None, launcher.ROOT):
        check_usage_audit(club, clean, day, 1, None)
    check_usage_audit(club, clean, first, 7, game_hours)
    check_usage_audit(club, clean, first, 1, Usage(*([0] * 10)))
    check_usage_audit(club.with_name("second"), clean, day, 1, Usage(6, 3, 0, 1, 1, 1, 0, 0, 0, 0))

    # Omit only the occupied court in the read-only test query. Exercise the
    # real comparison on PG18 without changing the report function or grants.
    read = audit.read_report

    def omit_court(db, state, env, sql):
        source = "club.court_hours(1,1,b.lo,b.hi) h"
        require(sql.count(source) == 1, "Missing owner projection")
        return read(db, state, env, sql.replace(source, source + " WHERE h.court_no<>2"))

    with patch.object(audit, "read_report", omit_court):
        require(audit.inspect_usage(club, day) == game_hours._replace(cell_conflicts=1),
                "A missing court was presented as an empty day")

    # Only the disposable cluster after its last restart. Duplicate the same
    # guest UUID in another venue and tenant, without any receipts there.
    foreign = offline(club, clean, b"""BEGIN;
        WITH added AS (
            INSERT INTO club.entry(tenant,venue,id,customer,court,coach,starts,ends,price,status,payment,version)
            SELECT t,v,e.id,'guest',e.court,false,e.starts,e.ends,e.price,'cancelled','unpaid',1
            FROM club.entry e CROSS JOIN (VALUES(1,2),(2,1)) sites(t,v)
            WHERE e.tenant=1 AND e.venue=1 AND e.customer='guest'
            RETURNING id
        ) SELECT count(*) AS foreign_entries FROM added;
        COMMIT;""")
    require(b'foreign_entries = "2"' in foreign, "Missing neighboring scope")
    check_usage_audit(club, clean, day, 1, game_hours)

    # Hour totals still agree with the rows in club.entry. Neither the missing
    # receipt nor the contradictory game phase is visible in those totals.
    offline(club, clean, b"""BEGIN;
        DELETE FROM club.receipt WHERE tenant=1 AND venue=1 AND action='book';
        UPDATE club.game SET roster=jsonb_set(roster,'{Phase}','"running"')
        WHERE tenant=1 AND venue=1 AND roster->>'Phase'='cancelled';
        COMMIT;""")
    check_usage_audit(club, clean, first, 7, game_hours._replace(missing_evidence=1, game_conflicts=2))
    print("Court audit: D2 day/week, two clubs, foreign scopes, repairs, move, missing court, receipt and two games OK.")


def check():
    clean = {k: v for k, v in os.environ.items() if not k.upper().startswith(
        ("PG", "CLUB_", "ASPNETCORE_", "KESTREL__", "CONNECTIONSTRINGS__", "DOTNET_ENVIRONMENT"))}
    with TemporaryDirectory(prefix="migo-queues-") as root:
        club = Path(root).resolve()/"club"
        file = club.with_suffix(".txt")
        saved = {}

        def exercise(port, key):
            codes = re.findall(r"^[0-9a-f]{24}$", file.read_text(encoding="utf-8"), re.MULTILINE)
            require(len(codes) == 8, "Unexpected demo roster")
            api = Club(port, key)
            calendar = api.read("player")
            day = calendar["days"][3]
            post, login = staff_client(api, codes)
            owner, admin, peer, coach, other, finance = (login(i) for i in (0,2,3,5,4,6))

            def hours(booked, cancelled, *, week=False):
                return usage(post, owner, calendar["days"], day, booked, cancelled, week=week)

            def send(path, actor, cmd=None, status=200, who=None):
                user = (who or admin) if actor == "admin" else None
                return post(path, dict(actor=actor, run=api.run, command=cmd), user, status)

            def play(actor="admin", cmd=None, status=200, who=None):
                return send("/play", actor, cmd, status, who)

            def lines(actor="admin", cmd=None):
                return send("/lines", actor, cmd)["board"]

            def at(rows, hour):
                row, = [r for r in rows if r["date"] == day and r["start"] == f"{hour}:00"]
                return row

            def report():
                return post("/report", dict(actor="finance", date=day), finance)

            def timetable(who):
                return post("", dict(actor="coach"), who)["calendar"]["bookings"]

            def check_settled():
                data = report()
                require(data["total"] == dict(collected=47000, requested=0, refunded=47000, net=0,
                                             review=0, discrepancies=0), "Refund not reconciled")
                paid = [r for r in data["rows"] if r["seat"] and r["payment"] == "refunded"]
                require(len(paid) == 1 and paid[0]["matched"] and data["csv"].count(paid[0]["number"]) == 1,
                        "Missing or duplicate refund")
                return data

            if saved:
                require(day == saved["day"], "Club day changed during test")
                check_paid_join(port, key, codes, saved["paid_join"], local=True)
                post("/staff", dict(action="current"), saved["admin"], 403)
                check_decision_journal(post, api.run, peer, saved, author=False)
                check_decision_journal(post, api.run, admin, saved, author=True)
                post("/play", dict(actor="admin", run=api.run, lookup=saved["hold"]), coach, 403)
                post("/play", dict(actor="admin", run=api.run, lookup=saved["create"]), coach, 403)
                print("D2 creation after restart: author only, cancelled game, changed court, trainer, deadline, fee and queue denied.")
                require(play()["board"] == saved["board"], "Game changed on restart")
                before = play("guest")["board"]
                require(play("guest", saved["decline"])["board"] == before,
                        "Replaying the decline after restart revived the seat queue")
                require(play("guest", saved["seat"])["board"] == before and at(before, 10)["registered"],
                        "Seat replay changed the game after restart")
                require(play("admin", saved["cancel"])["board"] == saved["board"], "Cancellation replay changed game")
                require(play("admin", saved["hold"])["board"] == saved["board"], "Hold replay changed game")
                require(api.post("guest", saved["accept"], lookup=True)["result"] == saved["receipt"],
                        "Missing original court receipt")
                require(check_settled() == saved["report"], "Settlement changed after restart")
                require(hours(4, 2, week=True) == saved["week"], "Court usage changed after restart")
                require(timetable(coach) == saved["schedule"] and not timetable(other), "Wrong coach after restart")
                require(lines("guest") == saved["lines"], "Queue changed after restart")
                require(decision_inboxes(api, post, admin, day) == saved["inboxes"],
                        "A replay or restart changed an inbox or its delivery history")
                print("D2 decision inboxes: 8 notices, failed primary, fallback, inbox-only roles and restart OK.")
                require(api.post("guest", saved["other_bundle"], lookup=True)["result"] is None,
                        "Another club's coached receipt crossed the restart")
                return

            post("/report", dict(actor="owner", date=day), finance, 403)
            post("/report", dict(actor="finance", date=day), owner, 403)
            hours(0, 0)
            enable_test_routes(post, owner, api.run)
            fifo = dict(order="fifo", minutes=10, rejoin=True)
            signed, profile = signed_player(port, key, codes)
            for hour, minimum, capacity, fee in ((10,1,1,0),(11,2,2,47000),(12,2,2,0),(13,1,2,0)):
                moment = dict(date=day, start=f"{hour}:00", court=2)
                terms = dict(minimum=minimum, capacity=capacity, cutoffMinutes=60, fee=fee, seats=fifo)
                cmd = command("create", **moment, coach=True, coachId=6, shortWindow=True, terms=terms)
                game = at(play("admin", cmd)["board"], hour)
                if hour == 11:
                    saved["create"] = cmd
                require(game["coachId"] == 6 and game["phase"] == "open", "Wrong coach or game phase")
                registration = action("join", game, fee=fee)
                if fee:
                    paid_join = registration
                    signed("/play", dict(profile, command=paid_join))
                else:
                    play("player", registration)
                if hour in (10, 11):
                    lines("admin", command("create", **moment, coach=False, policy=fifo))
                    target = at(lines(), hour)
                    require(game["id"] != target["id"], "Game and court line share an identity")
                    lines("guest", action("wait", target))

            def join(hour):
                return action("join", at(play("guest")["board"], hour), fee=0)

            play("guest", join(13))
            full = at(play()["board"], 10)
            play("guest", action("wait", full))
            play("player", action("leave", at(play()["board"], 10)))
            offer = at(play("guest")["board"], 10)
            require(offer["offer"] and offer["offer"]["until"] == offer["deadline"]
                    and not at(lines("guest"),10)["offer"], "Wrong seat cutoff or court release")
            require(not slot(api.read("player"), day, "10:00", 2)["available"], "Offered seat freed the court")
            hours(4, 0)
            accept_seat = action("accept", offer, offer=offer["offer"]["id"], fee=0)
            for actor in ("player", "admin"):
                private = at(play(actor)["board"], 10)
                require(private["reserved"] and private["offer"] is None, "Seat invitation visible to another actor")
            require(play("player", dict(accept_seat, key=str(uuid4())), 409) == {"error": "stale"},
                    "Former player used another player's invitation")
            require(play("guest", dict(accept_seat, key=str(uuid4()), offer=str(uuid4())), 409) == {"error": "stale"},
                    "Mismatched invitation accepted")
            gate = Barrier(2)

            def claim_seat(_):
                attempt = dict(accept_seat, key=str(uuid4()))
                gate.wait(timeout=5)
                return attempt, play("guest", attempt, (200, 409))

            with ThreadPoolExecutor(2) as pool:
                claims = list(pool.map(claim_seat, range(2)))
            (accept_seat, won), = [(cmd, result) for cmd, result in claims if "board" in result]
            (lost, conflict), = [(cmd, result) for cmd, result in claims if "error" in result]
            confirmed = at(won["board"], 10)
            require(won["key"] == accept_seat["key"] and confirmed["registered"] and confirmed["count"] == 1
                    and confirmed["revision"] == offer["revision"] + 1 and not confirmed["reserved"]
                    and confirmed["offer"] is None, "Competing claims changed more than one place")
            require(conflict == play("guest", lost, 409) == {"error": "stale"}, "Losing seat claim was replayed")
            require(at(play("guest", accept_seat)["board"], 10) == confirmed, "Seat replay changed the game")
            hours(4, 0)
            print("D2 queues: private seat offer, one of two claims, stale loser and stable winner replay OK.")
            require(not timetable(other) and len(timetable(coach)) == 4, "Expected four named games")
            decline, pending = prepare_seat_handoff(play, at, day, fifo)
            hours(5, 0)
            require(at(play()["board"],11)["phase"] == "open", "Missed the setup window")
            print("D2 queues: seat offer kept the court occupied. Waiting for the one-minute club deadline.")

            deadline = time.monotonic()+70
            while True:
                board = play()["board"]
                if all(row["phase"] != "open" for row in board):
                    break
                require(time.monotonic() < deadline, "Missing deadline transition")
                time.sleep(0.5)
            require([(at(board,h)["count"], at(board,h)["phase"]) for h in range(10,14)] ==
                    [(1,"running"),(1,"decision"),(1,"decision"),(2,"running")], "Wrong N-1, N or N+1 outcome")
            require([at(board, h)["canHold"] for h in range(10, 15)] == [False, True, True, False, True],
                    "Admin decision offered in the wrong phase")
            for actor in ("player", "guest"):
                cards = play(actor)["board"]
                for hour in (11, 12):
                    card = at(cards, hour)
                    require(card["registered"] == (actor == "player") and not card["canHold"]
                            and card["refunds"] == 0, "Incorrect personal state during underfill")
            require(not at(lines("guest"),11)["offer"], "Pending decision released court")
            require(report()["total"]["requested"] == 0, "Early refund")
            hours(5, 0, week=True)
            check_underfilled_queue(api, play, at, board, pending)
            hours(4, 1)
            hold = action("hold", at(board,12))
            reopened = check_decision_race(play, at, at(board,12), hold, 0)
            require(reopened["phase"] == "running" and reopened["count"] == 1, "Hold added a seat")
            held = at(play("guest", join(12))["board"],12)
            require(held["count"] == 2 and held["phase"] == "running", "Holding failed to reopen registration")
            hours(4, 1)
            cancel = action("cancel", at(board,11))
            play("admin", cancel, 403, coach)
            cancelled = check_decision_race(play, at, at(board,11), cancel, 47000)
            require(cancelled["phase"] == "cancelled" and cancelled["count"] == 0 and
                    cancelled["refunds"] == 47000 and cancelled["refunded"] == 0, "Missing refund request")
            play("admin", action("hold", at(board,11)), 409, peer)
            play("guest", join(11), 409)
            print("D2 decisions: registration before, during and after hold/cancel, single revision and replay OK.")
            require(report()["total"] == dict(collected=47000, requested=47000, refunded=0, net=47000,
                                              review=0, discrepancies=0), "Request counted as settled")
            require(slot(api.read("player"), day, "11:00", 1)["availableCoaches"] == [5,6],
                    "Cancelled game did not release its coach")
            target = at(lines("guest"),11)
            require(target["offer"] and not at(lines("guest"),10)["offer"], "Wrong court invitation")
            hours(3, 2)
            court = choice(calendar, day, "11:00", 2)
            accept = command("book", invitation=target["offer"]["id"], **court)
            api.post("player", dict(accept, key=str(uuid4())), statuses=(409,))
            gate = Barrier(2)
            with ThreadPoolExecutor(2) as pool:
                results = list(pool.map(lambda _: api.post("guest", dict(accept, key=str(uuid4())),
                                                           statuses=(200,409), gate=gate), range(2)))
            winner, = [r for r in results if r.get("result")]
            accept["key"] = winner["key"]
            receipt = winner["result"]
            require(api.write("guest", accept)["payment"] == "unpaid", "Court invitation caused a payment")
            hours(4, 2)
            deadline = time.monotonic()+26
            while at(play("player")["board"],11)["refunded"] != 47000:
                require(time.monotonic() < deadline, "Missing simulated refund acknowledgement")
                time.sleep(0.5)
            require(at(play("guest")["board"],11)["refunded"] == 0, "Guest inherited another refund")
            saved.update(admin=admin, day=day, cancel=cancel, hold=hold, board=play()["board"], seat=accept_seat,
                         partition=post("/staff", dict(action="current"), admin)["calendarPartition"],
                         paid_join=paid_join,
                         deadlines=(offer["offer"]["until"], pending["offer"]["until"], target["offer"]["until"]),
                         inboxes=decision_inboxes(api, post, admin, day),
                         accept=accept, receipt=receipt,
                         report=check_settled(), schedule=timetable(coach), lines=lines("guest"),
                         week=hours(4, 2, week=True), decline=decline)

        def independent(port, key):
            codes = re.findall(r"^[0-9a-f]{24}$", other_file.read_text(encoding="utf-8"), re.MULTILINE)
            api = Club(port, key)
            before = api.read("guest")
            post, login = staff_client(api, codes)
            admin, finance = login(2), login(6)
            board = dict(actor="admin", run=api.run)
            check_paid_join(port, key, codes, saved["paid_join"], local=False)
            check_decision_journal(post, api.run, admin, saved, author=False)
            require(not post("/play", board, admin)["board"] and not post("/lines", board, admin)["board"],
                    "Foreign roster, court or seat in new club")
            post("/play", dict(board, command=saved["cancel"]), admin, 403)
            require(post("/play", dict(board, command=saved["hold"]), admin, 403)
                    == {"error": "denied"}, "Foreign decision exposed a game")
            post("/play", dict(board, actor="guest", command=saved["seat"]), None, 403)
            require(post("/play", dict(board, actor="guest", command=saved["decline"]), None, 403)
                    == {"error": "denied"}, "Foreign decline exposed a queue")
            require(api.post("guest", saved["accept"], lookup=True)["result"] is None,
                    "Foreign court receipt in new club")
            require(not post("/report", dict(actor="finance", date=saved["day"]), finance)["rows"],
                    "Foreign payment or refund in new club")
            usage(post, login(0), before["days"], saved["day"], 0, 0, week=True)
            after = api.read("guest")
            require(not before["notices"] and not after["notices"] and not api.read("player")["notices"]
                    and not post("", dict(actor="admin"), admin)["calendar"]["notices"]
                    and post("/channels", dict(actor="player", action="read"))["available"]
                    == {"telegram": False, "max": False}, "Foreign notices or channel policy in new club")
            target = slot(before, saved["day"], "11:00", 2)
            require(target["available"] and slot(after, saved["day"], "11:00", 2) == target and
                    before["bookings"] == after["bookings"] == [] and
                    not post("/play", board, admin)["board"] and not post("/lines", board, admin)["board"],
                    "Foreign request changed new club")
            saved["other_bundle"] = check_court_ownership(api, post, admin, saved["day"])
            day = saved["day"]
            original = api.write("guest", command("book", **choice(before, day, "15:00", 3)))
            api.write("guest", command("move", original, **choice(before, day, "16:00", 3)))

            def manage(cmd):
                return post("", dict(actor="admin", run=api.run, command=cmd), admin)["result"]

            released = manage(command("repair", date=day, start="17:00", court=3))
            manage(command("cancel", released))
            manage(command("repair", date=day, start="18:00", court=3))
            summary = post("/report", dict(actor="owner", date=day), login(0))
            require(summary["total"] == dict(booked=3, attended=0, maintenance=1, cancelled=1, capacity=35),
                    "Move, repair or released repair changed the owner totals")

        other_file = file.with_name("second.txt")
        for folder, codes, callback in ((club, file, exercise), (club.with_name("second"), other_file, independent),
                                        (club, None, exercise)):
            args = SimpleNamespace(append_staff=None, staff_codes=codes, staff_roster=None,
                                   database_only=False, port=launcher.port())
            with installation(folder, codes, launcher.ROOT) as state:
                launcher.run(args, clean, folder, state=state, verify=callback)
        check_offer_deadlines(club, clean, saved["day"], *saved["deadlines"])
        print("D2 offer deadlines: 3 seats, 1 court, matching outbox and inbox after restart OK.")
        check_stopped_hours(club, clean, saved)
        print("D2 signed paid join: original simulator and fee after full refund, private in the second club.")
        print("D2 decisions after restart: hold and cancel by author only, altered terms, old login, peer and second club checked.")
        print("D2 queues: N-1/N/N+1, hold, cancel, seat vs court, competing claims, refund, second club and restart OK.")


if __name__ == "__main__":
    check()
