"""Compare two seat projections only inside newly created, synthetic LocalClub clusters."""
import argparse
import json
from pathlib import Path
from statistics import median
from tempfile import TemporaryDirectory

from check_club_discrepancies import EXTRA, evidence, offline, run, seed_pages
from check_local_club import require
from run_local_club import clean_environment
from upgrade_local_club import SQL, previous_seat_input, report_definition


def install(source, clean, definition):
    # The fixture has no user-supplied path. Keep the existing signature, role and grants.
    ddl = "CREATE OR REPLACE FUNCTION club.seat_review_rows(" + definition
    offline(source, clean, ddl.encode())


def measure(source, clean, size, actor, query):
    sql = f"""BEGIN READ ONLY;
SET LOCAL ROLE club_runtime;
SET LOCAL club.tenant='1';
SET LOCAL club.venue='1';
SET LOCAL club.actor='{actor}';
EXPLAIN (ANALYZE, BUFFERS, SETTINGS, TIMING OFF, FORMAT JSON)
SELECT r.* FROM (SELECT date_trunc('day',now(),'Asia/Novosibirsk') d) base CROSS JOIN LATERAL {query} r;
COMMIT;"""
    text = offline(source, clean, sql.encode()).decode(errors="replace")
    plan = json.JSONDecoder().raw_decode(text[text.index("[", text.index("QUERY PLAN")):])[0][0]
    node = plan["Plan"]
    rows = 7 if actor == "owner" else min(size, 501)
    require(node["Actual Rows"] == rows and node["Actual Loops"] == 1, "Unexpected result shape")
    return (plan["Execution Time"], int(node["Shared Hit Blocks"]), int(node["Shared Read Blocks"]),
            int(node["Temp Written Blocks"]))


def check(size):
    clean = clean_environment()
    current = report_definition((SQL / "play.sql").read_text(encoding="utf-8"), "seat_review_rows", paged=True)
    old = previous_seat_input(current)
    with TemporaryDirectory(prefix="migo-seat-read-") as directory:
        source = Path(directory).resolve() / "source"
        run(source, clean, lambda *_: None, version=5)
        seats = {500: 83, 2005: 501, 5000: 1000}[size]
        seed_pages(source, clean, bookings=size - 3 * seats, seats=seats)
        before = evidence(source, clean, EXTRA)
        queries = {
            "owner": "club.complete_review(1,1,d,d+interval '168 hours')",
            "finance": "club.finance_page(1,1,d,d+interval '168 hours',0,0,false)",
        }
        samples = {(actor, mode): [] for actor in queries for mode in ("original", "current")}
        for mode in ("original", "current", "current", "original", "original", "current"):
            install(source, clean, old if mode == "original" else current)
            for actor, query in queries.items():
                sample = measure(source, clean, size, actor, query)
                samples[actor, mode].append(sample)
                print(f"Seat plan: {size} {actor} {mode}, ms/hits/reads/temp {sample}", flush=True)
        for (actor, mode), runs in samples.items():
            elapsed, hits, reads, temp = map(median, zip(*runs, strict=True))
            print(f"Seat median: {size} {actor} {mode}, {elapsed:.3f} ms, {hits} hits, {reads} reads, {temp} temp writes.")
        require(before == evidence(source, clean, EXTRA), "Stored facts changed")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__, allow_abbrev=False)
    parser.add_argument("--size", type=int, choices=(500, 2005, 5000))
    options = parser.parse_args()
    for volume in ([options.size] if options.size else [500, 2005, 5000]):
        check(volume)
