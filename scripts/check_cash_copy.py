"""Check a receipt copy against a trusted pre-cash Release on disposable PostgreSQL 18."""

import argparse
from pathlib import Path
import shutil
from tempfile import TemporaryDirectory
from unittest.mock import patch

import run_local_club as launcher
import upgrade_local_club as copy
from check_cash_review_copy import check_sites
from check_club_discrepancies import EXTRA, prepare_issue_orders
from check_club_finance_copy import evidence
from check_club_staff import staff_client
from check_club_upgrade import credentials, snapshot
from check_coach_statement import offline
from check_coach_upgrade import run
from check_local_club import Club, require
from check_owner_summary_copy import refuse


RETURNS = b"""BEGIN;
SET LOCAL club.tenant='1'; SET LOCAL club.venue='1';
DO $parts$
DECLARE ord club.payment_order%ROWTYPE; part uuid; value bigint;
BEGIN
    SELECT * INTO STRICT ord FROM club.payment_order
        WHERE (tenant,venue,kind,customer,state)=(1,1,'booking','player','confirmed');
    FOREACH value IN ARRAY ARRAY[35001,15000] LOOP
        part := gen_random_uuid();
        IF (SELECT decision FROM club.reserve_refund(1,1,ord.id,part,value)) IS DISTINCT FROM 'pending'
        THEN RAISE EXCEPTION 'Missing reservation'; END IF;
        IF club.resolve_refund(1,1,ord.id,part,value,ord.provider,ord.environment,ord.merchant,
               ord.provider_payment,ord.currency,gen_random_uuid(),'confirmed')<>'confirmed'
        THEN RAISE EXCEPTION 'Missing refund'; END IF;
    END LOOP;
END $parts$;
COMMIT;"""


def failures(source, clean, flags):
    for sql in (b"REVOKE EXECUTE ON FUNCTION club.finance_issue_page(int,int,timestamptz,bigint,bigint,timestamptz,bytea) FROM club_runtime;",
                b"ALTER POLICY scoped_refund_events ON club.refund_event USING (false);",
                b"CREATE TABLE club.cash_event(id int);"):
        with TemporaryDirectory(dir=source.parent) as tmp:
            changed = Path(tmp) / "changed"
            shutil.copytree(source, changed)
            offline(changed, clean, sql)
            refuse(changed, flags, failure=copy.CashCopyRefused)

    ddl = copy.cash_upgrade()
    for before, after in (("SELECT 'refund',r.request_id,r.amount,", "SELECT 'refund',r.request_id,r.amount+1,"),
                          ("WHERE seat>0 AND s.slot=game_slot", "WHERE seat<0 AND s.slot=game_slot"),
                          ("THEN 'unknown' ELSE 'pending' END", "THEN 'unknown' ELSE 'confirmed' END")):
        require(ddl.count(before) == 1, "Missing receipt test input")
        with patch.object(copy, "cash_upgrade", return_value=ddl.replace(before, after)):
            refuse(source, flags, failure=copy.CashRowsChanged)
    print("Cash rollback: changed grant, policy, existing ledger, refund amount, seat and false confirmation refused.")


def check(old, install_pages):
    clean = launcher.clean_environment()
    for version in (3, 5):
        with TemporaryDirectory(prefix="migo-prior-cash-") as tmp:
            source = Path(tmp).resolve() / "source"
            flags = dict(cash_format=version)
            with patch.object(launcher, "ROOT", old):
                day, _ = prepare_issue_orders(source, clean, version)
            codes = credentials(source.with_suffix(".txt"))
            offline(source, clean, RETURNS)
            if install_pages:
                refuse(source, flags, failure=copy.CashCopyRefused)
                original, source = source, source.parent / "pages"
                frozen = snapshot(original)
                require(copy.upgrade(original, source, issue_format=version) == version, "Page install failed")

            reports = []

            def read(port, key):
                post, login = staff_client(Club(port, key), codes)
                finance = login(6)
                report = post("/report", dict(actor="finance"), finance)
                batch = dict(actor="finance", cashReview=True)
                if reports:
                    review = post("/report", batch, finance)
                    require(review["total"] == dict(sale=285000, refunds=50001, verifiedSale=0, verifiedRefunds=0,
                            confirmed=0, pending=5, unknown=0, declined=0, flagged=0)
                            and [r["cash"]["pending"] for r in review["rows"]] == [3, 1, 1, 0],
                            "Incorrect review after copy")
                else:
                    require(post("/report", batch, finance, 409) == {"error": "unsupported"}, "Unexpected review")
                for row in report["rows"]:
                    query = dict(actor="finance", date=row["date"], start=row["start"], cashNumber=row["number"])
                    if not reports:
                        require(post("/report", query, finance, 409) == {"error": "unsupported"}, "Already installed")
                        continue
                    data = post("/report", query, finance)
                    amounts = {"10:00": [120000, 35001, 15000], "11:00": [120000], "14:00": [45000], "12:00": []}
                    expected = amounts[row["start"]]
                    require(data["documents"] == [
                        dict(kind="sale" if not i else "refund", amount=value, status="pending", reason=None)
                        for i, value in enumerate(expected)], "Incorrect initial receipt record")
                    require(data["total"] == dict(sale=expected[0] if expected else 0, refunds=sum(expected[1:]),
                            verifiedSale=0, verifiedRefunds=0), "Cash inferred from previous payment")
                require(len(report["rows"]) == 4 and report["rows"][0]["date"] == day, "Incomplete report")
                reports.append(report)

            run(source, clean, read)
            if version == 5:
                failures(source, clean, flags)
            before = evidence(source, clean, EXTRA)
            files = snapshot(source)
            target = source.parent / "cash"
            require(copy.upgrade(source, target, **flags) == version, "Format changed")
            run(target, clean, read)
            require(reports[0] == reports[1], "Original finance report changed")
            require(before == evidence(target, clean, EXTRA), "Financial evidence changed")
            require(b'events = "0"' in offline(target, clean, b"SELECT count(*) AS events FROM club.cash_event;"),
                    "Receipt event fabricated")
            refuse(target, flags, failure=copy.CashCopyRefused)
            require(files == snapshot(source), "Source changed after publication")
            if install_pages:
                require(frozen == snapshot(original), "Pre-page installation changed")
            print(f"Cash copy: format {version}, page upgrade {install_pages}, 2 partial refunds, seat, "
                  "unpaid, report and 18 tables unchanged, no synthetic events, second copy refused.", flush=True)

    if not install_pages:
        check_sites(old, clean, existing=False)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__, allow_abbrev=False)
    parser.add_argument("--old-root", type=Path, required=True)
    parser.add_argument("--install-pages", action="store_true", help="First upgrade a build with the earlier journal.")
    options = parser.parse_args()
    check(options.old_root.resolve(strict=True), options.install_pages)
