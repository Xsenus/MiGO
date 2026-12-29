"""Check read-only finance diagnostics on a new, disposable staff club only."""
import argparse
from collections import Counter
from pathlib import Path
from tempfile import TemporaryDirectory
from unittest.mock import patch

import run_local_club as launcher
from check_club_finance_copy import evidence
from check_club_staff import staff_client
from check_club_upgrade import credentials, snapshot
from check_coach_statement import offline
from check_coach_upgrade import run
from check_local_club import Club, choice, command, require
from run_local_club import ROOT, clean_environment
from upgrade_local_club import upgrade


# The shared paid booking has the same ID in a second club and a second venue.
# Lose its first receipt and corrupt its last one. Only the gap should count.
# The other scopes each have a different discrepancy and must stay invisible.
DIVERGENCE = b"""
UPDATE club.receipt SET snapshot=jsonb_set(snapshot,'{price}','119999') WHERE action='pay';
DELETE FROM club.receipt r USING club.entry e
WHERE (r.tenant,r.venue,r.entry_id)=(e.tenant,e.venue,e.id) AND (r.tenant,r.venue)=(1,1)
  AND e.payment='paid' AND r.version=1;
WITH numbered AS (
    SELECT id,row_number() OVER(ORDER BY number) n FROM club.entry
    WHERE tenant=1 AND venue=1 AND customer='player' AND status='cancelled'
)
UPDATE club.receipt r SET action=CASE WHEN n=3 THEN 'move' ELSE action END,
    snapshot=CASE WHEN n<=2 THEN snapshot-'price' ELSE snapshot END
FROM numbered WHERE tenant=1 AND venue=1 AND entry_id=id AND version=2 AND n<=3;
UPDATE club.game SET roster=jsonb_set(roster,'{Seats,0,Amount}','1') WHERE court=1;
DELETE FROM club.play_log l USING club.game g WHERE l.game_id=g.id AND g.court=2 AND l.revision=2;
UPDATE club.game SET roster=roster #- '{Seats,0}' WHERE court=3;
"""
EXTRA = ("payment_issue", "refund_part", "refund_event", "game", "play_log", "game_refund", "game_refund_ack")


def shared_reason(folder, clean):
    # A fresh club created here, separate from the 499-row fixture. Issue
    # actual training orders before simulating a dispute on the stopped copy.
    dates = []

    def prepare(port, key):
        api = Club(port, key)
        post, login = staff_client(api, credentials(folder.with_suffix(".txt")))
        calendar = api.read("player")
        dates.extend(calendar["days"][3:5])
        day, other = dates
        for actor, start in (("player", "10:00"), ("guest", "11:00")):
            booking = api.write(actor, command("book", **choice(calendar, day, start, 1)))
            api.write(actor, command("pay", booking, provider="local"))
        api.write("guest", command("book", **choice(calendar, other, "12:00", 1)))
        create = command("create", date=day, start="14:00", court=2, coach=False, terms=dict(
            minimum=1, capacity=2, cutoffMinutes=60, fee=45000, seats=dict(order="fifo", minutes=10, rejoin=True)))
        game = post("/play", dict(actor="admin", run=api.run, command=create), login(2))["changed"]
        join = command("join", id=game, revision=1, fee=45000)
        post("/play", dict(actor="player", run=api.run, command=join))
        initial = post("/report", dict(actor="owner", discrepancySummary=True), login(0))
        require(initial["rows"] == [] and initial["total"] == dict(checkedBookings=3, checkedSeats=1,
                bookingDiscrepancies=0, seatDiscrepancies=0), "Expected four matching records")

    run(folder, clean, prepare, version=5)
    offline(folder, clean, b"UPDATE club.payment_order SET disputed=true WHERE tenant=1 AND venue=1;")
    before = evidence(folder, clean, EXTRA)

    def verify(port, key):
        post, login = staff_client(Club(port, key), credentials(folder.with_suffix(".txt")))
        owner = login(0)
        reasons = post("/report", dict(actor="finance", discrepanciesOnly=True), login(6))
        require(reasons["total"] == dict(checkedRows=4, discrepancies=3, byReason={"payment_evidence": 3})
                and Counter((row["reason"], row["seat"]) for row in reasons["rows"]) ==
                {("payment_evidence", False): 2, ("payment_evidence", True): 1}, "Wrong shared reason")
        day, other = dates
        require({row["date"] for row in reasons["rows"]} == {day}, "Wrong finance date")
        for date, bookings, count, seats in ((None, 3, 2, 1), (day, 2, 2, 1), (other, 1, 0, 0)):
            rows = [dict(reason="payment_evidence", bookings=count, seats=seats)] if count else []
            summary = post("/report", dict(actor="owner", date=date, discrepancySummary=True), owner)
            require(summary == dict(actor="owner", date=date, days=reasons["days"], rows=rows,
                    total=dict(checkedBookings=bookings, checkedSeats=seats, bookingDiscrepancies=count,
                               seatDiscrepancies=seats)), "Shared reason split, duplicated or counted on wrong date")

    run(folder, clean, verify)
    require(before == evidence(folder, clean, EXTRA), "Shared reason read changed evidence")
    print("Owner summary: two bookings and one seat grouped once, matching next day, 18 tables unchanged.")


