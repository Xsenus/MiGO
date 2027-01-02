"""Exercise the stopped seat-report upgrade with synthetic clubs from a trusted earlier Release build."""
import argparse
from hashlib import sha256
from pathlib import Path
import shutil
from tempfile import TemporaryDirectory
from unittest.mock import patch

import run_local_club as launcher
import upgrade_local_club as copy
from check_club_discrepancies import offline, run, seed_pages, verify_seat_copy as verify_copy
from check_club_upgrade import credentials
from check_local_club import require
from check_owner_summary_copy import refuse


def check_failures(source, clean):
    flags = dict(seat_format=5)
    signature = b"club.seat_review_rows(int,int,timestamptz,timestamptz,bigint,bigint,boolean)"
    for drift in (b"ALTER FUNCTION " + signature + b" STRICT;",
                  b"REVOKE EXECUTE ON FUNCTION club.complete_review(int,int,timestamptz,timestamptz) FROM club_runtime;",
                  b"ALTER POLICY report_game ON club.game USING (false);"):
        with TemporaryDirectory(dir=source.parent) as tmp:
            broken = Path(tmp) / "changed"
            shutil.copytree(source, broken)
            offline(broken, clean, drift)
            refuse(broken, flags, failure=copy.SeatCopyRefused)

    # A self-consistent but incorrect replacement affects only the last seat
    # of each game, after the 501-row lookahead of the first page.
    ddl = copy.seat_upgrade()
    source_sql = (copy.SQL / "play.sql").read_text(encoding="utf-8")
    good = copy.report_definition(source_sql, "seat_review_rows", paged=True)
    bad = good.replace("h.ordinal, diagnosis.reason", "h.ordinal+(h.ordinal=501)::int, diagnosis.reason")
    require(good != bad and ddl.count(good) == 1, "Missing boundary probe")

    def fingerprint(definition):
        return sha256(definition.split("$$")[1].encode("utf-8")).hexdigest()

    changed = ddl.replace(good, bad).replace(fingerprint(good), fingerprint(bad))
    with patch.object(copy, "seat_upgrade", return_value=changed):
        refuse(source, flags, failure=copy.SeatRowsChanged)
    print("Seat rollback: different ACL, policy, strictness and changed historical position refused.", flush=True)


def check(old):
    clean = launcher.clean_environment()
    for version in (3, 5):
        with TemporaryDirectory(prefix="migo-prior-seats-") as tmp:
            source = Path(tmp).resolve() / "source"
            with patch.object(launcher, "ROOT", old):
                run(source, clean, lambda *_: None, version=version)
            seed_pages(source, clean)
            codes = credentials(source.with_suffix(".txt"))
            if version == 5:
                check_failures(source, clean)
            verify_copy(source, clean, version, codes)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__, allow_abbrev=False)
    parser.add_argument("--old-root", type=Path, required=True)
    check(parser.parse_args().old_root.resolve(strict=True))
