"""Check read-only finance diagnostics on a new, disposable staff club only."""
import argparse
import re
from collections import Counter
from concurrent.futures import ThreadPoolExecutor
from pathlib import Path
from tempfile import TemporaryDirectory
from unittest.mock import patch

import run_local_club as launcher
from check_club_finance_copy import evidence
from check_club_staff import staff_client
from check_club_upgrade import credentials, snapshot
from check_coach_statement import offline
from check_coach_upgrade import run
from check_local_club import Club, choice, command, require
from run_local_club import ROOT, clean_environment
from upgrade_local_club import upgrade


# The shared paid booking has the same ID in a second club and a second venue.
# Lose its first receipt and corrupt its last one. Only the gap should count.
# The other scopes each have a different discrepancy and must stay invisible.
DIVERGENCE = b"""
INSERT INTO club.payment_issue(tenant,venue,order_id,event_id,reason,provider_payment,amount,currency,outcome)
SELECT tenant,venue,id,gen_random_uuid(),'late',provider_payment,amount,currency,'confirmed'
FROM club.payment_order WHERE tenant<>1 OR venue<>1;
UPDATE club.receipt SET snapshot=jsonb_set(snapshot,'{price}','119999') WHERE action='pay';
DELETE FROM club.receipt r USING club.entry e
WHERE (r.tenant,r.venue,r.entry_id)=(e.tenant,e.venue,e.id) AND (r.tenant,r.venue)=(1,1)
  AND e.payment='paid' AND r.version=1;
WITH numbered AS (
    SELECT id,row_number() OVER(ORDER BY number) n FROM club.entry
    WHERE tenant=1 AND venue=1 AND customer='player' AND status='cancelled'
)
UPDATE club.receipt r SET action=CASE WHEN n=3 THEN 'move' ELSE action END,
    snapshot=CASE WHEN n<=2 THEN snapshot-'price' ELSE snapshot END
FROM numbered WHERE tenant=1 AND venue=1 AND entry_id=id AND version=2 AND n<=3;
UPDATE club.game SET roster=jsonb_set(roster,'{Seats,0,Amount}','1') WHERE court=1;
DELETE FROM club.play_log l USING club.game g WHERE l.game_id=g.id AND g.court=2 AND l.revision=2;
UPDATE club.game SET roster=roster #- '{Seats,0}' WHERE court=3;
"""
EXTRA = ("payment_issue", "refund_part", "refund_event", "game", "play_log", "game_refund", "game_refund_ack")


# Use the training event handlers. Identical retries do not add another issue.
ISSUES = b"""BEGIN;
SET LOCAL club.tenant='1';
SET LOCAL club.venue='1';
DO $events$
DECLARE ord club.payment_order%ROWTYPE;
    event_key uuid;
    part uuid := gen_random_uuid();
BEGIN
    FOR ord IN SELECT * FROM club.payment_order WHERE tenant=1 AND venue=1 LOOP
        IF ord.kind='seat' THEN
            PERFORM FROM club.reserve_refund(1,1,ord.id,part,100) WHERE decision='pending';
            IF NOT FOUND THEN RAISE EXCEPTION 'Missing part'; END IF;
            IF club.resolve_refund(1,1,ord.id,part,100,ord.provider,ord.environment,ord.merchant,
                    ord.provider_payment,ord.currency,gen_random_uuid(),'declined')<>'declined'
            THEN RAISE EXCEPTION 'Expected declined'; END IF;
            IF club.resolve_refund(1,1,ord.id,part,100,ord.provider,ord.environment,ord.merchant,
                    ord.provider_payment,ord.currency,gen_random_uuid(),'confirmed')<>'conflict'
            THEN RAISE EXCEPTION 'Expected conflict'; END IF;
        ELSIF ord.customer='player' THEN
            event_key := gen_random_uuid();
            FOR i IN 1..2 LOOP
                PERFORM club.record_payment(1,1,ord.provider,ord.environment,ord.merchant,ord.id,
                    ord.provider_payment,event_key,ord.amount+1,ord.currency,'confirmed');
            END LOOP;
            PERFORM club.record_payment(1,1,ord.provider,ord.environment,ord.merchant,ord.id,
                ord.provider_payment,event_key,ord.amount+2,ord.currency,'confirmed');
        ELSE
            FOR i IN 1..11 LOOP
                PERFORM club.record_payment(1,1,ord.provider,ord.environment,ord.merchant,ord.id,
                    ord.provider_payment,gen_random_uuid(),ord.amount,ord.currency,'declined');
            END LOOP;
        END IF;
    END LOOP;
END $events$;
SELECT count(*) AS stored_issues FROM club.payment_issue;
COMMIT;"""


def journal_scope(folder, clean):
    # Exercise the report directly under the web role, independently of HTTP admission.
    checks = [
        ("finance", 1, 1, "codes"), ("owner", 1, 1, "*"), ("admin", 1, 1, "*"),
        ("finance", 2, 1, "*"), ("finance", 1, 2, "*"),
    ]
    sql = "BEGIN READ ONLY; SET LOCAL ROLE club_runtime;\n"
    for actor, tenant, venue, column in checks:
        sql += f"""SET LOCAL club.tenant='{tenant}'; SET LOCAL club.venue='{venue}'; SET LOCAL club.actor='{actor}';
            SELECT count({column}) AS visible FROM club.finance_journal(1,1,now(),now()+interval '168 hours');
        """
    result = offline(folder, clean, (sql + "COMMIT;").encode())
    require(re.findall(rb'visible = "(\d+)"', result) == [b"3", b"0", b"0", b"0", b"0"],
            "Unexpected journal visibility by role, club or venue")


def late_issue(folder, clean):
    # A pending order on the other day is closed by a normal cancellation.
    offline(folder, clean, b"""INSERT INTO club.payment_order
        (tenant,venue,kind,entry_id,item_id,customer,request_id,revision,amount,provider)
        SELECT tenant,venue,'booking',id,id,customer,gen_random_uuid(),version,price,'local'
        FROM club.entry WHERE tenant=1 AND venue=1 AND customer='guest' AND payment='unpaid';""")

    def cancel(port, key):
        api = Club(port, key)
        booking, = [b for b in api.read("guest")["bookings"] if b["payment"] == "unpaid"]
        api.write("guest", command("cancel", booking))

    run(folder, clean, cancel)
    result = offline(folder, clean, b"""BEGIN;
        SET LOCAL club.tenant='1'; SET LOCAL club.venue='1';
        SELECT club.record_payment(tenant,venue,provider,environment,merchant,id,provider_payment,
            gen_random_uuid(),amount,currency,'confirmed') AS decision
        FROM club.payment_order WHERE tenant=1 AND venue=1 AND closed AND state='pending';
        COMMIT;""")
    require(result.count(b'decision = "late"') == 1, "Expected one late confirmation")
    before = evidence(folder, clean, EXTRA)

    def verify(port, key):
        api = Club(port, key)
        post, login = staff_client(api, credentials(folder.with_suffix(".txt")))
        day = api.read("guest")["days"][4]
        report = post("/report", dict(actor="finance", date=day, discrepanciesOnly=True), login(6))
        row, = report["rows"]
        item, = row["issues"]["entries"]
        require(row["reason"] == "unexpected_charge" and item["reason"] == "late"
                and row["status"] == "cancelled" and row["payment"] == "unpaid" and not row["issues"]["hasEarlier"],
                "Late confirmation missing or changed the cancelled booking")

    run(folder, clean, verify)
    require(before == evidence(folder, clean, EXTRA), "Reading a late confirmation changed evidence")
    print("Finance journal: late confirmation on cancelled booking, role, club and venue scope OK.")


def check_issues(rows):
    by_booking = {row["start"]: row["issues"] for row in rows}
    for clock, expected in (("10:00", ["mismatch", "reused"]), ("11:00", ["conflict"] * 10),
                            ("14:00", ["refund_conflict"])):
        log = by_booking[clock]
        require(set(log) == {"entries", "hasEarlier"} and log["hasEarlier"] == (clock == "11:00"),
                "Incorrect journal bound or extra fields")
        entries = log["entries"]
        require(sorted(item["reason"] for item in entries) == expected, "Wrong event attribution or retry")
        require(all(set(item) == {"recorded", "reason"} and item["recorded"].endswith("+07:00")
                    for item in entries), "Private information or wrong zone in payment journal")
        times = [item["recorded"] for item in entries]
        require(times == sorted(times, reverse=True), "Events out of order")


def prepare_issue_orders(folder, clean, version):
    # A fresh club created here, separate from the 499-row fixture. Issue
    # actual training orders before simulating a dispute on the stopped copy.
    dates = []

    def prepare(port, key):
        api = Club(port, key)
        post, login = staff_client(api, credentials(folder.with_suffix(".txt")))
        calendar = api.read("player")
        dates.extend(calendar["days"][3:5])
        day, other = dates
        for actor, start in (("player", "10:00"), ("guest", "11:00")):
            booking = api.write(actor, command("book", **choice(calendar, day, start, 1)))
            api.write(actor, command("pay", booking, provider="local"))
        api.write("guest", command("book", **choice(calendar, other, "12:00", 1)))
        create = command("create", date=day, start="14:00", court=2, coach=False, terms=dict(
            minimum=1, capacity=2, cutoffMinutes=60, fee=45000, seats=dict(order="fifo", minutes=10, rejoin=True)))
        game = post("/play", dict(actor="admin", run=api.run, command=create), login(2))["changed"]
        join = command("join", id=game, revision=1, fee=45000)
        post("/play", dict(actor="player", run=api.run, command=join))
        initial = post("/report", dict(actor="owner", discrepancySummary=True), login(0))
        require(initial["rows"] == [] and initial["total"] == dict(checkedBookings=3, checkedSeats=1,
                bookingDiscrepancies=0, seatDiscrepancies=0), "Expected four matching records")

    run(folder, clean, prepare, version=version)
    return dates


def shared_reason(folder, clean, version=5):
    dates = prepare_issue_orders(folder, clean, version)
    require(b'stored_issues = "14"' in offline(folder, clean, ISSUES), "Wrong dispute count")
    before = evidence(folder, clean, EXTRA)
    journal_scope(folder, clean)

    def verify(port, key):
        post, login = staff_client(Club(port, key), credentials(folder.with_suffix(".txt")))
        owner = login(0)
        reasons = post("/report", dict(actor="finance", discrepanciesOnly=True), login(6))
        require(reasons["total"] == dict(checkedRows=4, discrepancies=3, byReason={"payment_evidence": 3})
                and Counter((row["reason"], row["seat"]) for row in reasons["rows"]) ==
                {("payment_evidence", False): 2, ("payment_evidence", True): 1}, "Wrong shared reason")
        check_issues(reasons["rows"])
        day, other = dates
        finance = login(7)
        selected = post("/report", dict(actor="finance", date=day, discrepanciesOnly=True), finance)
        require(selected["rows"] == reasons["rows"], "Other financial account saw different issues")
        require(post("/report", dict(actor="finance", date=other, discrepanciesOnly=True), finance)["rows"] == [],
                "Cross-day issue")
        full = post("/report", dict(actor="finance"), finance)
        require(all("issues" not in row for row in full["rows"]) and "refund_conflict" not in full["csv"],
                "Issue journal leaked into full report")
        require({row["date"] for row in reasons["rows"]} == {day}, "Wrong finance date")
        for date, bookings, count, seats in ((None, 3, 2, 1), (day, 2, 2, 1), (other, 1, 0, 0)):
            rows = [dict(reason="payment_evidence", bookings=count, seats=seats)] if count else []
            summary = post("/report", dict(actor="owner", date=date, discrepancySummary=True), owner)
            require(summary == dict(actor="owner", date=date, days=reasons["days"], rows=rows,
                    total=dict(checkedBookings=bookings, checkedSeats=seats, bookingDiscrepancies=count,
                               seatDiscrepancies=seats)), "Shared reason split, duplicated or counted on wrong date")

    run(folder, clean, verify)
    require(before == evidence(folder, clean, EXTRA), "Shared reason read changed evidence")
    print("Finance journal: 14 events, retries, 10 recent, booking and seat attribution, two staff and CSV OK.")
    print("Owner summary: two bookings and one seat grouped once, matching next day, 18 tables unchanged.")


