"""Copy synthetic LocalClub journals made here with a trusted earlier Release build."""
import argparse
from pathlib import Path
import re
import shutil
from tempfile import TemporaryDirectory
from unittest.mock import patch

import run_local_club as launcher
import upgrade_local_club as copy
from check_club_discrepancies import EXTRA, check_page_boundary, read_pages, seed_pages, verify_seat_copy
from check_club_finance_copy import evidence
from check_club_staff import staff_client
from check_club_upgrade import credentials, snapshot
from check_coach_statement import offline
from check_coach_upgrade import run
from check_issue_journal_copy import MESSAGES
from check_local_club import Club, require
from check_owner_summary_copy import prepare, refuse, reports
from club_state import reopen


def journal(original, version, prior):
    if not prior:
        return original
    refuse(original, dict(page_format=version), failure=copy.PageCopyRefused)
    source = original
    if prior != "owner":
        source = original.with_suffix(".summary")
        flag = "legacy_format" if prior == "legacy" else "summary_format"
        require(copy.upgrade(original, source, **{flag: version}) == version, "Summary format changed")
    result = original.with_suffix(".journal")
    require(copy.upgrade(source, result, journal_format=version) == version, "Journal format changed")
    return result


def page_scope(folder, clean):
    sql = "BEGIN READ ONLY; SET LOCAL ROLE club_runtime;\n"
    for role, tenant, venue in (("finance", 1, 1), ("finance", 2, 1), ("finance", 1, 2),
                                ("owner", 1, 1), ("admin", 1, 1)):
        sql += f"""SET LOCAL club.tenant='{tenant}'; SET LOCAL club.venue='{venue}'; SET LOCAL club.actor='{role}';
            SELECT count(codes) AS visible FROM club.finance_page(1,1,now(),now()+interval '168 hours',0,0,true);
        """
    output = offline(folder, clean, (sql + "COMMIT;").encode())
    require(re.findall(rb'visible = "(\d+)"', output) == [b"3", b"0", b"0", b"0", b"0"], "Unexpected scope")


def small(old, clean, source, own, other, prior):
    version = own["version"]
    require(b'stored_issues = "3"' in offline(source, clean, MESSAGES), "Unexpected events")
    expected = evidence(source, clean, EXTRA)
    frozen = snapshot(source)
    journal_source = journal(source, version, prior)
    before = snapshot(journal_source)
    control, target = source.with_suffix(".control"), source.with_suffix(".paged")
    shutil.copytree(journal_source, control)
    baseline = reports(control, clean, own, other, updated=True)
    refuse(journal_source, dict(complete_format=version), failure=copy.PageCopyRefused)
    require(copy.upgrade(journal_source, target, page_format=version) == version, "Changed format")
    require(reopen(journal_source) == reopen(target), "Settings changed")
    refuse(target, dict(page_format=version), failure=copy.PageCopyRefused)
    refuse(target, dict(complete_format=version), failure=copy.PageCopyRefused)
    page_scope(target, clean)
    require(reports(target, clean, own, other, updated=True) == baseline, "Changed reports or CSV")

    def verify(port, key):
        post, login = staff_client(Club(port, key), own["codes"])
        # The saved club links coach and finance. Only the primary code
        # can select the linked finance assignment after reopening.
        login(6, 403)
        finance = post("/staff", dict(action="login", assignment="finance", code=own["codes"][4]))
        peer = login(7)
        for details in (False, True):
            query = dict(actor="finance", date=own["day"], discrepanciesOnly=details, after="")
            report = post("/report", query, peer if details else finance)
            page = report.pop("page")
            require(page["after"] == "" and not page["more"] and page["last"], "Expected one page")
            require(report == baseline["detail" if details else "full"], "Page differs from journal or CSV")
            post("/report", query, login(0), 403)

    run(target, clean, verify)
    with patch.object(launcher, "ROOT", old):
        previous = reports(target, clean, own, other, updated=prior not in ("legacy", "classified"),
                           old_client=prior == "legacy")
        for key in ("court", "full"):
            require(previous[key] == baseline[key], "Previous client changed")
    require(expected == evidence(target, clean, EXTRA), "Changed history")
    require(before == snapshot(journal_source) and frozen == snapshot(source), "Source changed")
    print(f"Page copy {version} ({prior or 'direct'}): reports, journal, 3 issues, old client, CSV, "
          "18 tables, roles, isolation and source files OK.", flush=True)


