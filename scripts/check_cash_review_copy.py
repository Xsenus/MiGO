"""Verify the receipt summary on a disposable LocalClub with a real earlier Release."""

import argparse
from pathlib import Path
import shutil
import subprocess
import sys
from tempfile import TemporaryDirectory
from unittest.mock import patch

import run_local_club as launcher
import upgrade_local_club as copy
from check_cash_receipts import TABLES, scope, simulate
from check_club_discrepancies import EXTRA, prepare_issue_orders, seed_pages
from check_club_finance_copy import evidence
from check_club_staff import staff_client
from check_club_upgrade import credentials, snapshot
from check_coach_statement import offline
from check_coach_upgrade import run
from check_local_club import Club, require
from check_owner_summary_copy import refuse


def failures(source, clean, flags):
    for sql in (b"REVOKE EXECUTE ON FUNCTION club.finance_cash(int,int,timestamptz,bigint,bigint) FROM club_runtime;",
                b"ALTER POLICY scoped_cash ON club.cash_event USING (false);",
                b"GRANT SELECT(amount) ON club.cash_event TO club_runtime;",
                b"ALTER FUNCTION club.order_cash(int,int,text,uuid,uuid) STABLE STRICT;"):
        with TemporaryDirectory(dir=source.parent) as tmp:
            changed = Path(tmp) / "changed"
            shutil.copytree(source, changed)
            offline(changed, clean, sql)
            refuse(changed, flags, failure=copy.CashCopyRefused)

    ddl = copy.cash_upgrade(existing=True)
    for before, after in (("WHERE d.status='declined' AND d.reason IS NULL", "WHERE d.status='declined'"),
                          ("WHERE d.reason IS NOT NULL", "WHERE false"),
                          ("WHERE d.operation='refund' AND d.status='confirmed'", "WHERE d.operation='refund'")):
        require(ddl.count(before) == 1, "Missing cash review test input")
        with patch.object(copy, "cash_upgrade", return_value=ddl.replace(before, after)):
            refuse(source, flags, failure=copy.CashRowsChanged)


def prior_copy(old, folder, version):
    # Exercise the unchanged installer from the explicitly provided trusted release.
    for name in ("issue-pages", "cash-receipts"):
        destination = folder.parent / name
        before = snapshot(folder)
        subprocess.run([sys.executable, "-B", str(old / "scripts/upgrade_local_club.py"),
                        "--source", str(folder), "--destination", str(destination), "--" + name, str(version)],
                       check=True, stdout=subprocess.DEVNULL)
        require(before == snapshot(folder), "Old installer changed the source")
        folder = destination
    return folder


def disabled_site(source, clean, flags, tables):
    # A missing report on a disabled profile is expected. The same role in
    # another club must still see its own sale, even with an identical entry ID.
    with TemporaryDirectory(dir=source.parent) as tmp:
        paused = Path(tmp) / "paused"
        target = Path(tmp) / "copy"
        shutil.copytree(source, paused)
        offline(paused, clean, b"UPDATE club.access SET enabled=false WHERE (tenant,venue,actor)=(1,2,'finance');")
        before = evidence(paused, clean, tables)
        files = snapshot(paused)
        require(copy.upgrade(paused, target, **flags) == 5, "Incorrect copy format")
        require(before == evidence(target, clean, tables) and files == snapshot(paused), "Paused site changed")
        result = offline(target, clean, b"""BEGIN READ ONLY; SET LOCAL ROLE club_runtime;
            SET LOCAL club.actor='finance'; SET LOCAL club.tenant='1'; SET LOCAL club.venue='2';
            SELECT count(*) AS paused FROM club.finance_cash_page(1,2,now(),now()+interval '168 hours',0,0);
            SET LOCAL club.tenant='2'; SET LOCAL club.venue='1';
            SELECT count(*) AS active, sum(sale) AS total FROM club.finance_cash_page(2,1,now(),now()+interval '168 hours',0,0);
            COMMIT;""")
        require(b'paused = "0"' in result and b'active = "1"' in result and b'total = "120000"' in result,
                "Disabled or sibling report changed")