# Cross a page boundary inside a group sharing both a timestamp and an event
# identifier. Only the issue reason distinguishes the twentieth and next rows.
HISTORY = b"""WITH series AS (
    SELECT o.*,n FROM club.payment_order o CROSS JOIN generate_series(1,21) n
    WHERE (o.tenant,o.venue)=(1,1) AND (o.kind='seat' OR o.customer='guest' AND o.state='confirmed')
)
INSERT INTO club.payment_issue(tenant,venue,order_id,event_id,reason,provider_payment,amount,currency,outcome,recorded_at)
SELECT tenant,venue,id,('00000000-0000-0000-0000-'||lpad(least(n,20)::text,12,'0'))::uuid,
       CASE WHEN n=21 THEN 'reused' WHEN kind='seat' THEN 'refund_conflict' ELSE 'mismatch' END,
       provider_payment,amount,currency,'declined','2080-03-01 10:11:12.123456Z'
FROM series;
"""


def issue_page_scope(folder, clean):
    sql = """BEGIN READ ONLY;
    SELECT set_config('probe.slot',starts::text,true),set_config('probe.number',number::text,true)
    FROM club.entry WHERE tenant=1 AND venue=1 AND customer='guest' AND payment='paid';
    SET LOCAL ROLE club_runtime;
    SELECT has_function_privilege(current_user,
        'club.order_issue_page(int,int,text,uuid,uuid,timestamptz,bytea)','EXECUTE') AS direct,
        has_any_column_privilege(current_user,'club.payment_issue','SELECT') AS storage;
    """
    for actor, tenant, venue in (("finance", 1, 1), ("owner", 1, 1), ("admin", 1, 1),
                                 ("finance", 2, 1), ("finance", 1, 2)):
        sql += f"""SET LOCAL club.tenant='{tenant}'; SET LOCAL club.venue='{venue}'; SET LOCAL club.actor='{actor}';
        SELECT count(*) AS history_count FROM club.finance_issue_page(1,1,current_setting('probe.slot')::timestamptz,
            current_setting('probe.number')::bigint,0,NULL,NULL);
        """
    result = offline(folder, clean, (sql + "COMMIT;").encode())
    require(re.findall(rb'history_count = "(\d+)"', result) == [b"1", b"0", b"0", b"0", b"0"]
            and b'direct = "f"' in result and b'storage = "f"' in result, "History scope or privileges changed")
    print("Issue access: private helper and columns denied, finance only, other club and venue isolated.")


def issue_pages(folder, clean):
    issue_page_scope(folder, clean)
    codes = credentials(folder.with_suffix(".txt"))
    queries = {}
    sealed = {}

    def first(port, key):
        post, login = staff_client(Club(port, key), codes)
        finance = login(6)
        for row in post("/report", dict(actor="finance", discrepanciesOnly=True), finance)["rows"]:
            query = dict(actor="finance", date=row["date"], start=row["start"], discrepanciesOnly=True,
                         issueNumber=row["number"])
            result = post("/report", query, finance)
            require(set(result) == {"actor", "date", "start", "number", "before", "entries", "next"}
                    and result["number"] == row["number"] and result["date"] == row["date"]
                    and result["start"] == row["start"] and result["actor"] == "finance"
                    and result["before"] is None and result["next"] is None
                    and result["entries"][:10] == row["issues"]["entries"], "Unexpected initial issue page")
            require(len(result["entries"]) == {"10:00": 2, "11:00": 11, "12:00": 1, "14:00": 1}[row["start"]], "Missing event")
            queries[row["start"]] = query
        require(len(queries) == 4, "Missing journal fixture")
        booking = queries["11:00"]
        sealed.update(check_decisions(post, login, queries, finance))
        for denied in (None, login(0), login(2), (finance[0], login(7)[1])):
            post("/report", booking, denied, 403)
        post("/report", dict(booking, actor="owner", discrepanciesOnly=False), login(0), 403)
        for change in (dict(after=""), dict(tenant=2), dict(venue=2), dict(discrepanciesOnly=False),
                       dict(date=None), dict(start=None), dict(issueNumber="OP-0001-0"), dict(issueNumber="MG-1"),
                       dict(issueNumber=None, issueBefore="a"), dict(issueBefore=""), dict(issueBefore="z"*84)):
            post("/report", dict(booking, **change), finance, 400)
        for wrong in (dict(start="10:00"), dict(issueNumber="MG-9999"), dict(issueNumber="OP-9999-1")):
            require(post("/report", dict(booking, **wrong), finance, 409) == {"error": "changed"}, "Leaked issues")

    before = evidence(folder, clean, EXTRA)
    run(folder, clean, first)
    require(before == evidence(folder, clean, EXTRA), "First issue page changed evidence")
    decision_scope(folder, clean)
    offline(folder, clean, HISTORY)
    markers = {}

    def read_more(port, key):
        post, login = staff_client(Club(port, key), codes)
        finance, peer = login(6), login(7)
        owner = login(0)
        options = post("/staff/dispute", dict(actor="owner", action="options"), owner)
        require(options["revision"] == 2 and not options["finance"], "Permission changed on restart")
        check_summary(post, owner, queries["11:00"]["date"], unreviewed=1, reopened=2, closed=0)
        for previous in sealed.values():
            inspect = dict(previous, action="inspect", run=options["run"], revision=2, actor="owner")
            del inspect["decision"], inspect["stamp"]
            updated = post("/staff/dispute", inspect, owner)
            require(not updated["closed"] and updated["stamp"] != previous["stamp"], "New evidence stayed closed")
            post("/staff/dispute", dict(inspect, action="close", decision="reconciled", stamp=previous["stamp"]),
                 owner, 409)
            closed = post("/staff/dispute", dict(inspect, action="close", decision="corrected",
                                                  stamp=updated["stamp"]), owner)
            require(closed["resolution"]["sequence"] == 2, "Earlier decision overwritten")
            log = post("/staff/dispute", dict(inspect, action="history"), owner)
            require([e["sequence"] for e in log["entries"]] == [2, 1] and not log["hasEarlier"],
                    "Lost an earlier decision")
            earlier = post("/staff/dispute", dict(inspect, action="history", before=2), owner)
            require(earlier["entries"] == log["entries"][1:], "Decision history cursor")
        check_summary(post, owner, queries["11:00"]["date"], unreviewed=1, reopened=0, closed=2)
        print("Owner decisions: new evidence reopened two distinct records, history retained.", flush=True)
        for hour in ("11:00", "14:00"):
            query = queries[hour]
            head = post("/report", query, finance)
            marker = head["next"]
            require(re.fullmatch("20800301101112123456[0-9a-f]{64}", marker) and len(head["entries"]) == 20,
                    "Unexpected journal boundary")
            rest = post("/report", dict(query, issueBefore=marker), peer)
            require(rest["before"] == marker and len(rest["entries"]) == (10 if hour == "11:00" else 2),
                    "Unexpected second batch")
            entries = head["entries"] + rest["entries"]
            if hour == "11:00":
                require(rest["next"] and rest["next"] != marker, "Missing continuation")
                tail = post("/report", dict(query, issueBefore=rest["next"]), finance)
                require(len(tail["entries"]) == 2 and tail["next"] is None, "Missing final two")
                entries.extend(tail["entries"])
                require([item["reason"] for item in entries[21:]] == ["conflict"] * 11, "Original history changed")
            else:
                require(rest["next"] is None and entries[-1]["reason"] == "refund_conflict", "Wrong seat tail")
            require(all(set(r) == {"recorded", "reason"} for r in entries), "Private journal fields")
            require(all(r["recorded"] == "2080-03-01T17:11:12+07:00" for r in entries[:21]) and
                    [r["reason"] for r in entries[:21]] ==
                    (["mismatch" if hour == "11:00" else "refund_conflict"] * 20 + ["reused"]), "Order of ties")
            markers[hour] = marker, rest
        for hour, other in (("11:00", "14:00"), ("14:00", "11:00")):
            for marker in (markers[other][0], markers[hour][0][:20] + "0"*64):
                require(post("/report", dict(queries[hour], issueBefore=marker), finance, 409)
                        == {"error": "changed"}, "Foreign boundary")

    before = evidence(folder, clean, EXTRA)
    run(folder, clean, read_more)
    require(before == evidence(folder, clean, EXTRA), "Journal read changed evidence")
    offline(folder, clean, HISTORY.replace(b"1,21", b"1,1").replace(b"00000000-", b"10000000-").replace(b"2080-", b"2081-"))

    def resume(port, key):
        post, login = staff_client(Club(port, key), codes)
        finance = login(6)
        for hour, (marker, rest) in markers.items():
            body = dict(queries[hour], issueBefore=marker)
            require(post("/report", body, finance) == rest, "Newer event shifted continuation")
            require(post("/report", queries[hour], finance)["entries"][0]["recorded"].startswith("2081-"), "No refresh")
        post("/staff", dict(action="access", person=7, role="finance", revision=1, enabled=False), login(0))
        post("/report", body, finance, 403)
        search = dict(actor="finance", discrepanciesOnly=True, reasonFilter="all", after="")
        post("/report", search, finance, 403)
        visible = post("/report", search, login(7))["rows"]
        require(any(r.get("issues", {}).get("hasEarlier") for r in visible), "Search lost journal after revocation")
        require(post("/report", body, login(7)) == rest, "Revocation affected peer")

    run(folder, clean, resume)

    # Mimic a saved preview-only installation in this disposable fixture.
    offline(folder, clean, b"""DROP FUNCTION club.finance_issue_page(int,int,timestamptz,bigint,bigint,timestamptz,bytea);
    DROP FUNCTION club.order_issue_page(int,int,text,uuid,uuid,timestamptz,bytea);""")
    verify_issue_copy(folder, clean, 5, codes, newer=True)
    print("Issue pages: booking and seat, 11th event, tied boundaries, restart, new event and D2 revocation OK.")