def check(legacy_root=None):
    clean = clean_environment()
    with TemporaryDirectory(prefix="migo-reasons-") as temp:
        folder = Path(temp).resolve() / "club"
        with patch.object(launcher, "ROOT", legacy_root or ROOT):
            run(folder, clean, lambda *_: None, version=5)
        codes = credentials(folder.with_suffix(".txt"))
        seed = (ROOT / "tests/local-club/report-limit.sql").read_text(encoding="utf-8")
        # Single-user PostgreSQL terminates input on a semicolon and a blank line.
        seed = "\n".join(line for line in seed.splitlines() if line.strip())
        offline(folder, clean, seed.encode("utf-8") + DIVERGENCE)
        before = evidence(folder, clean, EXTRA)
        if legacy_root:
            original = folder
            files = snapshot(original)
            folder = original.parent / "updated"
            require(upgrade(original, folder, legacy_format=5) == 5, "Format changed")
            require(before == evidence(folder, clean, EXTRA), "Legacy copy changed evidence")

        def verify(port, key):
            post, login = staff_client(Club(port, key), codes)
            owner, finance, peer = login(0), login(6), login(7)
            request = dict(actor="finance", discrepanciesOnly=True)
            for denied in (None, owner, login(2), login(4)):
                post("/report", request, denied, 403)
            post("/report", dict(request, actor="owner"), owner, 403)
            post("/report", dict(request, venue=2), finance, 400)
            post("/report", dict(request, action="close"), finance, 400)
            report = post("/report", dict(actor="finance"), finance)
            rows = report["rows"]
            require(len(rows) == 499 and report["total"]["discrepancies"] == 7, "Wrong initial report")
            reasons = ["receipt_history", "latest_receipt", "latest_receipt", "transition",
                       "seat_details", "seat_log", "seat_roster"]
            failures = [r for r in rows if not r["matched"]]
            expected = [dict({k: r[k] for k in ("number", "date", "start", "seat", "status", "payment")},
                             reason=reason) for r, reason in zip(failures, reasons, strict=True)]
            require(len({r["number"] for r in expected}) == 7 and sum(r["seat"] for r in expected) == 3,
                    "Duplicate or missing public reference")

            def details(who, count, subset, day=None):
                query = dict(request, date=day)
                result = post("/report", query, who)
                require(result == dict(actor="finance", date=day, days=report["days"], rows=subset,
                        total=dict(checkedRows=count, discrepancies=len(subset),
                                   byReason=dict(Counter(r["reason"] for r in subset)))),
                        "Unexpected reasons, totals, order, scope or private fields")

            summary = dict(actor="owner", discrepancySummary=True)
            deputy = login(1)
            for denied in (None, finance, peer, login(2), login(4), (owner[0], deputy[1])):
                post("/report", summary, denied, 403)
            post("/report", dict(summary, actor="finance"), finance, 403)
            post("/report", dict(summary, discrepanciesOnly=True), owner, 403)
            for extra in (dict(venue=2), dict(tenant=2), dict(date="2001-01-01"), dict(action="close")):
                post("/report", dict(summary, **extra), owner, 400)

            def overview(who, bookings, seats, subset, day=None):
                groups = [Counter(r["reason"] for r in subset if r["seat"] == flag) for flag in (False, True)]
                left, right = groups
                result = post("/report", dict(summary, date=day), who)
                expected_total = dict(checkedBookings=bookings, checkedSeats=seats,
                                      bookingDiscrepancies=left.total(), seatDiscrepancies=right.total())
                by_reason = [dict(reason=k, bookings=left[k], seats=right[k]) for k in sorted(left.keys() | right.keys())]
                require(result == dict(actor="owner", date=day, days=report["days"], total=expected_total,
                                       rows=by_reason), "Owner saw private fields or incorrect counts")

            overview(owner, 250, 249, expected)
            overview(deputy, 250, 0, expected[:4], rows[0]["date"])
            overview(deputy, 0, 249, expected[4:], rows[-1]["date"])
            overview(owner, 0, 0, [], report["days"][-1])
            overview(deputy, 250, 249, expected)

            details(finance, 499, expected)
            details(peer, 250, expected[:4], rows[0]["date"])
            details(peer, 249, expected[4:], rows[-1]["date"])
            details(peer, 0, [], report["days"][-1])
            post("/report", request, (finance[0], peer[1]), 403)
            details(peer, 499, expected)
            require(post("/report", dict(actor="finance"), peer) == report, "Report or CSV changed")

        run(folder, clean, verify)
        require(before == evidence(folder, clean, EXTRA), "Reading reasons changed evidence")
        def revoke(port, key):
            post, login = staff_client(Club(port, key), codes)
            owner, deputy = login(0), login(1)
            summary = dict(actor="owner", discrepancySummary=True)
            initial = post("/report", summary, deputy)
            pause = dict(action="access", person=2, role="owner", revision=1, enabled=False)
            post("/staff", pause, owner)
            post("/report", dict(summary, date=initial["days"][0]), deputy, 403)
            require(post("/report", summary, owner) == initial, "Other owner affected")
            post("/staff", dict(pause, revision=2, enabled=True), owner)
            post("/report", summary, deputy, 403)
            require(post("/report", summary, login(1)) == initial, "New session lost totals")

        run(folder, clean, revoke)
        after = evidence(folder, clean, EXTRA)
        require(all(after[k] == value for k, value in before.items() if k != "staff_assignment"),
                "Owner access change affected evidence")
        print("Owner summary: two owners, aggregate counts, filters, revocation and new session OK.")
        print("Finance reasons: 499 rows, 7 discrepancies, two staff, role checks, day filters and 18 tables OK.")
        if legacy_root:
            require(files == snapshot(original), "Original club changed")
            print("Legacy copy: all original files unchanged after reading and staff revocation on the copy.")
        else:
            shared_reason(folder.parent / "shared", clean)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__, allow_abbrev=False)
    parser.add_argument("--legacy-root", type=Path, help="Build the 499-row fixture with a trusted 7/8-column Release.")
    old = parser.parse_args().legacy_root
    check(old.resolve(strict=True) if old else None)