def check_sites(old, clean, *, existing):
    # All three sites reuse the paid booking UUID. Carrying the first site's
    # final cursor into a sibling would hide the sibling's only purchase.
    with TemporaryDirectory(prefix="migo-prior-receipt-pages-") as tmp:
        source = Path(tmp).resolve() / "source"
        target = source.parent / "review"
        with patch.object(launcher, "ROOT", old):
            run(source, clean, lambda *_: None, version=5)
        seed_pages(source, clean)
        tables = (TABLES if existing else EXTRA) + ("access",)
        before = evidence(source, clean, tables)
        files = snapshot(source)
        flags = dict(review_format=5) if existing else dict(cash_format=5)
        ddl = copy.cash_upgrade(existing=existing)
        original = "SELECT p.ref,p.slot,p.amount,p.state"
        require(ddl.count(original) == 1, "Missing receipt page")
        for condition in ("after_seat>0", "(t,v)=(1,2)", "(t,v)=(2,1)"):
            wrong = f"SELECT p.ref,p.slot,p.amount+CASE WHEN {condition} THEN 1 ELSE 0 END,p.state"
            with patch.object(copy, "cash_upgrade", return_value=ddl.replace(original, wrong)):
                refuse(source, flags, failure=copy.CashRowsChanged)
        # A bad cursor can make both queries agree by omitting the same row.
        # The saved 501st row must become the next page's first row.
        require(ddl.count("expected[500]") == 3, "Missing cursor step")
        with patch.object(copy, "cash_upgrade", return_value=ddl.replace("expected[500]", "expected[501]")):
            refuse(source, flags, failure=copy.CashRowsChanged)
        disabled_site(source, clean, flags, tables)
        require(copy.upgrade(source, target, **flags) == 5, "Incorrect copy format")
        require(before == evidence(target, clean, tables) and files == snapshot(source), "Changed paged source")
        print(f"Cash review pages: existing {existing}, 2005 rows, later seat, sibling venue and other club "
              f"amount changes and missing boundary rejected, disabled role, original and {len(before)} tables OK.", flush=True)


def check(old, installer):
    clean = launcher.clean_environment()
    for version in (3, 5):
        with TemporaryDirectory(prefix="migo-prior-receipts-") as tmp:
            source = Path(tmp).resolve() / "source"
            flags = dict(review_format=version)
            with patch.object(launcher, "ROOT", old):
                day, _ = prepare_issue_orders(source, clean, version)
            codes = credentials(source.with_suffix(".txt"))
            if installer:
                refuse(source, flags, failure=copy.CashCopyRefused)
                source = prior_copy(installer, source, version)
            simulate(source, clean)
            reports = []

            def read(port, key):
                post, login = staff_client(Club(port, key), codes)
                finance = login(6)
                payments = post("/report", dict(actor="finance"), finance)
                query = dict(actor="finance", cashReview=True)
                details = [post("/report", dict(actor="finance", date=row["date"], start=row["start"],
                                                 cashNumber=row["number"]), finance) for row in payments["rows"]]
                if not reports:
                    require(post("/report", query, finance, 409) == {"error": "unsupported"}, "Already installed")
                else:
                    review = post("/report", query, finance)
                    require(review["total"] == dict(sale=285000, refunds=50001, verifiedSale=120000, verifiedRefunds=35001,
                            confirmed=2, pending=0, unknown=1, declined=0, flagged=2)
                            and [r["cash"]["flagged"] for r in review["rows"]] == [0, 1, 1, 0],
                            "Incorrect summary after copy")
                    for row, detail in zip(review["rows"], details, strict=True):
                        require(row["number"] == detail["number"] and
                                all(row["cash"][k] == v for k, v in detail["total"].items()), "Changed row")
                    post("/report", query, login(0), 403)
                require(len(payments["rows"]) == 4 and payments["rows"][0]["date"] == day, "Incomplete report")
                reports.append((payments, details))

            run(source, clean, read)
            if version == 5:
                failures(source, clean, flags)
            before = evidence(source, clean, TABLES)
            files = snapshot(source)
            target = source.parent / "review"
            require(copy.upgrade(source, target, **flags) == version, "Format changed")
            run(target, clean, read)
            scope(target, clean)
            require(reports[0] == reports[1], "Original payments or receipts changed")
            require(before == evidence(target, clean, TABLES), "Financial evidence changed")
            refuse(target, flags, failure=copy.CashCopyRefused)
            require(files == snapshot(source), "Source changed after publication")
            print(f"Cash review copy: format {version}, prior installer {bool(installer)}, "
                  "5 documents, 2 flagged, 19 tables, reports, source and D2 scope OK.", flush=True)

    if not installer:
        check_sites(old, clean, existing=True)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__, allow_abbrev=False)
    parser.add_argument("--old-root", type=Path, required=True)
    parser.add_argument("--installer", type=Path, help="Trusted earlier receipt installer for a pre-page Release.")
    options = parser.parse_args()
    check(options.old_root.resolve(strict=True), options.installer.resolve(strict=True) if options.installer else None)