def decision_scope(folder, clean):
    # The web role can only append through the current authorization and
    # checked evidence. A bare role or a neighboring context must see no log.
    sql = """BEGIN;
        SELECT count(*) AS seals FROM club.dispute_decision;
        SELECT count(*) AS settings FROM club.dispute_policy;
        SELECT set_config('probe.ref', entry_ref::text,true),set_config('probe.slot', slot::text,true)
        FROM club.dispute_decision WHERE tenant=1 AND venue=1 AND seat=0;
        SET LOCAL ROLE club_runtime;
        SELECT bool_and(NOT has_any_column_privilege(current_user,t,'SELECT,UPDATE')
            AND NOT has_table_privilege(current_user,t,'DELETE,TRUNCATE')) AS immutable
        FROM (VALUES ('club.dispute_policy'),('club.dispute_decision')) tab(t);
        SELECT has_function_privilege(current_user,
            'club.dispute_evidence(int,int,text,uuid,uuid)','EXECUTE') AS raw_evidence;
        SELECT has_function_privilege(current_user,'club.last_dispute(int,int,bigint,bigint)','EXECUTE') AS raw_stamp;
    """
    for actor, tenant, venue in (("owner",1,1), ("finance",1,1), ("admin",1,1), ("owner",1,2), ("owner",2,1)):
        sql += f"""SET LOCAL club.tenant='{tenant}'; SET LOCAL club.venue='{venue}'; SET LOCAL club.actor='{actor}';
        SELECT (SELECT count(*) FROM club.dispute_rights(1,1)) +
               (SELECT count(*) FROM club.dispute_snapshot(1,1,current_setting('probe.slot')::timestamptz,
                   current_setting('probe.ref')::bigint,0)) +
               (SELECT count(*) FROM club.dispute_log(1,1,current_setting('probe.ref')::bigint,0,3)) +
               (SELECT count(*) FROM club.owner_dispute_page(1,1,2,
                    date_trunc('day',current_setting('probe.slot')::timestamptz,'Asia/Novosibirsk'),
                    date_trunc('day',current_setting('probe.slot')::timestamptz,'Asia/Novosibirsk')+interval '24 hours',
                    date_trunc('day',current_setting('probe.slot')::timestamptz,'Asia/Novosibirsk'),0,0,'closed')) +
               (SELECT count(records) FROM club.owner_decision_review(1,1,
                    date_trunc('day',current_setting('probe.slot')::timestamptz,'Asia/Novosibirsk'),
                    date_trunc('day',current_setting('probe.slot')::timestamptz,'Asia/Novosibirsk')+interval '24 hours'))
               AS disclosed;
        """
    result = offline(folder, clean, (sql + "ROLLBACK;").encode())
    require(b'seals = "2"' in result and b'settings = "2"' in result and b'immutable = "t"' in result
            and b'raw_evidence = "f"' in result and b'raw_stamp = "f"' in result
            and result.count(b'disclosed = "0"') == 5,
            "Decision records or private data exposed")


def owner_cases(post, owner, date, days, subset):
    path = "/staff/dispute"
    access = post(path, dict(actor="owner", action="options"), owner)
    query = dict(actor="owner", action="cases", run=access["run"], revision=access["revision"],
                 date=date, filter=subset, after="")
    rows = []
    seen = set()
    while True:
        result = post(path, query, owner)
        part = result["rows"]
        for row in part:
            require(set(row) == {"number", "date", "start", "reason", "status"} and row["number"] not in seen
                    and row["date"] in days and row["status"] in (("new", "reopened") if subset == "waiting" else (subset,)),
                    "Private, repeated or out-of-period owner case")
            seen.add(row["number"])
        last = part[-1]["date"] + "T" + part[-1]["start"] + "/" + part[-1]["number"] if part else None
        more = result["page"]["more"]
        require(type(more) is bool and len(part) <= 10 and (not more or len(part) == 10)
                and result == dict(run=query["run"], revision=query["revision"], filter=subset, days=days, rows=part,
                                   page=dict(after=query["after"], last=last, more=more)), "Bad owner list boundary")
        rows.extend(part)
        if not more:
            return rows
        query["after"] = last


def check_summary(post, owner, date, *, unreviewed, reopened, closed):
    query = dict(actor="owner", date=date, discrepancySummary=True, completeSummary=True, includeCash=True)
    original = post("/report", query, owner)
    combined = post("/report", dict(query, includeDecisions=True), owner)
    counts = dict(records=unreviewed + reopened + closed, unreviewed=unreviewed, reopened=reopened, closed=closed)
    require(combined == dict(original, decisions=counts), "Unexpected decision counts or changed owner totals")
    days = [date] if date else original["days"]
    waiting = owner_cases(post, owner, date, days, "waiting")
    require(len(waiting) == unreviewed + reopened, "Wrong number waiting")
    for subset, count in (("new", unreviewed), ("reopened", reopened), ("closed", closed)):
        rows = owner_cases(post, owner, date, days, subset)
        require(len(rows) == count and (subset == "closed" or rows == [r for r in waiting if r["status"] == subset]),
                "Case status differs from owner summary")
    return {r["number"] for r in waiting + rows}


def check_decisions(post, login, queries, finance):
    path = "/staff/dispute"
    owner, peer = login(0), login(7)
    options = dict(actor="owner", action="options")
    initial = post(path, options, owner)
    require(initial == dict(run=initial["run"], revision=0, finance=False, permitted=True), "Unsafe default")
    disabled = post(path, dict(options, actor="finance"), finance)
    require(disabled == dict(initial, permitted=False), "Finance may close by default")
    post(path, dict(options, actor="admin"), login(2), 403)
    post(path, options, finance, 403)
    post(path, options, None, 403)
    post(path, dict(options, tenant=2), owner, 400)
    save = dict(actor="owner", action="save", run=initial["run"], revision=0, finance=True)
    post(path, dict(save, actor="finance"), finance, 403)

    def target(hour, actor, rev):
        row = queries[hour]
        return dict(actor=actor, action="inspect", run=initial["run"], revision=rev,
                    number=row["issueNumber"], date=row["date"], start=hour)

    post(path, target("14:00", "finance", 0), finance, 403)
    booking = target("11:00", "owner", 0)
    numbers = check_summary(post, owner, booking["date"], unreviewed=3, reopened=0, closed=0)
    require(numbers == {r["issueNumber"] for r in queries.values() if r["date"] == booking["date"]},
            "Owner list changed public references")
    cases = dict(actor="owner", action="cases", date=booking["date"], run=initial["run"], revision=0,
                 after="", filter="waiting")
    for user in (None, finance, login(2)):
        post(path, cases, user, 403)
    for bad in (dict(venue=2), dict(tenant=2), dict(after="bad"), dict(date="1999-12-01"), dict(filter="all"),
                dict(after="1999-12-01T10:00/MG-0001"), dict(start=booking["start"]), dict(number=booking["number"])):
        post(path, dict(cases, **bad), owner, 400)
    review = post(path, booking, owner)
    scope = post(path, dict(options, track=True), owner)["disputePartition"]
    require(scope and post(path, dict(options, actor="finance", track=True), finance)["disputePartition"] is None,
            "Dispute recovery partition before permission")
    pending = post(path, dict(booking, track=True), owner)["tracking"]
    require(pending["disputePartition"] == scope and pending["sequence"] == 1
            and len({pending[item] for item in ("duplicate", "reconciled", "corrected")}) == 3,
            "Different decisions share a reference")
    lookup = dict(actor="owner", action="lookup", run=initial["run"], revision=0,
                  number=booking["number"], sequence=1, proof=pending["reconciled"])
    def receipt(user, saved, **changes):
        body = dict(lookup, **changes)
        response = post(path, body, user)
        require(response == dict(run=body["run"], revision=body["revision"], number=body["number"],
                                 sequence=body["sequence"], proof=body["proof"], saved=saved,
                                 disputePartition=post(path, dict(options, track=True), user)["disputePartition"]),
                "Unexpected decision lookup result or private details")
    receipt(owner, False)
    post(path, dict(lookup, number="MG-1"), owner, 400)
    post(path, dict(lookup, decision="corrected"), owner, 400)
    post(path, dict(lookup, actor="finance"), finance, 403)
    require(not review["closed"] and review["reason"] == "payment_evidence" and
            re.fullmatch("[0-9a-f]{64}", review["stamp"]), "Expected open booking")
    close = dict(booking, action="close", stamp=review["stamp"], decision="reconciled")
    post(path, dict(close, decision="other"), owner, 400)
    post(path, dict(close, stamp="0"*64), owner, 409)
    post(path, dict(close, sequence=1, proof=pending["duplicate"]), owner, 409)
    first = post(path, dict(close, sequence=1, proof=pending["reconciled"]), owner)
    receipt(owner, True)
    receipt(owner, False, proof=pending["corrected"])
    receipt(owner, False, sequence=2)
    receipt(login(1), False)
    require(first["closed"] and first["resolution"]["own"] and first == post(path, close, owner),
            "Lost response duplicated decision")
    check_summary(post, owner, booking["date"], unreviewed=2, reopened=0, closed=1)
    post(path, dict(close, decision="duplicate"), owner, 409)
    require(post(path, save, owner) == dict(initial, revision=1, finance=True), "Enable finance failed")
    post(path, lookup, owner, 409)
    receipt(owner, True, revision=1)
    post(path, cases, owner, 409)
    post(path, dict(cases, actor="finance", revision=1), finance, 403)
    post(path, save, owner, 409)
    post(path, target("14:00", "finance", 0), finance, 409)
    entry = target("14:00", "finance", 1)
    seat = post(path, entry, finance)
    require(not seat["closed"] and seat["stamp"] != review["stamp"], "Seat confused with booking")
    commit = dict(entry, action="close", stamp=seat["stamp"], decision="duplicate")
    candidates = [post(path, dict(entry, track=True), user)["tracking"] for user in (peer, finance)]
    require(candidates[0]["duplicate"] != candidates[1]["duplicate"], "Finance assignment shared a reference")
    post(path, dict(commit, stamp=review["stamp"]), finance, 409)
    with ThreadPoolExecutor(max_workers=2) as pool:
        outcomes = list(pool.map(lambda user: post(path, commit, user, (200, 409)), (peer, finance)))
    require(sum(bool(x.get("closed")) for x in outcomes) == 1 and {"error": "stale"} in outcomes,
            "Concurrent close did not select exactly one reviewer")
    for who, user in enumerate((peer, finance)):
        find = dict(lookup, actor="finance", revision=1, number=entry["number"], proof=candidates[who]["duplicate"])
        require(post(path, find, user)["saved"] == bool(outcomes[who].get("closed"))
                and not post(path, dict(find, proof=candidates[1-who]["duplicate"]), user)["saved"],
                "A peer claimed another finance decision")
    require(post(path, dict(save, finance=False, revision=1), owner) == dict(initial, revision=2),
            "Finance revocation failed")
    for identity in (peer, finance):
        post(path, dict(find, revision=2), identity, 403)
        post(path, commit, identity, 403)
        post(path, dict(entry, action="history", revision=2), identity, 403)
    current = post(path, target("14:00", "owner", 2), owner)
    event = current["resolution"]
    require(event["actor"] == "finance" and not event["own"] and event["sequence"] == 1 and
            set(event) == {"sequence", "slot", "reason", "flagged", "decision", "rule", "actor", "own", "recorded"},
            "Wrong author or private evidence")
    check_summary(post, owner, booking["date"], unreviewed=1, reopened=0, closed=2)
    return {"11:00": close, "14:00": commit}


