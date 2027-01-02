"""Exercise an opt-in owner summary upgrade on synthetic PG18 clubs from a trusted earlier Release build."""
import argparse
from pathlib import Path
import re
import shutil
from tempfile import TemporaryDirectory
from unittest.mock import patch

import run_local_club as launcher
import upgrade_local_club as copy
from check_club_discrepancies import EXTRA
from check_club_finance_copy import evidence
from check_club_staff import staff_client
from check_club_upgrade import snapshot
from check_coach_statement import offline
from check_coach_upgrade import original, run
from check_local_club import Club, command, require
from club_state import reopen
from upgrade_local_club import OwnerSummaryRefused, upgrade


def refuse(source, flags, *, failure=OwnerSummaryRefused):
    before = snapshot(source)
    destination = source.parent / "refused"
    try:
        upgrade(source, destination, **flags)
    except ValueError as error:
        require(type(error) is failure, "Unexpected refusal")
        if failure is ValueError:
            require(str(error) == "PostgreSQL did not confirm the upgrade", "Expected a transaction failure")
        require(not destination.exists() and not list(source.parent.glob(".migo-copy-*")), "Partial publication")
        require(before == snapshot(source), "Refused source changed")
    else:
        raise AssertionError("Unexpected owner summary copy")


def prepare(old, clean, source, version):
    own = original(old, clean, source, version)

    def enroll(port, key):
        api = Club(port, key)
        post, login = staff_client(api, own["codes"])
        api.read("player")
        create = command("create", date=own["day"], start="14:00", court=2, coach=False, terms=dict(
            minimum=1, capacity=2, cutoffMinutes=60, fee=45000, seats=dict(order="fifo", minutes=10, rejoin=True)))
        game = post("/play", dict(actor="admin", run=api.run, command=create), login(2))["changed"]
        join = command("join", id=game, revision=1, fee=45000)
        post("/play", dict(actor="player", run=api.run, command=join))
        require(post("/report", dict(actor="finance"), login(7))["total"]["discrepancies"] == 0,
                "Unexpected initial discrepancy")
        own["owner"] = login(0)

    with patch.object(launcher, "ROOT", old):
        run(source, clean, enroll)
    # Only the test fixture created above is modified. Freeze it before the copy.
    offline(source, clean, b"UPDATE club.payment_order SET disputed=true WHERE tenant=1 AND venue=1;")
    return own


def reports(folder, clean, own, other, *, updated, old_client=False, unclassified=False):
    results = {}

    def read(port, key):
        api = Club(port, key)
        post, login = staff_client(api, own["codes"])
        post("/staff", dict(action="current"), own["owner"], 403)
        post("/staff", dict(action="login", code=other["codes"][0]), expected=403)
        require(login(4)["roles"] == ["coach", "finance"], "Lost linked assignments")
        api.read("player")  # Bind the receipt lookup to this restart.
        require(api.post("player", own["move"], lookup=True)["result"] == own["receipt"], "Lost move")
        require(api.post("player", other["move"], lookup=True)["result"] is None, "Foreign move")
        owner, finance = login(0), login(7)
        request = dict(actor="finance", date=own["day"])
        results["court"] = post("/report", dict(request, actor="owner"), owner)
        results["full"] = post("/report", request, finance)
        if old_client:
            return  # These clients have only the two complete reports.
        detail = results["detail"] = post("/report", dict(request, discrepanciesOnly=True), finance)
        reason = "unclassified" if unclassified else "payment_evidence"
        require(detail["total"] == dict(checkedRows=3, discrepancies=3, byReason={reason: 3}),
                "Unexpected detail")
        require([row["number"] for row in detail["rows"]] ==
                [row["number"] for row in results["full"]["rows"] if not row["matched"]] and
                all(row["reason"] == reason for row in detail["rows"]), "Detail differs from full report")
        summary = dict(actor="owner", date=own["day"], discrepancySummary=True)
        if unclassified:
            post("/report", summary, owner, 409)
        if updated:
            post("/report", summary, finance, 403)
            post("/report", summary, login(2), 403)
            post("/report", request, owner, 403)
            require(post("/report", summary, owner) == dict(actor="owner", date=own["day"],
                    days=results["full"]["days"], rows=[dict(reason="payment_evidence", bookings=2, seats=1)],
                    total=dict(checkedBookings=2, checkedSeats=1, bookingDiscrepancies=2, seatDiscrepancies=1)),
                    "Summary differs from original finance report")

    run(folder, clean, read)
    return results