def large(old, clean, source, prior):
    with patch.object(launcher, "ROOT", old):
        run(source, clean, lambda *_: None, version=5)
    codes = credentials(source.with_suffix(".txt"))
    seed_pages(source, clean)
    expected = evidence(source, clean, EXTRA)
    frozen = snapshot(source)
    journal_source = journal(source, 5, prior)
    before = snapshot(journal_source)
    target = source.with_suffix(".paged")
    flags = dict(page_format=5)
    require(copy.upgrade(journal_source, target, **flags) == 5, "Format changed")
    require(expected == evidence(target, clean, EXTRA), "Facts changed")
    read_pages(target, clean, codes)
    # Check the earlier four-argument projection (and any separate journal input).
    verify_seat_copy(target, clean, 5, codes)
    if not prior:
        # Keep the entire first page correct. Change a later seat, skip a
        # continuation or corrupt one boundary and require rollback each time.
        check_page_boundary(journal_source)
        ddl = copy.page_upgrade()
        for marker, changed in (
            ("DO $result$", "SELECT 1/0;\nDO $result$"),
            ("s.slot,s.amount,s.state,s.payment_state,s.matched,s.provider,s.seat_no,\n",
             "s.slot,s.amount + (s.seat_no=501)::int,s.state,s.payment_state,s.matched,s.provider,s.seat_no,\n"),
            ("after_ref,after_seat) s", "after_ref,after_seat+1) s"),
            ("p.reason,i.codes", "CASE WHEN p.seat_no=501 THEN 'missing_order' ELSE p.reason END,i.codes"),
            ("WHERE NOT details OR p.matched", "WHERE (NOT details OR p.matched) AND p.seat_no IS DISTINCT FROM 501"),
        ):
            require(ddl.count(marker) == 1, "Missing comparison fixture")
            with patch.object(copy, "page_upgrade", return_value=ddl.replace(marker, changed)):
                refuse(journal_source, flags, failure=ValueError)
        for drift in (
            b"ALTER FUNCTION club.order_issues(int,int,text,uuid,uuid) STRICT;",
            b"REVOKE EXECUTE ON FUNCTION club.finance_journal(int,int,timestamptz,timestamptz) FROM club_runtime;",
            b"ALTER POLICY report_event ON club.receipt USING (false);",
            b"CREATE INDEX entry_report_page ON club.entry(number);",
        ):
            with TemporaryDirectory(dir=source.parent) as temp:
                broken = Path(temp) / "changed"
                shutil.copytree(journal_source, broken)
                offline(broken, clean, drift)
                refuse(broken, flags, failure=copy.PageCopyRefused)
        print("Page rollback: metadata, journal, permission, index, tail amounts, reasons and continuation OK.")
    require(before == snapshot(journal_source) and frozen == snapshot(source), "Source changed")
    print(f"Page copy large ({prior or 'direct'}): 2005 rows, 7 discrepancies, CSV and unchanged sources OK.")


def check(old, prior):
    clean = launcher.clean_environment()
    with TemporaryDirectory(prefix="migo-page-copy-") as temp:
        base = Path(temp).resolve()
        one, two = base / "one", base / "two"
        left, right = prepare(old, clean, one, 3), prepare(old, clean, two, 5)
        small(old, clean, one, left, right, prior)
        small(old, clean, two, right, left, prior)
        large(old, clean, base / "large", prior)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__, allow_abbrev=False)
    parser.add_argument("--old-root", type=Path, required=True)
    parser.add_argument("--prior", choices=("owner", "classified", "legacy"),
                        help="First upgrade a trusted earlier Release without an issue journal.")
    options = parser.parse_args()
    check(options.old_root.resolve(strict=True), options.prior)