def decision_pages(folder, clean, codes, issues):
    """Read past ten actual decisions after more evidence arrives on the same booking."""
    path = "/staff/dispute"
    booking, = [r for r in issues["rows"] if r["start"] == "11:00"]
    seat, = [r for r in issues["rows"] if r["start"] == "14:00"]
    checkpoint = []
    original = {}

    def next_issue(port, key):
        post, login = staff_client(Club(port, key), codes)
        owner = login(0)
        access = post(path, dict(actor="owner", action="options"), owner)
        require(not access["finance"] and access["revision"] == 2, "Changed policy while paging decisions")

        def request(row, action, **fields):
            return post(path, dict(actor="owner", run=access["run"], revision=2, action=action,
                                   date=row["date"], start=row["start"], number=row["number"], **fields), owner)

        opened = request(booking, "inspect")
        require(not opened["closed"], "A new conflict must reopen the booking")
        if sequence == 2:
            tracking = request(booking, "inspect", track=True)["tracking"]
            original.update(actor="owner", action="lookup", number=booking["number"], revision=2,
                            sequence=tracking["sequence"], proof=tracking["corrected"], run=access["run"])
        if sequence == 12:
            check_summary(post, owner, None, unreviewed=1, reopened=1, closed=1)
        written = request(booking, "close", stamp=opened["stamp"], decision="corrected")
        require(written["resolution"]["sequence"] == sequence, "Skipped or overwritten decision")
        if sequence < 10:
            return
        head = request(booking, "history")
        require([entry["sequence"] for entry in head["entries"]] == list(range(sequence, sequence - 10, -1))
                and head["hasEarlier"] == (sequence > 10), "Wrong decision boundary at ten")
        require(written["resolution"] == head["entries"][0] and request(booking, "inspect") == written
                and request(booking, "close", stamp=opened["stamp"], decision="corrected") == written,
                "The card or repeated close no longer shows the newest decision")
        if sequence == 11:
            checkpoint.extend(head["entries"])
        if sequence == 12:
            check_summary(post, owner, None, unreviewed=1, reopened=0, closed=2)
            post(path, original, owner, 409)
            require(original["sequence"] == 2 and post(path, dict(original, run=access["run"]), owner)["saved"],
                    "Lost original decision behind the first ten rows")
            print("Decision lookup: original position 2 recovered after restart behind ten later closes.", flush=True)
            tail = request(booking, "history", before=checkpoint[-1]["sequence"])
            require(not tail["hasEarlier"] and [entry["sequence"] for entry in checkpoint + tail["entries"]]
                    == list(range(11, 0, -1)) and tail["entries"][0]["decision"] == "reconciled",
                    "Later evidence shifted the earlier decision page")
            latest = request(booking, "history", before=head["entries"][-1]["sequence"])
            require([entry["sequence"] for entry in latest["entries"]] == [2, 1] and not latest["hasEarlier"],
                    "Wrong tail after refresh")
            require(request(seat, "inspect")["closed"] and len(request(seat, "history")["entries"]) == 1,
                    "Unrelated seat affected by booking decisions")

    # Use the normal synthetic payment function on the updated temporary fixture.
    # No decision rows are inserted directly. One authorized close per new event.
    for sequence in range(2, 13):
        offline(folder, clean, b"""BEGIN;
            SET LOCAL club.tenant='1'; SET LOCAL club.venue='1';
            SELECT club.record_payment(tenant,venue,provider,environment,merchant,id,provider_payment,
                       gen_random_uuid(),amount,currency,'declined')
            FROM club.payment_order WHERE tenant=1 AND venue=1 AND customer='guest' AND state='confirmed';
            COMMIT;""")
        run(folder, clean, next_issue)
    print("Decision history: 10, 11 and 12 real closes, latest card, replay, stable continuation and seat OK.", flush=True)


def check_audit_files(folder, before, phase):
    """Keep comparing every byte. Only fixed labels and counts may enter CI output."""
    after = snapshot(folder)
    copies = sum(1 for _ in folder.parent.glob(".migo-disputes-*"))
    if after == before and not copies:
        return

    def area(path):
        if path == Path("postgres.log"):
            return "server-log"
        if path.parts[0] != "data":
            return "installation"
        if len(path.parts) > 1 and path.parts[1] in ("base", "global", "pg_stat", "pg_wal"):
            return path.parts[1]
        return "cluster"

    changes = Counter()
    for path in before.keys() | after.keys():
        if path not in before:
            change = "added"
        elif path not in after:
            change = "removed"
        elif before[path] != after[path]:
            change = "modified"
        else:
            continue
        changes[f"{area(path)}-{change}"] += 1
    details = ", ".join(f"{key}={count}" for key, count in sorted(changes.items())) or "unchanged"
    raise AssertionError(f"Decision audit {phase}: source={details}, remaining copies={copies}")


def decision_audit_command(folder, clean, expected=None, *, phase="report"):
    """The maintenance report must not leak diagnostics or alter any file."""
    import subprocess
    import sys
    from contextlib import nullcontext
    from club_state import installation
    from inspect_disputes import report

    # Windows denies reads of the locked byte, even through our own second handle.
    # Compare the entire directory, including launcher.lock, outside the lock.
    before = snapshot(folder)
    with installation(folder, None, ROOT) if phase == "locked" else nullcontext():
        result = subprocess.run([sys.executable, "-X", "utf8", ROOT / "scripts/inspect_disputes.py",
                                 "--state-dir", folder], env=clean, capture_output=True, timeout=60)
    check_audit_files(folder, before, phase)
    if expected is None:
        require(result.returncode == 1 and not result.stdout
                and result.stderr.decode().startswith("Сверка не завершена."), "Expected refusal without totals")
    else:
        status = 3 if expected.unresolved or expected.invalid_policies else 0
        require(result.returncode == status and not result.stderr
                and result.stdout.decode().splitlines() == report(expected).splitlines(),
                "Wrong decision audit status, totals or output")


def check_decision_audit(folder, clean, version):
    """Use only the last scratch fixture after the real D2 decisions and upgrades."""
    from inspect_disputes import Totals, inspect_disputes

    n = 12 if version == 3 else 1
    decision_audit_command(folder, clean, phase="locked")
    decision_audit_command(folder, clean, Totals(2, 0, 1, 1, n + 1, n, 1, 0, 0, 0, 0))

    if version == 3:
        # Keep the finance rule and the author intact, but move the decision
        # before the owner granted permission. Both staff were already signed in.
        offline(folder, clean, b"""BEGIN;
            UPDATE club.dispute_decision d SET recorded_at=p.changed_at-interval '1 microsecond'
            FROM club.dispute_policy p WHERE d.tenant=1 AND d.venue=1 AND d.seat>0
                AND p.tenant=d.tenant AND p.revision=d.rule AND p.finance;
            COMMIT;""")
        require(inspect_disputes(folder) == Totals(2, 0, 1, 1, 13, 12, 0, 0, 0, 0, 1),
                "A later finance grant covered an earlier decision")
        offline(folder, clean, b"""BEGIN;
            UPDATE club.dispute_decision SET sequence=13 WHERE tenant=1 AND venue=1 AND seat=0 AND sequence=12;
            UPDATE club.dispute_decision SET rule=0 WHERE tenant=1 AND venue=1 AND seat>0;
            COMMIT;""")
        decision_audit_command(folder, clean, Totals(2, 0, 1, 1, 13, 0, 0, 12, 0, 0, 1))
    else:
        offline(folder, clean, b"UPDATE club.dispute_decision SET seat=2 WHERE tenant=1 AND venue=1 AND seat=1;")
        require(inspect_disputes(folder) == Totals(2, 0, 1, 1, 2, 1, 0, 0, 1, 0, 0),
                "The game's capacity was mistaken for a historical seat")
        # The same public booking number exists only in both neighboring scopes.
        # Neither the second venue nor the second club can supply the missing target.
        result = offline(folder, clean, b"""BEGIN;
            INSERT INTO club.entry(tenant,venue,id,number,customer,court,coach,starts,ends,price,status,payment,version)
            OVERRIDING SYSTEM VALUE
            SELECT a.tenant,a.venue,gen_random_uuid(),99999,'guest',1,false,d.slot,d.slot+interval '1 hour',
                   100,'cancelled','unpaid',1
            FROM club.access a CROSS JOIN club.dispute_decision d
            WHERE (a.tenant,a.venue) IN ((1,2),(2,1)) AND a.actor='guest'
              AND d.tenant=1 AND d.venue=1 AND d.seat=0;
            UPDATE club.dispute_decision SET entry_ref=99999 WHERE tenant=1 AND venue=1 AND seat=0;
            UPDATE club.dispute_decision SET seat=1,staff_id=0 WHERE tenant=1 AND venue=1 AND seat=2;
            UPDATE club.dispute_policy SET revision=3 WHERE tenant=1 AND revision=2;
            SELECT count(*) AS neighbors FROM club.entry WHERE number=99999 AND (tenant,venue) IN ((1,2),(2,1));
            COMMIT;""")
        require(b'neighbors = "2"' in result, "Expected two neighboring bookings")
        decision_audit_command(folder, clean, Totals(2, 1, 1, 1, 2, 0, 0, 0, 1, 1, 0))
    print(f"Decision audit {version}: {n+1} decisions, revoked grant, missing and busy refused, "
          "inconsistent history detected, source unchanged.", flush=True)


def previous_dispute_evidence():
    """Reconstruct only the recognized prior order digest in a disposable fixture."""
    from hashlib import sha256
    from upgrade_local_club import PRIOR_DISPUTE_EVIDENCE, SQL, report_definition

    definitions = (SQL / "dispute-decisions.sql").read_text(encoding="utf-8")
    signature, body, end = report_definition(definitions, "dispute_evidence", paged=True).split("$$")
    previous = body.split("    WITH charge(digest) AS (")[1].split("    ), transfer AS MATERIALIZED (")[0]
    require(sha256(previous.encode()).hexdigest() == PRIOR_DISPUTE_EVIDENCE, "Unexpected prior evidence")
    return ("CREATE OR REPLACE FUNCTION club.dispute_evidence(" + signature + "$$" + previous + "$$" + end).encode()


