"""Cross-page payment reasons, only on synthetic LocalClub data."""
from collections import Counter
from pathlib import Path
from tempfile import TemporaryDirectory

from check_club_discrepancies import EXTRA, owner_cases, seed_pages
from check_club_finance_copy import evidence
from check_club_staff import staff_client
from check_club_upgrade import credentials
from check_coach_statement import offline
from check_coach_upgrade import run
from check_local_club import Club, require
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


def dense(folder, clean):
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
    before = evidence(folder, clean, EXTRA)

    def verify(port, key):
        api = Club(port, key)
        post, login = staff_client(api, credentials(folder.with_suffix(".txt")))
        users = login(6), login(7)
        query = dict(actor="finance", date=api.read("guest")["days"][2], start="12:00")
        expected = compare(post, users, query, 1503, {"all": 102, "seat_details": 51, "seat_log": 50})
        cases = owner_cases(post, login(0), query["date"], [query["date"]], "waiting")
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
    run(folder, clean, verify)
    require(before == evidence(folder, clean, EXTRA), "Dense search changed evidence")
    print("Payment search pages: 50, 51, 102 matches, seats 500/501 of the same game, 18 unchanged tables.")


if __name__ == "__main__":
    with TemporaryDirectory(prefix="migo-reason-search-") as tmp:
        folder, clean = Path(tmp).resolve()/"source", clean_environment()
        run(folder, clean, lambda *_: None, version=5)
        seed_pages(folder, clean)
        verify_search(folder, clean)
        dense(folder, clean)
