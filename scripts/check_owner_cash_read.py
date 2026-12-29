"""Compare the initial owner summary with its refreshed copy. Disposable PostgreSQL 18 only."""
import argparse
import json
import re
from pathlib import Path
from statistics import median
from tempfile import TemporaryDirectory
from time import perf_counter_ns
from unittest.mock import patch

import run_local_club as launcher
from check_cash_receipts import TABLES
from check_club_discrepancies import seed_pages
from check_club_finance_copy import evidence
from check_club_staff import staff_client
from check_club_upgrade import credentials, snapshot
from check_coach_statement import offline
from check_coach_upgrade import run
from check_local_club import Club, require
from check_owner_cash_copy import owner_identity
from upgrade_local_club import upgrade


def plan(folder, clean):
    # The outer plan shows the definer call and cumulative buffers, not its internal joins.
    sql = b"""BEGIN READ ONLY;
    SET LOCAL ROLE club_runtime;
    SET LOCAL club.tenant='1'; SET LOCAL club.venue='1'; SET LOCAL club.actor='owner';
    DO $plan$
    DECLARE
        first_slot timestamptz:=date_trunc('day',now(),'Asia/Novosibirsk');
        q text:='SELECT * FROM club.owner_cash_review(1,1,$1,$2) ORDER BY reason NULLS FIRST';
        node json;
    BEGIN
        EXECUTE q USING first_slot,first_slot+interval '168 hours';
        EXECUTE 'EXPLAIN (ANALYZE,BUFFERS,SETTINGS,FORMAT JSON) '||q INTO node
            USING first_slot,first_slot+interval '168 hours';
        node:=node->0->'Plan';
        PERFORM set_config('probe.plan',concat_ws(',',node->>'Plan Rows',node->>'Actual Rows',
            node->>'Shared Hit Blocks',node->>'Shared Read Blocks',
            node->>'Temp Read Blocks',node->>'Temp Written Blocks'),true);
    END $plan$;
    SELECT current_setting('probe.plan') AS report_plan;
    COMMIT;"""
    sample, = re.findall(rb'report_plan = "([0-9.,]+)"', offline(folder, clean, sql))
    estimate, rows, hits, reads, temp_read, temp_write = map(float, sample.split(b","))
    require(rows > 1, "Expected issue rows as well as a summary")
    print(f"Owner orders plan {folder.name}: estimated {estimate:g} rows, actual {rows:g}, "
          f"shared hits {hits:g}, reads {reads:g}, temp read {temp_read:g}, written {temp_write:g}.", flush=True)


def measure(folder, clean, codes, expected, trial):
    def read(port, key):
        post, login = staff_client(Club(port, key), codes)
        owners = login(0), login(1)
        query = dict(actor="owner", date=None, discrepancySummary=True, completeSummary=True)
        payments = post("/report", query, owners[0])
        total = payments["total"]
        require(total["checkedBookings"] == 502 and total["checkedSeats"] == 1503
                and total["bookingDiscrepancies"] + total["seatDiscrepancies"] == 7
                and payments.get("complete") is True and "cash" not in payments, "Unexpected payment report")
        query["includeCash"] = True
        times = []
        for i in range(-4, 100):
            start = perf_counter_ns()
            report = post("/report", query, owners[i % 2])
            elapsed = (perf_counter_ns() - start) / 1_000_000
            if not expected:
                require(report["cash"]["documents"] == 1, "Missing document")
                expected.update(report)
            require(report == expected == dict(payments, cash=report["cash"]), "Different report")
            if i >= 0:
                times.append(elapsed)
        times.sort()
        size = len(json.dumps(expected, separators=(",", ":"), ensure_ascii=False).encode())
        print(f"Owner orders API {trial} {folder.name}: 100 reads, p50 {median(times):.2f}, "
              f"p95 {times[94]:.2f}, p99 {times[98]:.2f} ms, compact JSON {size} bytes.", flush=True)

    run(folder, clean, read)


def check(old):
    clean = launcher.clean_environment()
    with TemporaryDirectory(prefix="migo-owner-read-") as tmp:
        source, target = (Path(tmp).resolve() / name for name in ("original", "refreshed"))
        with patch.object(launcher, "ROOT", old):
            run(source, clean, lambda *_: None, version=5)
        seed_pages(source, clean)
        codes = credentials(source.with_suffix(".txt"))
        tables = TABLES + ("access",)
        before, identity = evidence(source, clean, tables), owner_identity(source, clean)
        files = snapshot(source)
        require(upgrade(source, target, owner_orders_format=5) == 5, "Format changed")
        require(files == snapshot(source) and identity == owner_identity(target, clean), "Source or identity changed")
        for folder in (source, target):
            plan(folder, clean)
        # Same API and fixture on both sides. Reopen for each series, alternating which copy goes first.
        expected = {}
        for trial in range(1, 4):
            for folder in ((source, target) if trial % 2 else (target, source)):
                measure(folder, clean, codes, expected, trial)
        require(before == evidence(source, clean, tables) == evidence(target, clean, tables), "Stored facts changed")
        print("Owner orders API: 600 measured reads, 2 owners, 2005 records, 7 payment issues, 1 receipt, "
              "identical summaries and 20 unchanged tables.")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__, allow_abbrev=False)
    parser.add_argument("--old-root", type=Path, required=True, help="Trusted 93bcc46 Release build.")
    check(parser.parse_args().old_root.resolve(strict=True))