def check_move_scope(folder, clean):
    # The payment role can only ask for the last move revision. Reuse the
    # same real booking key under the other synthetic site and club.
    result = offline(folder, clean, b"""BEGIN READ ONLY;
        SELECT set_config('probe.booking',entry_id::text,true) FROM club.receipt
        WHERE tenant=1 AND venue=1 AND action='move' LIMIT 1;
        SELECT NOT has_function_privilege('club_runtime','club.dispute_move_version(int,int,uuid)','EXECUTE')
            AND NOT has_any_column_privilege('club_payments','club.receipt','SELECT') AS isolated;
        SET LOCAL ROLE club_payments;
        SET LOCAL club.tenant='1'; SET LOCAL club.venue='1'; SET LOCAL club.actor='owner';
        SELECT club.dispute_move_version(1,1,current_setting('probe.booking')::uuid) AS latest;
        SET LOCAL club.actor='admin';
        SELECT club.dispute_move_version(1,1,current_setting('probe.booking')::uuid) IS NULL AS hidden;
        SET LOCAL club.actor='finance'; SET LOCAL club.venue='2';
        SELECT club.dispute_move_version(1,1,current_setting('probe.booking')::uuid) IS NULL
           AND club.dispute_move_version(1,2,current_setting('probe.booking')::uuid) IS NULL AS hidden;
        SET LOCAL club.tenant='2'; SET LOCAL club.venue='1';
        SELECT club.dispute_move_version(1,1,current_setting('probe.booking')::uuid) IS NULL
           AND club.dispute_move_version(2,1,current_setting('probe.booking')::uuid) IS NULL AS hidden;
        ROLLBACK;""")
    require(b'isolated = "t"' in result and b'latest = "3"' in result and result.count(b'hidden = "t"') == 3,
            "Unscoped booking movement or expanded receipt access")


def dispute_moves(clean, version):
    """A same-price, same-hour court change must invalidate the previous review."""
    from check_owner_summary_copy import refuse
    from club_state import reopen
    from inspect_disputes import Totals, inspect_disputes
    from upgrade_local_club import DisputeMovesRefused

    path = "/staff/dispute"
    with TemporaryDirectory(prefix="migo-dispute-moves-") as temp:
        source, target = (Path(temp).resolve() / name for name in ("previous", "updated"))
        day, _ = prepare_issue_orders(source, clean, version)
        codes = credentials(source.with_suffix(".txt"))
        require(b'stored_issues = "14"' in offline(source, clean, ISSUES), "Wrong dispute fixture")
        offline(source, clean, b"BEGIN;\n" + previous_dispute_evidence() + b"""
            DROP FUNCTION club.dispute_move_version(int,int,uuid);
            COMMIT;""")
        saved = {}

        def move(api, court):
            calendar = api.read("player")
            row, = [b for b in calendar["bookings"] if b["number"] == saved["10:00"]["number"]]
            command_body = command("move", row, **choice(calendar, day, "10:00", court))
            changed = api.write("player", command_body)
            require(changed == api.write("player", command_body) and changed["price"] == row["price"]
                    and changed["court"] == court and changed["payment"] == "paid"
                    and changed["version"] == row["version"] + 1, "Transfer replay or payment changed")

        def previous(port, key):
            api = Club(port, key)
            post, login = staff_client(api, codes)
            owner = login(0)
            options = post(path, dict(actor="owner", action="options"), owner)
            for entry in owner_cases(post, owner, day, [day], "new"):
                query = dict(actor="owner", action="inspect", date=day, start=entry["start"],
                             number=entry["number"], run=options["run"], revision=0)
                facts = post(path, query, owner)
                saved[entry["start"]] = post(path, dict(query, action="close", stamp=facts["stamp"],
                                                       decision="reconciled"), owner)
            require(set(saved) == {"10:00", "11:00", "14:00"}, "Expected two bookings and one seat")
            move(api, 2)
            old = post(path, dict(actor="owner", action="inspect", date=day, start="10:00",
                       number=saved["10:00"]["number"], run=options["run"], revision=0), owner)
            require(old["closed"] and old["stamp"] == saved["10:00"]["stamp"], "Missing prior stale decision")
            check_summary(post, owner, day, unreviewed=0, reopened=0, closed=3)

        run(source, clean, previous)
        flags = dict(dispute_moves_format=version)
        offline(source, clean, b"REVOKE SELECT(version) ON club.receipt FROM club_reports;")
        refuse(source, flags, failure=DisputeMovesRefused)
        offline(source, clean, b"GRANT SELECT(version) ON club.receipt TO club_reports;")
        tables = EXTRA + ("cash_event", "dispute_policy", "dispute_decision")
        before, frozen = evidence(source, clean, tables), snapshot(source)
        require(upgrade(source, target, **flags) == version and reopen(target) == reopen(source),
                "Changed installation identity or format")
        require(snapshot(source) == frozen and evidence(target, clean, tables) == before,
                "Decision transfer upgrade changed the source or ledger")
        refuse(target, flags, failure=DisputeMovesRefused)
        check_move_scope(target, clean)

        def updated(port, key):
            api = Club(port, key)
            post, login = staff_client(api, codes)
            owner = login(0)
            options = post(path, dict(actor="owner", action="options"), owner)
            base = dict(actor="owner", action="inspect", date=day, run=options["run"], revision=0)
            for hour in ("11:00", "14:00"):
                prior = saved[hour]
                other = post(path, dict(base, start=hour, number=prior["number"]), owner)
                require(other == dict(prior, run=options["run"]), "Unmoved booking or seat reopened")
            booking = dict(base, start="10:00", number=saved["10:00"]["number"])
            stamps = [saved["10:00"]["stamp"]]
            for sequence in (2, 3):
                if sequence == 3:
                    move(api, 1)
                check_summary(post, owner, day, unreviewed=0, reopened=1, closed=2)
                pending, = owner_cases(post, owner, day, [day], "reopened")
                require(pending["number"] == booking["number"], "Wrong booking reopened")
                facts = post(path, booking, owner)
                require(not facts["closed"] and facts["resolution"] is None and facts["stamp"] not in stamps,
                        "A transfer reused an earlier booking decision")
                for stale in stamps:
                    denied = post(path, dict(booking, action="close", stamp=stale, decision="reconciled"), owner, 409)
                    require(denied == {"error": "changed"}, "Outdated review was accepted")
                close = dict(booking, action="close", stamp=facts["stamp"], decision="reconciled")
                done = post(path, close, owner)
                require(done["resolution"]["sequence"] == sequence and done == post(path, close, owner),
                        "Wrong sequence or duplicate decision")
                stamps.append(facts["stamp"])
            check_summary(post, owner, None, unreviewed=0, reopened=0, closed=3)
            journal = post(path, dict(booking, action="history"), owner)
            require([r["sequence"] for r in journal["entries"]] == [3, 2, 1] and not journal["hasEarlier"],
                    "Decision history was overwritten or duplicated")

        run(target, clean, updated)
        after = evidence(target, clean, tables)
        require(all(after[k] == v for k, v in before.items() if k not in ("entry", "receipt", "dispute_decision")),
                "Moves changed orders, financial events or unrelated data")
        require(inspect_disputes(target) == Totals(0, 0, 2, 1, 5, 5, 0, 0, 0, 0, 0), "Broken decision audit")
        print(f"Dispute moves {version}: prior stale closure reproduced, same-hour move and return, "
              f"old stamps refused, 5 decisions, seat and peer unchanged, {len(before)} tables and three scopes OK.",
              flush=True)


