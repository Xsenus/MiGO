"""Verify the journal upgrade against a trusted preview-only Release on disposable data."""
import argparse
from pathlib import Path
import shutil
from tempfile import TemporaryDirectory
from unittest.mock import patch

import run_local_club as launcher
import upgrade_local_club as copy
from check_club_discrepancies import HISTORY, ISSUES, offline, prepare_issue_orders, verify_issue_copy
from check_club_upgrade import credentials, snapshot
from check_local_club import require
from check_owner_summary_copy import refuse


def failures(source, clean, version):
    flags = dict(issue_format=version)
    for sql in (b"REVOKE EXECUTE ON FUNCTION club.finance_journal(int,int,timestamptz,timestamptz) FROM club_runtime;",
                b"ALTER POLICY scoped_issues ON club.payment_issue USING (false);",
                b"DROP INDEX club.payment_issue_recent;",
                b"ALTER FUNCTION club.order_issues(int,int,text,uuid,uuid) STRICT;"):
        with TemporaryDirectory(dir=source.parent) as tmp:
            changed = Path(tmp) / "changed"
            shutil.copytree(source, changed)
            offline(changed, clean, sql)
            refuse(changed, flags, failure=copy.IssuePageRefused)

    # A defect visible only after the initial twenty events must still
    # prevent publication. Also check attribution to the historical seat.
    ddl = copy.issue_upgrade()
    for before, after in (("SELECT p.reason,p.recorded_at,p.event_id FROM club.payment_issue",
                           "SELECT CASE WHEN boundary IS NOT NULL AND p.reason='reused' THEN 'late' "
                           "ELSE p.reason END AS reason,p.recorded_at,p.event_id FROM club.payment_issue"),
                          ("WHERE seat>0 AND s.slot=game_slot", "WHERE seat<0 AND s.slot=game_slot"),
                          ("AND entry_ref>0 AND seat>=0", "AND entry_ref>0 AND seat>=0 AND marker IS NULL")):
        require(ddl.count(before) == 1, "Missing test projection")
        with patch.object(copy, "issue_upgrade", return_value=ddl.replace(before, after)):
            refuse(source, flags, failure=copy.IssueHistoryChanged)
    print("Issue rollback: changed grant, policy, index, function, reason, seat and missing continuation refused.", flush=True)


def check(old, install_journal=False):
    clean = launcher.clean_environment()
    for version in (3, 5):
        with TemporaryDirectory(prefix="migo-prior-issues-") as tmp:
            source = Path(tmp).resolve() / "source"
            with patch.object(launcher, "ROOT", old):
                prepare_issue_orders(source, clean, version)
            codes = credentials(source.with_suffix(".txt"))
            require(b'stored_issues = "14"' in offline(source, clean, ISSUES), "Wrong dispute count")
            offline(source, clean, HISTORY)
            if install_journal:
                refuse(source, dict(issue_format=version), failure=copy.IssuePageRefused)
                original, source = source, source.parent / "journal"
                frozen = snapshot(original)
                require(copy.upgrade(original, source, journal_format=version) == version, "Journal install failed")
            if version == 5:
                failures(source, clean, version)
            verify_issue_copy(source, clean, version, codes)
            if install_journal:
                require(frozen == snapshot(original), "Pre-journal files changed")
                print(f"Journal chain: format {version}, separate journal and page copies verified.", flush=True)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__, allow_abbrev=False)
    parser.add_argument("--old-root", type=Path, required=True)
    parser.add_argument("--install-journal", action="store_true", help="First copy a build with owner counts only.")
    options = parser.parse_args()
    check(options.old_root.resolve(strict=True), options.install_journal)
