"""LocalClub finance timing. Only runs on a newly generated, disposable PostgreSQL 18 cluster."""
import argparse
from pathlib import Path
import re
from statistics import median
import subprocess
from tempfile import TemporaryDirectory
from types import SimpleNamespace

from check_coach_statement import offline
from run_local_club import ROOT, clean_environment, port, run


# Two receipts and one applied event per booking, covering the whole week at three sites.
SEED = (ROOT / "tests/local-club/finance-read.sql").read_text(encoding="utf-8").encode("ascii")

# Evolve only the anonymous benchmark created by SEED. No background worker
# runs in single-user mode, so pending and confirmed refunds stay distinct.
MIXED = (ROOT / "tests/local-club/finance-states.sql").read_text(encoding="utf-8").encode("ascii")

# Run in the database with the application's role. No network or CSV overhead in the samples.
MEASURE = b"""BEGIN READ ONLY;
SET LOCAL ROLE club_runtime;
SET LOCAL club.tenant='1';
SET LOCAL club.venue='1';
SET LOCAL club.actor='finance';
DO $$
DECLARE i int; ok boolean; started timestamptz; durations int[] := '{}';
BEGIN
    FOR i IN 1..110 LOOP
        started := clock_timestamp();
        SELECT count(*)=252 AND count(DISTINCT ref)=252 AND
               bool_and(matched AND amount=120000) AND
               count(*) FILTER(WHERE state='confirmed' AND payment_state='paid')=@confirmed@ AND
               count(*) FILTER(WHERE state='attended' AND payment_state='paid')=@other@ AND
               count(*) FILTER(WHERE state='cancelled' AND payment_state='requested')=@other@ AND
               count(*) FILTER(WHERE state='cancelled' AND payment_state='refunded')=@other@ INTO ok
        FROM club.reconciliation(1,1,'2044-02-01 02:00Z','2044-02-08 02:00Z');
        IF ok IS NOT TRUE THEN RAISE EXCEPTION 'Wrong report count'; END IF;
        IF i>10 THEN
            durations:=array_append(durations,(extract(epoch from clock_timestamp()-started)*1000000)::int);
        END IF;
    END LOOP;
    PERFORM set_config('club.timings',array_to_string(durations,','),true);
END $$;
SELECT current_setting('club.timings') AS times_us;
EXPLAIN (ANALYZE,BUFFERS,COSTS OFF,TIMING OFF)
SELECT * FROM club.reconciliation(1,1,'2044-02-01 02:00Z','2044-02-08 02:00Z');
COMMIT;"""


def measurement(mixed):
    return MEASURE.replace(b"@confirmed@", b"63" if mixed else b"252").replace(b"@other@", b"63" if mixed else b"0")


def check(mixed=False, pressure=False):
    clean = clean_environment()
    if not subprocess.check_output(["initdb", "--version"], env=clean).startswith(b"initdb (PostgreSQL) 18."):
        raise SystemExit("PostgreSQL 18 required")
    if pressure:
        # Each mode occurs first, second and third once, always on a fresh cluster.
        for mode in ("quiet", "export", "bounded", "export", "bounded", "quiet", "bounded", "quiet", "export"):
            with TemporaryDirectory(prefix="migo-finance-pressure-") as directory:
                options = SimpleNamespace(append_staff=None, staff_codes=None, staff_roster=None,
                                          database_only=True, port=port())
                run(options, clean, Path(directory).resolve(), finance_pressure=mode)
        return
    with TemporaryDirectory(prefix="migo-finance-read-") as directory:
        root = Path(directory).resolve()
        options = SimpleNamespace(append_staff=None, staff_codes=None, staff_roster=None,
                                  database_only=True, port=port())
        run(options, clean, root)
        if b'all_orders = "756"' not in offline(root, clean, SEED):
            raise AssertionError("Expected 3 x 252 paid orders")
        if mixed and b'all_refunds = "189"' not in offline(root, clean, MIXED):
            raise AssertionError("Expected 3 x 63 confirmed refunds")
        print("Profile: " + ("confirmed, attended, requested, refunded" if mixed else "paid"))
        for trial in range(1, 4):
            result = offline(root, clean, measurement(mixed))
            sample, = re.findall(rb'times_us = "([0-9,]+)"', result)
            values = sorted(int(t) / 1000 for t in sample.split(b","))
            if len(values) != 100:
                raise AssertionError("Incomplete report timing")
            hits = re.search(rb"Buffers: shared hit=([0-9]+)", result)
            print(f"Finance {trial}: 252 bookings, 100 reads, median {median(values):.3f} ms, "
                  f"p95 {values[94]:.3f} ms, p99 {values[98]:.3f} ms, "
                  f"shared hits on next read {int(hits[1]) if hits else 'unavailable'}", flush=True)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__, allow_abbrev=False)
    modes = parser.add_mutually_exclusive_group()
    modes.add_argument("--mixed", action="store_true", help="Include visits and both stages of cancellation.")
    modes.add_argument("--pressure", action="store_true", help="Compare another club with and without report load.")
    options = parser.parse_args()
    check(options.mixed, options.pressure)