def dispute_copy(clean, version):
    """Simulate the previous schema only in a fixture created inside this call."""
    from check_owner_summary_copy import refuse
    from club_state import reopen
    from inspect_disputes import Totals, inspect_disputes
    from upgrade_local_club import DisputeCopyRefused, OwnerDecisionsCopyRefused

    with TemporaryDirectory(prefix="migo-dispute-upgrade-") as temp:
        source = Path(temp).resolve() / "previous"
        target = source.parent / "updated"
        prepare_issue_orders(source, clean, version)
        require(b'stored_issues = "14"' in offline(source, clean, ISSUES), "Wrong dispute fixture")
        codes = credentials(source.with_suffix(".txt"))
        # No existing installation is accepted by this helper. The two empty tables
        # and their functions are the entire difference from the preceding schema.
        offline(source, clean, b"""BEGIN;
            DO $empty$ BEGIN
                IF EXISTS (SELECT FROM club.dispute_decision) OR EXISTS (SELECT FROM club.dispute_policy)
                THEN RAISE EXCEPTION 'Non-empty fixture'; END IF;
            END $empty$;
            DROP FUNCTION club.owner_dispute_page(int,int,int,timestamptz,timestamptz,timestamptz,bigint,bigint,text);
            DROP FUNCTION club.owner_decision_review(int,int,timestamptz,timestamptz);
            DROP FUNCTION club.last_dispute(int,int,bigint,bigint);
            DROP TABLE club.dispute_decision,club.dispute_policy;
            DROP FUNCTION club.dispute_log(int,int,bigint,bigint,bigint);
            DROP FUNCTION club.dispute_snapshot(int,int,timestamptz,bigint,bigint);
            DROP FUNCTION club.dispute_evidence(int,int,text,uuid,uuid);
            DROP FUNCTION club.dispute_move_version(int,int,uuid);
            DROP FUNCTION club.dispute_rights(int,int);
            COMMIT;""")
        saved = {}
        options = dict(actor="owner", action="options")

        def verify(port, key, *, legacy=False, restart=False):
            post, login = staff_client(Club(port, key), codes)
            finance = login(6)
            issues = post("/report", dict(actor="finance", discrepanciesOnly=True), finance)
            if legacy:
                report = dict(actor="owner", discrepancySummary=True, completeSummary=True, includeCash=True)
                user = login(0)
                require(post("/report", dict(report, includeDecisions=True), user) == post("/report", report, user),
                        "A missing decision journal was presented as empty")
                require(post("/staff/dispute", options, login(0), 409) == {"error": "upgrade_required"},
                        "Legacy club must require an explicit upgrade")
                saved["rows"] = issues
                return
            require(issues == saved["rows"], "Copy changed the payment report")
            queries = {row["start"]: dict(issueNumber=row["number"], date=row["date"]) for row in issues["rows"]}
            if not restart:
                check_decisions(post, login, queries, finance)
                return
            user = login(0)
            policy = post("/staff/dispute", options, user)
            require(policy["revision"] == 2 and not policy["finance"], "Restart changed finance permission")
            for hour in ("11:00", "14:00"):
                row = queries[hour]
                request = dict(actor="owner", action="inspect", date=row["date"], start=hour,
                               number=row["issueNumber"], run=policy["run"], revision=2)
                result = post("/staff/dispute", request, user)
                require(result["closed"] and result["resolution"]["sequence"] == 1, "Decision lost on restart")

        run(source, clean, lambda port, key: verify(port, key, legacy=True))
        decision_audit_command(source, clean, phase="legacy")
        tables = EXTRA + ("cash_event", "history_policy")
        before = evidence(source, clean, tables)
        frozen = snapshot(source)
        flags = dict(dispute_format=version)
        summary_flags = dict(owner_decisions_format=version)
        refuse(source, summary_flags, failure=OwnerDecisionsCopyRefused)
        require(upgrade(source, target, **flags) == version and reopen(target) == reopen(source),
                "Changed installation identity or format")
        require(inspect_disputes(target) == Totals(*([0] * 11)), "Fresh decision journal should be empty")
        run(target, clean, verify)
        decision_scope(target, clean)
        run(target, clean, lambda port, key: verify(port, key, restart=True))
        refuse(target, flags, failure=DisputeCopyRefused)
        require(before == evidence(target, clean, tables), "Decisions changed financial evidence or staff policy")
        # Model a stopped installation with real decisions but no aggregate.
        # Only this disposable, freshly populated fixture is changed.
        offline(target, clean, b"""BEGIN;
            DROP FUNCTION club.owner_dispute_page(int,int,int,timestamptz,timestamptz,timestamptz,bigint,bigint,text);
            DROP FUNCTION club.owner_decision_review(int,int,timestamptz,timestamptz);
            DROP FUNCTION club.last_dispute(int,int,bigint,bigint);
            REVOKE EXECUTE ON FUNCTION club.dispute_evidence(int,int,text,uuid,uuid) FROM club_reports;
            COMMIT;""")
        refuse(target, summary_flags, failure=OwnerDecisionsCopyRefused)
        offline(target, clean, b"GRANT EXECUTE ON FUNCTION club.dispute_evidence(int,int,text,uuid,uuid) TO club_reports;")
        history = tables + ("dispute_decision", "dispute_policy")
        expected = evidence(target, clean, history)
        baseline = snapshot(target)
        updated = source.parent / "with-totals"
        require(upgrade(target, updated, **summary_flags) == version and reopen(updated) == reopen(target),
                "Changed installation identity when adding owner totals")
        require(evidence(updated, clean, history) == expected, "Decision totals copy changed history")
        refuse(updated, summary_flags, failure=OwnerDecisionsCopyRefused)
        decision_scope(updated, clean)
        case_flags = dict(owner_cases_format=version)
        refuse(updated, case_flags, failure=OwnerDecisionsCopyRefused)
        offline(updated, clean, b"DROP FUNCTION club.owner_dispute_page(int,int,int,timestamptz,timestamptz,timestamptz,bigint,bigint,text);")

        def prior_summary(port, key):
            post, login = staff_client(Club(port, key), codes)
            owner = login(0)
            rule = post("/staff/dispute", options, owner)
            request = dict(actor="owner", action="cases", revision=rule["revision"], run=rule["run"],
                           filter="waiting", after="")
            require(post("/staff/dispute", request, owner, 409) == {"error": "upgrade_required"},
                    "Missing list must not look empty")
            totals = post("/report", dict(actor="owner", discrepancySummary=True, completeSummary=True,
                                          includeCash=True, includeDecisions=True), owner)
            require(totals["decisions"]["closed"] == 2, "Old summary stopped working")

        run(updated, clean, prior_summary)
        offline(updated, clean, b"REVOKE EXECUTE ON FUNCTION club.last_dispute(int,int,bigint,bigint) FROM club_reports;")
        refuse(updated, case_flags, failure=OwnerDecisionsCopyRefused)
        offline(updated, clean, b"GRANT EXECUTE ON FUNCTION club.last_dispute(int,int,bigint,bigint) TO club_reports;")
        prior = updated
        stopped = snapshot(prior)
        updated = source.parent / "with-cases"
        require(upgrade(prior, updated, **case_flags) == version and reopen(updated) == reopen(prior)
                and snapshot(prior) == stopped and evidence(updated, clean, history) == expected,
                "Owner case upgrade changed identity or history")
        decision_scope(updated, clean)
        print(f"Owner cases {version}: {len(history)} extra tables, prior totals, changed grant and duplicate OK.", flush=True)

        def verify_totals(port, key):
            post, login = staff_client(Club(port, key), codes)
            for idx in (0, 1):
                check_summary(post, login(idx), None, unreviewed=1, reopened=0, closed=2)

        run(updated, clean, verify_totals)
        require(evidence(updated, clean, history) == expected, "Reading the owner summary changed evidence")
        if version == 3:
            decision_pages(updated, clean, codes, saved["rows"])
        check_decision_audit(updated, clean, version)
        require(snapshot(target) == baseline, "Decision history source changed on upgrade")
        print(f"Owner decision copy {version}: {len(expected)} tables, two owners, two decisions, three refusals OK.",
              flush=True)
        require(frozen == snapshot(source), "Decision copy changed the stopped source")
        print(f"Dispute copy {version}: earlier club, owner only, revocation, restart, 20 tables and source OK.",
              flush=True)


def verify_issue_copy(source, clean, version, codes, *, newer=False):
    from check_owner_summary_copy import refuse
    from club_state import reopen
    from upgrade_local_club import IssuePageRefused

    def report(port, key):
        post, login = staff_client(Club(port, key), codes)
        peer = login(7)
        preview = post("/report", dict(actor="finance", discrepanciesOnly=True), peer)
        return preview, post, peer

    def query(row):
        return dict(actor="finance", date=row["date"], start=row["start"],
                    discrepanciesOnly=True, issueNumber=row["number"])

    snapshots = []

    def legacy(port, key):
        preview, post, peer = report(port, key)
        snapshots.append(preview)
        for row in preview["rows"]:
            if row["start"] in ("11:00", "14:00"):
                require(post("/report", query(row), peer, 409) == {"error": "unsupported"}, "Saved club fallback")
                require(len(row["issues"]["entries"]) == 10 and row["issues"]["hasEarlier"], "Older preview changed")

    def verify(port, key):
        preview, post, peer = report(port, key)
        require(preview == snapshots[0], "Preview changed during copy")
        counts = {}
        for row in preview["rows"]:
            if row["start"] not in ("11:00", "14:00"):
                continue
            body = query(row)
            result = post("/report", body, peer)
            entries = list(result["entries"])
            require(entries[:10] == row["issues"]["entries"], "Copied preview mismatch")
            seen = set()
            while result["next"]:
                marker = result["next"]
                require(marker not in seen and len(seen) < 2, "Unexpected continuation on copy")
                seen.add(marker)
                result = post("/report", dict(body, issueBefore=marker), peer)
                require(result["before"] == marker and len(result["entries"]) <= 10, "Copied boundary")
                entries.extend(result["entries"])
            expected = (["mismatch" if not row["seat"] else "refund_conflict"] * (20 + int(newer))
                        + ["reused"] + (["refund_conflict"] if row["seat"] else ["conflict"] * 11))
            require([item["reason"] for item in entries] == expected, "Missing or reordered copied events")
            counts[row["start"]] = len(entries)
        require(counts == {"11:00": 32 + int(newer), "14:00": 22 + int(newer)}, "Missing journal rows")

    run(source, clean, legacy)
    before = evidence(source, clean, EXTRA)
    frozen = snapshot(source)
    target = source.with_suffix(".history")
    flags = dict(issue_format=version)
    require(upgrade(source, target, **flags) == version and reopen(target) == reopen(source), "Changed format or access")
    refuse(target, flags, failure=IssuePageRefused)
    issue_page_scope(target, clean)
    run(target, clean, verify)
    require(before == evidence(target, clean, EXTRA), "History copy changed evidence")
    require(frozen == snapshot(source), "History copy changed source files")
    print(f"Issue copy: format {version}, booking, seat, preview, earlier events, 18 tables, repeat and source files OK.",
          flush=True)


def hourly(folder, clean):
    # Same booking UUID in another club and venue. This copy deliberately
    # puts 252 bookings and 249 historical seats on the same local date.
    run(folder, clean, lambda *_: None, version=5)
    seed = (ROOT / "tests/local-club/report-limit.sql").read_text(encoding="utf-8")
    seed = seed.replace("anchor + 1 + time", "anchor + time").replace("THEN 250 ELSE 1", "THEN 252 ELSE 1")
    issue = b"""
INSERT INTO club.payment_issue(tenant,venue,order_id,event_id,reason,provider_payment,amount,currency,outcome)
SELECT tenant,venue,id,gen_random_uuid(),'mismatch',provider_payment,amount+1,currency,'declined'
FROM club.payment_order WHERE (tenant,venue)=(1,1);
"""
    offline(folder, clean, "\n".join(line for line in seed.splitlines() if line.strip()).encode() + DIVERGENCE + issue)
    before = evidence(folder, clean, EXTRA)

    def verify(port, key):
        api = Club(port, key)
        post, login = staff_client(api, credentials(folder.with_suffix(".txt")))
        owner, finance, peer = login(0), login(6), login(7)
        day = api.read("guest")["days"][2]
        base = dict(actor="finance", date=day)
        for details in (False, True):
            req = dict(base, discrepanciesOnly=details)
            for invalid in ("", "9:00", "08:00", "21:00", "10:30", "11:00Z", 11):
                post("/report", dict(req, start=invalid), finance, 400)
            for date in (None, day):
                require(post("/report", dict(req, date=date), finance, 413) == {"error": "limit"}, "Partial report")
            query = dict(req, start="11:00")
            post("/report", dict(query, date=None), finance, 400)
            post("/report", dict(query, date="2000-01-01"), finance, 400)
            post("/report", dict(query, venue=2), finance, 400)
            for who in (None, owner, login(2), (finance[0], peer[1])):
                post("/report", query, who, 403)
        for mode in (False, True):
            post("/report", dict(actor="owner", date=day, start="11:00", discrepancySummary=mode), owner, 400)

        numbers = set()
        for start, count, errors in (("09:00", 0, 0), ("11:00", 252, 4), ("12:00", 249, 3), ("20:00", 0, 0)):
            query = dict(base, start=start)
            full = post("/report", query, finance)
            detail = post("/report", dict(query, discrepanciesOnly=True), peer)
            for report in (full, detail):
                require(report["date"] == day and report["start"] == start and
                        all((r["date"], r["start"]) == (day, start) for r in report["rows"]), "Wrong hour")
            rows = full["rows"]
            refs = [r["number"] for r in rows]
            require(len(rows) == count and not numbers.intersection(refs), "Unexpected hourly rows")
            numbers.update(refs)
            require([line.split(";")[0] for line in full["csv"].splitlines()[1:]] == refs, "Wrong hourly file")
            require(detail["total"]["checkedRows"] == count and full["total"]["discrepancies"] == errors and
                    detail["total"]["discrepancies"] == errors and [r["number"] for r in detail["rows"]] ==
                    [r["number"] for r in rows if not r["matched"]], "Hourly mismatch")
            logs = [item["reason"] for r in detail["rows"] if "issues" in r for item in r["issues"]["entries"]]
            require(logs == (["mismatch"] if start == "11:00" else []), "Foreign journal entry")
        require(len(numbers) == 501, "Incomplete recovery by hour")
        print("Finance hour: day refused, 252 bookings and 249 seats, CSV, journal, D2 and scope OK.")

    run(folder, clean, verify)
    require(before == evidence(folder, clean, EXTRA), "Hourly reads changed evidence")