def scope(folder, clean):
    # The API always requests club 1, venue 1. Exercise the SQL entry point
    # directly on this disposable copy with a different context, too.
    sql = b"""BEGIN READ ONLY;
    SET LOCAL ROLE club_runtime;
    SET LOCAL club.tenant='1';
    SET LOCAL club.venue='1';
    SET LOCAL club.actor='finance';
    SELECT count(*) AS visible FROM club.finance_reasons(1,1,now(),now()+interval '168 hours');
    SET LOCAL club.tenant='2';
    SELECT count(*) AS visible FROM club.finance_reasons(1,1,now(),now()+interval '168 hours');
    SET LOCAL club.tenant='1';
    SET LOCAL club.venue='2';
    SELECT count(*) AS visible FROM club.finance_reasons(1,1,now(),now()+interval '168 hours');
    SET LOCAL club.venue='1';
    SET LOCAL club.actor='owner';
    SELECT count(*) AS visible FROM club.finance_reasons(1,1,now(),now()+interval '168 hours');
    SET LOCAL club.actor='admin';
    SELECT count(*) AS visible FROM club.finance_reasons(1,1,now(),now()+interval '168 hours');
    COMMIT;"""
    counts = re.findall(rb'visible = "([0-9]+)"', offline(folder, clean, sql))
    require(counts == [b"3", b"0", b"0", b"0", b"0"], "Legacy finance details out of scope")


def check(old, *, legacy=False):
    clean = launcher.clean_environment()
    with TemporaryDirectory(prefix="migo-summary-copy-") as temp:
        base = Path(temp).resolve()
        one, two = base / "one", base / "two"
        left, right = prepare(old, clean, one, 3), prepare(old, clean, two, 5)
        for source, own, other in ((one, left, right), (two, right, left)):
            version = own["version"]
            before = snapshot(source)
            with TemporaryDirectory(prefix="round-trip-", dir=base) as scratch:
                rollback, target = Path(scratch) / "rollback", Path(scratch) / "updated"
                shutil.copytree(source, rollback)
                expected = evidence(rollback, clean, EXTRA)
                flags = {"legacy_format" if legacy else "summary_format": version}
                refuse(source, {"summary_format" if legacy else "legacy_format": version})
                require(upgrade(source, target, **flags) == version, "Format changed")
                require(reopen(target) == reopen(source), "Saved configuration changed")
                require(expected == evidence(target, clean, EXTRA), "History changed")
                refuse(target, flags)
                after = reports(target, clean, own, other, updated=True)
                require(expected == evidence(target, clean, EXTRA), "Reading changed history")
                if legacy:
                    scope(target, clean)
                    prior = reports(rollback, clean, own, other, updated=False, unclassified=True)
                    del prior["detail"], after["detail"]
                    require(prior == after, "Prior finance or court report changed")
                with patch.object(launcher, "ROOT", old):
                    for folder in ((rollback, target) if legacy else (rollback,)):
                        previous = reports(folder, clean, own, other, updated=False, old_client=legacy)
                        require(previous == after, "Reports or CSV changed")
                require(expected == evidence(target, clean, EXTRA), "Old client changed history")
                # Fail after the last function definition, before the final metadata check.
                ddl = copy.owner_summary_upgrade(legacy=legacy)
                require(ddl.count("DO $result$") == 1, "Missing final verification")
                with patch.object(copy, "owner_summary_upgrade",
                                  return_value=ddl.replace("DO $result$", "SELECT 1/0;\nDO $result$")):
                    refuse(source, flags, failure=ValueError)
                for name, drift in (("role", b"REVOKE EXECUTE ON FUNCTION club.reconciliation(int,int,timestamptz,timestamptz) FROM club_runtime;"),
                                    ("policy", b"ALTER POLICY report_log ON club.play_log USING (false);"),
                                    ("function", b"ALTER FUNCTION club.seat_reconciliation(int,int,timestamptz,timestamptz) STRICT;")):
                    broken = Path(scratch) / name
                    shutil.copytree(source, broken)
                    offline(broken, clean, drift)
                    refuse(broken, flags)
            require(before == snapshot(source), "Original club changed")
            print(f"Owner summary copy {version}: 18 tables, links, receipts, totals, CSV, rollback and refusals OK.")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__, allow_abbrev=False)
    parser.add_argument("--old-root", type=Path, required=True)
    parser.add_argument("--legacy-reports", action="store_true", help="Test the 7/8-column source and old client.")
    options = parser.parse_args()
    check(options.old_root.resolve(strict=True), legacy=options.legacy_reports)
