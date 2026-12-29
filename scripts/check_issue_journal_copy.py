"""Upgrade only disposable training clubs built here with a trusted previous Release."""
import argparse
from pathlib import Path
import shutil
from tempfile import TemporaryDirectory
from unittest.mock import patch

import run_local_club as launcher
import upgrade_local_club as copy
from check_club_discrepancies import EXTRA, journal_scope
from check_club_finance_copy import evidence
from check_club_upgrade import snapshot
from check_coach_statement import offline
from check_local_club import require
from check_owner_summary_copy import prepare, refuse, reports
from club_state import reopen

# Existing orders: two individual lessons and one Open Play seat. The first
# delivery is repeated with its original event identifier after a timeout.
MESSAGES = b"""BEGIN;
SET LOCAL club.tenant='1'; SET LOCAL club.venue='1';
DO $events$
DECLARE ord club.payment_order%ROWTYPE;
    event_key uuid;
BEGIN
    FOR ord IN SELECT * FROM club.payment_order WHERE tenant=1 AND venue=1 LOOP
        event_key := gen_random_uuid();
        FOR i IN 1..2 LOOP
            IF club.record_payment(1,1,ord.provider,ord.environment,ord.merchant,ord.id,ord.provider_payment,
                    event_key,ord.amount+1,ord.currency,'confirmed')<>(CASE WHEN i=1 THEN 'mismatch' ELSE 'duplicate' END)
            THEN RAISE EXCEPTION 'Unexpected event'; END IF;
        END LOOP;
    END LOOP;
END $events$;
SELECT count(*) AS stored_issues FROM club.payment_issue;
COMMIT;"""


def check_reason_drift(source, flags):
    # Keep identifiers, payment state, totals and matched flags intact.
    # An incorrect classification on either kind must prevent publication.
    ddl = copy.journal_upgrade()
    fields = "p.seat_no,p.reason,i.codes,i.moments"
    require(ddl.count(fields) == 1, "Missing journal projection")
    for predicate in ("p.seat_no IS NULL", "p.seat_no IS NOT NULL"):
        changed = ddl.replace(fields, f"p.seat_no,CASE WHEN {predicate} THEN 'missing_order' "
                                      "ELSE p.reason END,i.codes,i.moments")
        with patch.object(copy, "journal_upgrade", return_value=changed):
            refuse(source, flags, failure=ValueError)


def failures(source, clean, flags, scratch):
    ddl = copy.journal_upgrade()
    require(ddl.count("DO $result$") == 1, "Missing final verification")
    for changed in (ddl.replace("DO $result$", "SELECT 1/0;\nDO $result$"),
                    ddl.replace("WHERE NOT p.matched AND", "WHERE false AND")):
        require(changed != ddl, "Expected injected change")
        with patch.object(copy, "journal_upgrade", return_value=changed):
            refuse(source, flags, failure=ValueError)
    for name, drift in (
        ("table", b"GRANT SELECT(reason) ON club.payment_issue TO club_runtime;"),
        ("policy", b"ALTER POLICY scoped_issues ON club.payment_issue USING (false);"),
        ("scope", b"ALTER FUNCTION club.scoped(int,int) STRICT;"),
        ("reports", b"ALTER POLICY report_event ON club.receipt USING (false);"),
        ("role", b"REVOKE EXECUTE ON FUNCTION club.review_totals(int,int,timestamptz,timestamptz) FROM club_runtime;"),
        ("private", b"GRANT EXECUTE ON FUNCTION club.seat_review_rows(int,int,timestamptz,timestamptz) TO club_runtime;"),
        ("body", b"ALTER FUNCTION club.booking_review_rows(int,int,timestamptz,timestamptz) STRICT;"),
    ):
        with TemporaryDirectory(prefix=name+"-", dir=scratch) as dest:
            broken = Path(dest) / "broken"
            shutil.copytree(source, broken)
            offline(broken, clean, drift)
            refuse(broken, flags, failure=copy.JournalCopyRefused)


def check_one(old, clean, base, original, own, other, prior):
    version = own["version"]
    flags = dict(journal_format=version)
    require(b'stored_issues = "3"' in offline(original, clean, MESSAGES), "Unexpected replay count")
    source = original
    expected = evidence(original, clean, EXTRA)
    frozen = snapshot(original)
    with TemporaryDirectory(prefix="round-trip-", dir=base) as scratch:
        root = Path(scratch)
        if prior:
            refuse(original, flags, failure=copy.JournalCopyRefused)
            source = root / "summary"
            option = "legacy_format" if prior == "legacy-reports" else "summary_format"
            require(copy.upgrade(original, source, **{option: version}) == version, "Summary upgrade failed")
        before = snapshot(source)
        rollback, target = root / "rollback", root / "updated"
        shutil.copytree(source, rollback)
        baseline = reports(rollback, clean, own, other, updated=True)
        require(all("issues" not in r for r in baseline["detail"]["rows"]), "Expected a pre-journal source")
        require(copy.upgrade(source, target, **flags) == version, "Format changed")
        require(reopen(target) == reopen(source), "Saved configuration changed")
        require(expected == evidence(target, clean, EXTRA), "History changed")
        refuse(target, flags, failure=copy.JournalCopyRefused)
        journal_scope(target, clean)
        after = reports(target, clean, own, other, updated=True)
        for row in after["detail"]["rows"]:
            log = row.pop("issues")
            event, = log["entries"]
            require(set(log) == {"entries", "hasEarlier"} and not log["hasEarlier"]
                    and set(event) == {"reason", "recorded"} and event["reason"] == "mismatch"
                    and event["recorded"].endswith("+07:00"), "Unexpected journal")
        require(after == baseline, "Changed report or CSV")
        with patch.object(launcher, "ROOT", old):
            previous = reports(target, clean, own, other, updated=not prior, old_client=prior == "legacy-reports")
            if prior == "legacy-reports":
                del baseline["detail"]
            require(previous == baseline, "Old client lost its report")
        require(expected == evidence(target, clean, EXTRA), "Clients changed history")
        check_reason_drift(source, flags)
        if not prior:
            failures(source, clean, flags, root)
        require(before == snapshot(source) and frozen == snapshot(original), "Source changed")
        print(f"Journal copy {version} ({prior or 'owner counts'}): old and new clients, scope, reports, "
              "CSV, 3 issues, links, receipts, 18 tables and source files OK.", flush=True)


def check(old, prior=None):
    clean = launcher.clean_environment()
    with TemporaryDirectory(prefix="migo-journal-copy-") as temp:
        base = Path(temp).resolve()
        one, two = base / "one", base / "two"
        left, right = prepare(old, clean, one, 3), prepare(old, clean, two, 5)
        check_one(old, clean, base, one, left, right, prior)
        check_one(old, clean, base, two, right, left, prior)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__, allow_abbrev=False)
    parser.add_argument("--old-root", type=Path, required=True)
    parser.add_argument("--prior", choices=("owner-summary", "legacy-reports"),
                        help="First upgrade a trusted earlier build without owner counts.")
    options = parser.parse_args()
    check(options.old_root.resolve(strict=True), options.prior)