def seed_pages(folder, clean, *, bookings=502, seats=501):
    # Default cuts inside bookings, inside a game and across the two projections.
    require(type(bookings) is int and type(seats) is int and bookings > 1 and seats > 1, "Invalid report volume")
    seed = (ROOT / "tests/local-club/report-limit.sql").read_text(encoding="utf-8")
    for marker, replacement in (
        ("anchor + 1 + time", "anchor + time"), ("THEN 250 ELSE 1", f"THEN {bookings} ELSE 1"),
        ("court,false,166,", f"court,false,{2 * seats},"), ("generate_series(1,166) v", f"generate_series(1,{2 * seats}) v"),
        ("WHEN n=83 THEN", f"WHEN n={seats} THEN"), ("generate_series(1,83) n", f"generate_series(1,{seats}) n"),
    ):
        require(seed.count(marker) == 1, "Report fixture changed")
        seed = seed.replace(marker, replacement)
    offline(folder, clean, "\n".join(line for line in seed.splitlines() if line.strip()).encode() + DIVERGENCE)


def check_cash_results(post, users, query, expected):
    after = ""
    for index in range(0, max(1, len(expected)), 50):
        rows = expected[index:index+50]
        result = post("/report", dict(query, after=after), users[(index // 50) % 2])
        last = rows[-1]["date"] + "T" + rows[-1]["start"] + "/" + rows[-1]["number"] if rows else None
        total = {key: sum(row["cash"][key] for row in rows) for key in
                 ("sale", "refunds", "verifiedSale", "verifiedRefunds", "confirmed", "pending", "unknown", "declined", "flagged")}
        fields = {"date": None, **{k: v for k, v in query.items() if k != "cashReview"}}
        require(len(result["days"]) == 7 and result == dict(fields, days=result["days"], rows=rows, total=total,
                page=dict(after=after, last=last, more=index+50 < len(expected))), "Search rows, scope or totals differ")
        after = last


def read_pages(folder, clean, codes, *, cash=False):
    before = evidence(folder, clean, EXTRA)

    def verify(port, key):
        api = Club(port, key)
        post, login = staff_client(api, codes)
        owner, finance, peer = login(0), login(6), login(7)
        day = api.read("guest")["days"][2]
        base = dict(actor="finance", date=day)
        for details in (False, True):
            query = dict(base, start="11:00", discrepanciesOnly=details)
            prefix = day + "T11:00/"
            for invalid in ("MG-0001", prefix+"MG-1", prefix+"MG-0000", prefix+"OP-0001-0",
                            prefix+"MG-9223372036854775808", prefix+"OP-0001-01", prefix+"MG-0001 ",
                            day+"T12:00/MG-0001", "2001-01-01T11:00/MG-0001", 1):
                post("/report", dict(query, after=invalid), finance, 400)
            for denied in (None, owner, login(2), (finance[0], peer[1])):
                post("/report", dict(query, after=""), denied, 403)
            post("/report", dict(query, after="", tenant=2), finance, 400)
            post("/report", dict(query, after="", venue=2), finance, 400)
            post("/report", dict(actor="owner", after="", discrepancySummary=details), owner, 400)

        def collect(query, lengths):
            post("/report", query, finance, 413)
            if cash:
                post("/report", dict(query, cashReview=True), finance, 413)
            causes = Counter()
            receipts = Counter()
            cases = set()
            matches = {"issues": [], "pending": [], "complete": []}
            after = ""
            numbers = []
            discrepancies = 0
            for index, length in enumerate(lengths):
                body = dict(query, after=after)
                data = post("/report", body, finance)
                detail = post("/report", dict(body, discrepanciesOnly=True), peer)
                if cash:
                    audit = post("/report", dict(body, cashReview=True), peer)
                    for row in audit["rows"]:
                        counts = row["cash"]
                        if counts["flagged"] or not row["matched"]:
                            cases.add(row["number"])
                        issues = counts["flagged"] + counts["unknown"] + counts["declined"]
                        if issues:
                            matches["issues"].append(row)
                        if counts["pending"]:
                            matches["pending"].append(row)
                        elif not issues and counts["confirmed"]:
                            matches["complete"].append(row)
                    receipts.update({key: audit["total"][key]
                                     for key in ("confirmed", "pending", "unknown", "declined", "flagged")})
                    require(audit["page"] == data["page"] and "csv" not in audit
                            and [{k: v for k, v in r.items() if k != "cash"} for r in audit["rows"]] == data["rows"]
                            and all(sum(r["cash"][k] for r in audit["rows"]) == v for k, v in audit["total"].items()),
                            "Cash review changed the public boundary, order or totals")
                causes.update((item["reason"], item["seat"]) for item in detail["rows"])
                rows = data["rows"]
                require(len(rows) == length and detail["total"]["checkedRows"] == length, "Page size")
                refs = [row["number"] for row in rows]
                require([line.split(";")[0] for line in data["csv"].splitlines()[1:]] == refs, "Page CSV")
                numbers.extend(refs)
                failures = [r["number"] for r in rows if not r["matched"]]
                discrepancies += len(failures)
                require(len(failures) == data["total"]["discrepancies"] == detail["total"]["discrepancies"]
                        and failures == [r["number"] for r in detail["rows"]] and "csv" not in detail, "Page reasons")
                last = rows[-1]
                end = last["date"] + "T" + last["start"] + "/" + last["number"]
                require(data["page"] == detail["page"] == dict(after=after, last=end, more=index+1<len(lengths)),
                        "Shared boundary must include matching rows")
                require(all(r["date"] == day and r["start"] == query.get("start", r["start"]) for r in rows),
                        "Foreign period")
                after = end
            empty = post("/report", dict(query, after=after), finance)
            require(empty["page"] == dict(after=after, last=None, more=False) and not empty["rows"], "Past last")
            require(len(numbers) == len(set(numbers)), "Duplicate entry")
            if "start" not in query:
                summary = dict(query, actor="owner", discrepancySummary=True)
                post("/report", summary, owner, 413)
                whole = dict(summary, completeSummary=True)
                result = post("/report", whole, owner)
                grouped = [dict(reason=reason, bookings=causes[reason, False], seats=causes[reason, True])
                           for reason in sorted({key[0] for key in causes})]
                require(result == dict(actor="owner", date=query.get("date"), days=data["days"], complete=True,
                                       rows=grouped, total=dict(checkedBookings=502, checkedSeats=1503,
                                                                bookingDiscrepancies=4, seatDiscrepancies=3)),
                        "Owner summary differs from finance pages")
                if cash:
                    with_cash = post("/report", dict(whole, includeCash=True), owner)
                    require(with_cash == dict(result, cash=dict(receipts, documents=sum(receipts.values()))),
                            "Owner cash counts differ from the combined finance pages")
                    print("Owner cash pages: 2005 records, 5 parts OK. Documents:", sum(receipts.values()))
                    require(check_summary(post, owner, query.get("date"), unreviewed=len(cases), reopened=0, closed=0)
                            == cases, "Owner queue differs from payment and cash references")
                    for mode, expected in matches.items():
                        check_cash_results(post, (finance, peer), dict(query, cashReview=True, cashFilter=mode), expected)
                    print("Cash search: 2005 records, all 3 filters match the 5 finance pages.")
                for denied in (finance, peer, login(4), None):
                    post("/report", whole, denied, 403)
                for bad in (dict(after=""), dict(start="11:00"), dict(tenant=2), dict(venue=2),
                            dict(discrepancySummary=False)):
                    post("/report", dict(whole, **bad), owner, 400)
                post("/report", dict(whole, actor="finance"), finance, 403)
            return numbers, discrepancies

        bookings, a = collect(dict(base, start="11:00"), [500, 2])
        seats, b = collect(dict(base, start="12:00"), [500, 500, 500, 3])
        require((a, b) == (4, 3) and all(ref.startswith("MG-") for ref in bookings), "Missing reasons")
        for i in range(0, len(seats), 501):
            prefix = seats[i].rsplit("-", 1)[0]
            require(seats[i:i+501] == [f"{prefix}-{n}" for n in range(1, 502)], "Renumbered seats")
        for query in (base, dict(actor="finance")):
            require(collect(query, [500]*4 + [5]) == (bookings + seats, 7), "Period changed public ordering")
        print("Owner summary: 2005 rows, day and week match all finance pages, 7 discrepancies, D2 scope OK.")
        print("Finance pages: 502 bookings and 1503 seats, 7 reasons, hour/day/week, no gaps or duplicate CSV rows.")

    run(folder, clean, verify)
    require(before == evidence(folder, clean, EXTRA), "Paging changed stored facts")


def check_page_boundary(source):
    # 502 bookings followed by 501 seats. Corrupt only the full report's
    # lookahead (row 1001). The next page and the journal are still correct.
    from upgrade_local_club import page_upgrade

    ddl = page_upgrade()
    marker = "p.amount,p.state,p.payment_state,p.matched,p.provider,p.seat_no,p.reason,NULL,NULL"
    require(ddl.count(marker) == 1, "Missing lookahead fixture")
    amount = "p.amount+coalesce((NOT details AND after_seat=0 AND p.seat_no=499)::int,0)"
    changed = ddl.replace(marker, marker.replace("p.amount", amount))
    destination = source.with_suffix(".invalid")
    count = "count(*) FILTER (WHERE NOT c.seat)::int"
    require(ddl.count(count) == 1, "Missing owner total fixture")
    for broken in (changed, ddl.replace(count, count + "+1")):
        with patch("upgrade_local_club.page_upgrade", return_value=broken):
            try:
                upgrade(source, destination, page_format=5)
            except ValueError as error:
                require(str(error) == "PostgreSQL did not confirm the upgrade", "Unexpected refusal")
                require(not destination.exists() and not list(source.parent.glob(".migo-copy-*")), "Partial publication")
            else:
                raise AssertionError("Mismatched page or owner count published")
    print("Finance page copy: altered row 1001 and incorrect owner count refused before publication.")


def verify_seat_copy(source, clean, version, codes):
    from check_owner_summary_copy import refuse
    from club_state import reopen
    from upgrade_local_club import SeatCopyRefused

    before = evidence(source, clean, EXTRA)
    frozen = snapshot(source)
    target = source.with_suffix(".faster")
    flags = dict(seat_format=version)
    require(upgrade(source, target, **flags) == version, "Seat format changed")
    require(reopen(target) == reopen(source), "Settings changed")
    refuse(target, flags, failure=SeatCopyRefused)
    read_pages(target, clean, codes)
    require(evidence(target, clean, EXTRA) == before, "Seat copy changed evidence")
    require(snapshot(source) == frozen, "Seat copy changed source files")
    print(f"Seat report copy: format {version}, 2005 operations, 18 tables, CSV, repeat and source files OK.", flush=True)


def check_prior_pages(folder, clean, codes):
    # Reconstruct the signatures from 63d79d2 on disposable data only.
    from shutil import copytree
    from upgrade_local_club import SQL, PageCopyRefused, prior_page, private_report, report_definition
    from check_owner_summary_copy import refuse

    with TemporaryDirectory(prefix="previous-pages-", dir=folder.parent) as temp:
        source, target = Path(temp) / "source", Path(temp) / "target"
        copytree(folder, source)
        ddl = ["BEGIN;", "DROP FUNCTION club.complete_review(int,int,timestamptz,timestamptz);"]
        for filename, stem, extra in (("reports.sql", "booking", ",bigint"), ("play.sql", "seat", ",bigint,bigint")):
            name = stem + "_review_rows"
            definition = report_definition((SQL / filename).read_text(encoding="utf-8"), name, paged=True)
            ddl.append(f"DROP FUNCTION club.{name}(int,int,timestamptz,timestamptz{extra},boolean);")
            ddl.extend(private_report(name, prior_page(definition), extra))
        offline(source, clean, ("\n".join(ddl) + "\nCOMMIT;").encode())
        before = evidence(source, clean, EXTRA)
        files = snapshot(source)
        flags = dict(complete_format=5)
        require(upgrade(source, target, **flags) == 5, "Summary format changed")
        refuse(target, flags, failure=PageCopyRefused)
        require(before == evidence(target, clean, EXTRA), "Summary copy changed evidence")
        # A saved six-argument finance input survives the summary upgrade.
        # Verify the separate performance upgrade also handles this mixed case.
        verify_seat_copy(target, clean, 5, codes)
        read_pages(target, clean, codes)
        require(snapshot(source) == files, "Summary copy changed source files")
        # A different page definition or grant must never be treated as compatible.
        offline(source, clean, b"REVOKE EXECUTE ON FUNCTION club.finance_page("
                b"int,int,timestamptz,timestamptz,bigint,bigint,boolean) FROM club_runtime;")
        refuse(source, flags, failure=PageCopyRefused)
        print("Owner summary copy: earlier pages, 2005 rows, 18 tables, changed grant and repeat refused.")


def page_checks(folder, clean):
    run(folder, clean, lambda *_: None, version=5)
    seed_pages(folder, clean)
    codes = credentials(folder.with_suffix(".txt"))
    read_pages(folder, clean, codes, cash=True)
    check_prior_pages(folder, clean, codes)

    # Rebuild the previous keyed projections on a second disposable fixture
    # only. Real earlier Release builds are checked by check_finance_page_copy.
    with TemporaryDirectory(prefix="previous-journal-", dir=folder.parent) as temp:
        from shutil import copytree
        from upgrade_local_club import SQL, private_report, report_definition

        source, target = Path(temp) / "source", Path(temp) / "target"
        copytree(folder, source)
        ddl = ["BEGIN;",
               "DROP FUNCTION club.complete_review(int,int,timestamptz,timestamptz);",
               "DROP FUNCTION club.finance_page(int,int,timestamptz,timestamptz,bigint,bigint,boolean);",
               "DROP INDEX club.entry_report_page;"]
        for filename, stem, extra in (("reports.sql", "booking", ",bigint"), ("play.sql", "seat", ",bigint,bigint")):
            name = stem + "_review_rows"
            ddl.append(f"DROP FUNCTION club.{name}(int,int,timestamptz,timestamptz{extra},boolean);")
            ddl.extend(private_report(name, report_definition((SQL / filename).read_text(encoding="utf-8"), name)))
        offline(source, clean, ("\n".join(ddl) + "\nCOMMIT;").encode())
        before = evidence(source, clean, EXTRA)
        files = snapshot(source)
        check_page_boundary(source)
        require(upgrade(source, target, page_format=5) == 5, "Page format changed")
        require(before == evidence(target, clean, EXTRA), "Page copy changed evidence")
        read_pages(target, clean, codes)
        require(snapshot(source) == files, "Page copy changed source files")
        print("Finance page copy: 2005 rows, 18 tables, historical seats, journal and source files OK.")

    # Only mutate this temporary volume fixture after all copy checks have finished.
    from check_reason_search import dense, verify_search
    verify_search(folder, clean)
    dense(folder, clean)


def check(legacy_root=None):
    clean = clean_environment()
    with TemporaryDirectory(prefix="migo-reasons-") as temp:
        folder = Path(temp).resolve() / "club"
        with patch.object(launcher, "ROOT", legacy_root or ROOT):
            run(folder, clean, lambda *_: None, version=5)
        codes = credentials(folder.with_suffix(".txt"))
        seed = (ROOT / "tests/local-club/report-limit.sql").read_text(encoding="utf-8")
        # Single-user PostgreSQL terminates input on a semicolon and a blank line.
        seed = "\n".join(line for line in seed.splitlines() if line.strip())
        offline(folder, clean, seed.encode("utf-8") + DIVERGENCE)
        before = evidence(folder, clean, EXTRA)
        if legacy_root:
            original = folder
            files = snapshot(original)
            folder = original.parent / "updated"
            require(upgrade(original, folder, legacy_format=5) == 5, "Format changed")
            require(before == evidence(folder, clean, EXTRA), "Legacy copy changed evidence")

        def verify(port, key):
            post, login = staff_client(Club(port, key), codes)
            owner, finance, peer = login(0), login(6), login(7)
            request = dict(actor="finance", discrepanciesOnly=True)
            for denied in (None, owner, login(2), login(4)):
                post("/report", request, denied, 403)
            post("/report", dict(request, actor="owner"), owner, 403)
            post("/report", dict(request, venue=2), finance, 400)
            post("/report", dict(request, action="close"), finance, 400)
            if legacy_root:
                for details in (False, True):
                    result = post("/report", dict(request, after="", discrepanciesOnly=details), finance, 409)
                    require(result == {"error": "unsupported"}, "Saved club returned an incomplete page")
                post("/report", dict(request, after="", discrepanciesOnly=True, reasonFilter="all"), finance, 409)
            report = post("/report", dict(actor="finance"), finance)
            rows = report["rows"]
            require(len(rows) == 499 and report["total"]["discrepancies"] == 7, "Wrong initial report")
            reasons = ["receipt_history", "latest_receipt", "latest_receipt", "transition",
                       "seat_details", "seat_log", "seat_roster"]
            failures = [r for r in rows if not r["matched"]]
            expected = [dict({k: r[k] for k in ("number", "date", "start", "seat", "status", "payment")},
                             reason=reason) for r, reason in zip(failures, reasons, strict=True)]
            require(len({r["number"] for r in expected}) == 7 and sum(r["seat"] for r in expected) == 3,
                    "Duplicate or missing public reference")

            def details(who, count, subset, day=None, start=None):
                period = {"date": day}
                if start is not None:
                    period["start"] = start
                result = post("/report", dict(request, **period), who)
                require(result == dict(actor="finance", **period, days=report["days"], rows=subset,
                        total=dict(checkedRows=count, discrepancies=len(subset),
                                   byReason=dict(Counter(r["reason"] for r in subset)))),
                        "Unexpected reasons, totals, order, scope or private fields")

            summary = dict(actor="owner", discrepancySummary=True)
            deputy = login(1)
            for denied in (None, finance, peer, login(2), login(4), (owner[0], deputy[1])):
                post("/report", summary, denied, 403)
            post("/report", dict(summary, actor="finance"), finance, 403)
            post("/report", dict(summary, discrepanciesOnly=True), owner, 403)
            for extra in (dict(venue=2), dict(tenant=2), dict(date="2001-01-01"), dict(action="close")):
                post("/report", dict(summary, **extra), owner, 400)

            def overview(who, bookings, seats, subset, day=None):
                groups = [Counter(r["reason"] for r in subset if r["seat"] == flag) for flag in (False, True)]
                left, right = groups
                result = post("/report", dict(summary, date=day), who)
                expected_total = dict(checkedBookings=bookings, checkedSeats=seats,
                                      bookingDiscrepancies=left.total(), seatDiscrepancies=right.total())
                by_reason = [dict(reason=k, bookings=left[k], seats=right[k]) for k in sorted(left.keys() | right.keys())]
                require(result == dict(actor="owner", date=day, days=report["days"], total=expected_total,
                                       rows=by_reason), "Owner saw private fields or incorrect counts")

            overview(owner, 250, 249, expected)
            overview(deputy, 250, 0, expected[:4], rows[0]["date"])
            overview(deputy, 0, 249, expected[4:], rows[-1]["date"])
            overview(owner, 0, 0, [], report["days"][-1])
            overview(deputy, 250, 249, expected)

            details(finance, 499, expected)
            details(peer, 250, expected[:4], rows[0]["date"])
            details(peer, 249, expected[4:], rows[-1]["date"])
            details(finance, 250, expected[:4], rows[0]["date"], "11:00")
            details(peer, 249, expected[4:], rows[-1]["date"], "12:00")
            details(peer, 0, [], rows[0]["date"], "12:00")
            details(peer, 0, [], report["days"][-1])
            post("/report", request, (finance[0], peer[1]), 403)
            details(peer, 499, expected)
            require(post("/report", dict(actor="finance"), peer) == report, "Report or CSV changed")

        run(folder, clean, verify)
        require(before == evidence(folder, clean, EXTRA), "Reading reasons changed evidence")
        if legacy_root:
            # Both neighbours have an issue for the very same booking UUID.
            # The exact expected detail rows above exclude all of their events.
            intermediate = snapshot(folder)
            journal = folder.parent / "journal"
            require(upgrade(folder, journal, journal_format=5) == 5, "Journal format changed")
            run(journal, clean, verify)
            require(before == evidence(journal, clean, EXTRA) and intermediate == snapshot(folder),
                    "Journal changed evidence or the intermediate copy")
            print("Journal copy: 499 rows, 7 discrepancies, 6 distinct reasons, "
                  "other club and venue events excluded, 18 tables OK.")

        def revoke(port, key):
            post, login = staff_client(Club(port, key), codes)
            owner, deputy = login(0), login(1)
            summary = dict(actor="owner", discrepancySummary=True)
            initial = post("/report", summary, deputy)
            whole = dict(summary, completeSummary=True)
            require(post("/report", whole, deputy) == initial, "Small summary changed")
            pause = dict(action="access", person=2, role="owner", revision=1, enabled=False)
            post("/staff", pause, owner)
            post("/report", dict(summary, date=initial["days"][0]), deputy, 403)
            post("/report", whole, deputy, 403)
            require(post("/report", whole, owner) == initial, "Other owner affected")
            post("/staff", dict(pause, revision=2, enabled=True), owner)
            post("/report", summary, deputy, 403)
            post("/report", whole, deputy, 403)
            require(post("/report", whole, login(1)) == initial, "New session lost totals")

        run(folder, clean, revoke)
        after = evidence(folder, clean, EXTRA)
        require(all(after[k] == value for k, value in before.items() if k != "staff_assignment"),
                "Owner access change affected evidence")
        print("Owner summary: two owners, aggregate counts, filters, revocation and new session OK.")
        print("Finance reasons: 499 rows, 7 discrepancies, two staff, role checks, day filters and 18 tables OK.")
        if legacy_root:
            require(files == snapshot(original), "Original club changed")
            print("Legacy copy: all original files unchanged after reading and staff revocation on the copy.")
        else:
            shared_reason(folder.parent / "shared", clean)
            late_issue(folder.parent / "shared", clean)
            issue_pages(folder.parent / "shared", clean)
            for version in (3, 5):
                dispute_moves(clean, version)
                dispute_copy(clean, version)
            hourly(folder.parent / "hours", clean)
            page_checks(folder.parent / "pages", clean)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__, allow_abbrev=False)
    parser.add_argument("--legacy-root", type=Path, help="Build the 499-row fixture with a trusted 7/8-column Release.")
    old = parser.parse_args().legacy_root
    check(old.resolve(strict=True) if old else None)
