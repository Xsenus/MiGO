"""Cross-page payment reasons, only on synthetic LocalClub data."""
import argparse
import json
from collections import Counter
from concurrent.futures import ThreadPoolExecutor
from pathlib import Path
from statistics import median
from tempfile import TemporaryDirectory
from threading import Barrier
from time import perf_counter_ns

from check_club_discrepancies import EXTRA, owner_cases, seed_pages
from check_club_finance_copy import evidence
from check_club_staff import staff_client
from check_club_upgrade import credentials
from check_coach_statement import offline
from check_coach_upgrade import run
from check_local_club import Club, require
from inspect_disputes import Totals, inspect_disputes
from run_local_club import clean_environment


def compare(post, users, query, size, filters):
    # Independent reference from the original reports. Keep each mismatch's
    # position among ALL records to check the partition at the 50th match.
    after, checked = "", 0
    positions = []
    while True:
        params = dict(query, after=after)
        full = post("/report", params, users[0])
        detail = post("/report", dict(params, discrepanciesOnly=True), users[1])
        offsets = {r["number"]: i for i, r in enumerate(full["rows"], checked+1)}
        positions.extend((offsets[r["number"]], r) for r in detail["rows"])
        checked += len(full["rows"])
        if not full["page"]["more"]:
            break
        require(checked < size, "Repeated payment page")
        after = full["page"]["last"]
    require(checked == size, "Wrong fixture size")
    for reason, count in filters.items():
        matches = [(i, r) for i, r in positions if reason == "all" or r["reason"] == reason]
        require(len(matches) == count, "Unexpected number of payment discrepancies")
        after, previous = "", 0
        for offset in range(0, max(1, count), 50):
            batch = matches[offset:offset+50]
            rows = [r for i, r in batch]
            more = offset+50 < count
            end = batch[-1][0] if more else size
            last = rows[-1]["date"] + "T" + rows[-1]["start"] + "/" + rows[-1]["number"] if rows else None
            result = post("/report", dict(query, discrepanciesOnly=True, reasonFilter=reason, after=after),
                          users[(offset//50) % 2])
            require(result == dict(query, days=full["days"], reasonFilter=reason, rows=rows,
                    page=dict(after=after, last=last, more=more),
                    total=dict(checkedRows=end-previous, discrepancies=len(rows),
                               byReason=dict(Counter(r["reason"] for r in rows)))),
                    "Reason search lost a row, evidence, count or cursor")
            previous, after = end, last
    return [row for _, row in positions]


def verify_search(folder, clean):
    before = evidence(folder, clean, EXTRA)
    codes = credentials(folder.with_suffix(".txt"))

    def verify(port, key):
        api = Club(port, key)
        post, login = staff_client(api, codes)
        day = api.read("guest")["days"][2]
        users = login(6), login(7)
        base = dict(actor="finance", date=day)
        compare(post, users, base, 2005, {"all": 7, "seat_roster": 1, "latest_receipt": 2, "unclassified": 0})
        compare(post, users, dict(base, date=None), 2005, {"all": 7, "seat_log": 1})
        compare(post, users, dict(base, start="11:00"), 502, {"all": 4, "seat_details": 0})
        compare(post, users, dict(base, start="12:00"), 1503, {"all": 3, "receipt_history": 0})
        compare(post, users, dict(base, start="09:00"), 0, {"all": 0})
        query = dict(base, after="", reasonFilter="all", discrepanciesOnly=True)
        for who in (None, login(0), login(2), (users[0][0], users[1][1])):
            post("/report", query, who, 403)
        for change in (dict(tenant=2), dict(venue=2), dict(after="bad"), dict(after=None),
                       dict(reasonFilter=""), dict(reasonFilter="late"), dict(reasonFilter=1),
                       dict(discrepanciesOnly=False), dict(cashReview=True), dict(cashFilter="issues"),
                       dict(issueNumber="MG-0001", start="11:00"), dict(cashNumber="MG-0001", start="11:00"),
                       dict(start="12:00", after=day+"T11:00/MG-0001")):
            post("/report", dict(query, **change), users[0], 400)
        post("/report", dict(query, actor="owner"), login(0), 403)

    run(folder, clean, verify)
    require(before == evidence(folder, clean, EXTRA), "Searching changed evidence")
    print("Payment search: 2005 rows, 7 discrepancies, day/week/hour, two finance accounts, D2 scope, journal and counts OK.")


def measure_reads(post, owners, query, expected, profile):
    # Same HTTP route, alternating real D2 sessions. Timing includes decoding.
    size = len(json.dumps(expected, separators=(",", ":"), ensure_ascii=False).encode())
    count = 100 if profile else 3
    for trial in range(1, 4):
        times = []
        for i in range(count):
            start = perf_counter_ns()
            response = post("/staff/dispute", query, owners[i % 2])
            times.append((perf_counter_ns() - start) / 1e6)
            require(response == expected, "Owner read changed during measurement")
        times.sort()
        tail = f", p95 {times[94]:.2f}, p99 {times[98]:.2f}" if profile else ""
        print(f"Owner {query['action']} warm {trial}: {count} reads, median {median(times):.2f}{tail} ms, "
              f"compact JSON {size} bytes.", flush=True)


def concurrent_decision(post, owners, date, cases, profile):
    """Two competing decisions and two readers at the same page boundary."""
    path = "/staff/dispute"
    rights = post(path, dict(actor="owner", action="options"), owners[0])
    base = dict(actor="owner", run=rights["run"], revision=rights["revision"], date=date)
    page = dict(base, action="cases", filter="waiting", after="")
    first = post(path, page, owners[0])
    following = dict(page, after=first["page"]["last"])
    second = post(path, following, owners[1])
    require(len(cases) == 106 and first["rows"] == cases[:10] and second["rows"] == cases[10:20]
            and cases[9]["number"].startswith("OP-")
            and cases[9]["number"].rsplit("-", 1)[0] == cases[10]["number"].rsplit("-", 1)[0],
            "Expected the boundary inside one game")
    target = dict(base, action="inspect", number=cases[9]["number"], start=cases[9]["start"])
    for field in ("tenant", "venue"):
        post(path, dict(target, **{field: 2}), owners[0], 400)
    post(path, target, (owners[0][0], owners[1][1]), 403)
    opened = post(path, target, owners[0])
    require(not opened["closed"] and opened["reason"] == cases[9]["reason"] and
            post(path, target, owners[1]) == opened, "Owners selected different seats")
    measure_reads(post, owners, page, first, profile)
    measure_reads(post, owners, target, opened, profile)

    requests = [dict(target, action="close", stamp=opened["stamp"], decision=reason)
                for reason in ("reconciled", "corrected")]
    ready = Barrier(4, timeout=10)

    def send(command, index):
        ready.wait()
        return post(path, command, owners[index], (200, 409) if command["action"] == "close" else 200)

    with ThreadPoolExecutor(max_workers=4) as pool:
        a, b, during, inspected = pool.map(send, [*requests, page, target], [0, 1, 0, 1])
    closed = [i for i, result in enumerate((a, b)) if result.get("closed")]
    require(len(closed) == 1 and {"error": "stale"} in (a, b), "Competing owners both won or both lost")
    winner, = closed
    saved = (a, b)[winner]
    event = saved["resolution"]
    require(event["own"] and event["actor"] == "owner" and event["sequence"] == 1
            and event["decision"] == requests[winner]["decision"] and saved["stamp"] == opened["stamp"]
            and post(path, requests[winner], owners[winner]) == saved, "A retry changed the decision")
    for i, user in enumerate(owners):
        entry = dict(event, own=i == winner)
        current = post(path, target, user)
        history = post(path, dict(target, action="history"), user)
        require(current == dict(saved, resolution=entry) and history["entries"] == [entry]
                and not history["hasEarlier"], "Wrong author, repeated decision or incomplete history")
        if i == 1:
            require(inspected in (opened, current), "Concurrent inspection mixed two revisions")

    refreshed = post(path, page, owners[1])
    require(during in (first, refreshed) and refreshed["rows"] == cases[:9] + cases[10:11]
            and post(path, following, owners[0]) == second, "Closing the cursor skipped or duplicated a seat")
    require(owner_cases(post, owners[0], date, [date], "waiting") == cases[:9] + cases[10:]
            and owner_cases(post, owners[1], date, [date], "closed") == [dict(cases[9], status="closed")],
            "The closed seat was lost or a neighboring seat moved")
    summary = post("/report", dict(actor="owner", date=date, discrepancySummary=True, completeSummary=True,
                                   includeCash=True, includeDecisions=True), owners[0])
    require(summary["decisions"] == dict(records=106, unreviewed=105, reopened=0, closed=1),
            "Owner decision totals do not match the pages")
    print("Owner case race: two owners, two readers, one decision, stable cursor, 105 waiting and 1 closed.", flush=True)
    return target, winner, saved, following, second


def dense(folder, clean, *, profile=False):
    # This is the last step on the stopped disposable fixture. Add 50 more
    # seat_details cases and 49 more seat_log cases in two separate games.
    offline(folder, clean, b"""BEGIN;
    UPDATE club.game g SET roster=jsonb_set(roster,'{Seats}',(
        SELECT jsonb_agg(CASE WHEN n BETWEEN 2 AND 49 OR n IN (500,501)
            THEN jsonb_set(item,'{Amount}','1') ELSE item END ORDER BY n)
        FROM jsonb_array_elements(g.roster->'Seats') WITH ORDINALITY AS s(item,n)))
    WHERE tenant=1 AND venue=1 AND court=1;
    DELETE FROM club.play_log l USING club.game g
    WHERE (l.tenant,l.venue,l.game_id)=(g.tenant,g.venue,g.id) AND (g.tenant,g.venue,g.court)=(1,1,2)
      AND l.revision BETWEEN 4 AND 100 AND l.revision%2=0;
    COMMIT;""")
    protected = EXTRA + ("cash_event", "dispute_policy")
    before = evidence(folder, clean, protected)
    codes = credentials(folder.with_suffix(".txt"))
    checkpoint = None

    def verify(port, key):
        nonlocal checkpoint
        api = Club(port, key)
        post, login = staff_client(api, codes)
        users = login(6), login(7)
        query = dict(actor="finance", date=api.read("guest")["days"][2], start="12:00")
        expected = compare(post, users, query, 1503, {"all": 102, "seat_details": 51, "seat_log": 50})
        owners = login(0), login(1)
        cases = owner_cases(post, owners[0], query["date"], [query["date"]], "waiting")
        selected = [(r["number"], r["reason"]) for r in cases if r["start"] == "12:00" and r["reason"] != "receipt"]
        require(selected == [(r["number"], r["reason"]) for r in expected],
                "Owner case pages renumbered a historical seat or changed the payment reason")
        print("Owner case pages: 102 seat discrepancies match independent finance pages in order.", flush=True)
        params = dict(query, discrepanciesOnly=True, reasonFilter="seat_details")
        first = post("/report", dict(params, after=""), users[0])
        last = post("/report", dict(params, after=first["page"]["last"]), users[1])
        game = first["rows"][-1]["number"].rsplit("-", 1)[0]
        require(first["rows"][-1]["number"] == game+"-500" and last["rows"][0]["number"] == game+"-501",
                "Search boundary must preserve the game and seat")
        checkpoint = concurrent_decision(post, owners, query["date"], cases, profile)

    def restart(port, key):
        target, winner, saved, following, second = checkpoint
        path = "/staff/dispute"
        post, login = staff_client(Club(port, key), codes)
        user = login(winner)
        access = post(path, dict(actor="owner", action="options"), user)
        current = access["run"]
        require(post(path, following, user, 409) == {"error": "reset"}, "Previous run still active")
        require(post(path, dict(following, run=current), user) == dict(second, run=current)
                and post(path, dict(target, run=current), user) == dict(saved, run=current),
                "Restart lost the original decision or moved the next page")

    run(folder, clean, verify)
    run(folder, clean, restart)
    require(before == evidence(folder, clean, protected), "Dense search changed evidence or permissions")
    result = offline(folder, clean, b"""BEGIN READ ONLY;
    SELECT count(*) AS decisions, count(*) FILTER (WHERE tenant=1 AND venue=1 AND seat>0
        AND sequence=1 AND actor='owner') AS expected FROM club.dispute_decision;
    COMMIT;""")
    require(b'decisions = "1"' in result and b'expected = "1"' in result, "Decision outside the target club")
    require(inspect_disputes(folder) == Totals(0, 0, 0, 1, 1, 1, 0, 0, 0, 0, 0),
            "Decision audit lost the historical seat or the implicit owner permission")
    print("Owner case restart: previous run refused, same seat and next page, two clubs, 20 unchanged tables.")
    print("Payment search pages: 50, 51, 102 matches, seats 500/501 of the same game.")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__, allow_abbrev=False)
    parser.add_argument("--profile", action="store_true", help="Run 3 x 100 warm reads per owner operation.")
    args = parser.parse_args()
    with TemporaryDirectory(prefix="migo-reason-search-") as tmp:
        folder, clean = Path(tmp).resolve()/"source", clean_environment()
        run(folder, clean, lambda *_: None, version=5)
        seed_pages(folder, clean)
        verify_search(folder, clean)
        dense(folder, clean, profile=args.profile)
