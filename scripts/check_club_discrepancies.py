"""Check read-only finance diagnostics on a new, disposable staff club only."""
from collections import Counter
from pathlib import Path
from tempfile import TemporaryDirectory

from check_club_finance_copy import evidence
from check_club_staff import staff_client
from check_club_upgrade import credentials
from check_coach_statement import offline
from check_coach_upgrade import run
from check_local_club import Club, require
from run_local_club import ROOT, clean_environment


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


def check():
    clean = clean_environment()
    with TemporaryDirectory(prefix="migo-reasons-") as temp:
        folder = Path(temp).resolve() / "club"
        run(folder, clean, lambda *_: None, version=5)
        codes = credentials(folder.with_suffix(".txt"))
        seed = (ROOT / "tests/local-club/report-limit.sql").read_text(encoding="utf-8")
        # Single-user PostgreSQL terminates input on a semicolon and a blank line.
        seed = "\n".join(line for line in seed.splitlines() if line.strip())
        offline(folder, clean, seed.encode("utf-8") + DIVERGENCE)
        before = evidence(folder, clean, EXTRA)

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

            details(finance, 499, expected)
            details(peer, 250, expected[:4], rows[0]["date"])
            details(peer, 249, expected[4:], rows[-1]["date"])
            details(peer, 0, [], report["days"][-1])
            post("/report", request, (finance[0], peer[1]), 403)
            details(peer, 499, expected)
            require(post("/report", dict(actor="finance"), peer) == report, "Report or CSV changed")

        run(folder, clean, verify)
        require(before == evidence(folder, clean, EXTRA), "Reading reasons changed evidence")
        print("Finance reasons: 499 rows, 7 discrepancies, two staff, role checks, day filters and 18 tables OK.")


if __name__ == "__main__":
    check()
