"""Exercise synthetic cash observations on a disposable LocalClub, never a saved installation."""

import re
from pathlib import Path
from tempfile import TemporaryDirectory
from uuid import uuid4

from check_club_discrepancies import EXTRA, prepare_issue_orders
from check_club_finance_copy import evidence
from check_club_staff import staff_client
from check_club_upgrade import credentials
from check_coach_statement import offline
from check_coach_upgrade import run
from check_local_club import Club, require
from run_local_club import clean_environment

TABLES = EXTRA + ("cash_event",)
INPUT = "club.record_cash_event(int,int,text,text,uuid,text,uuid,uuid,bigint,text,text)"


def simulate(folder, clean):
    # The temporary server is stopped. Locate the synthetic orders without
    # exposing internal references outside PostgreSQL.
    sql = """BEGIN;
    SET LOCAL club.tenant='1'; SET LOCAL club.venue='1';
    SELECT set_config('probe.sale',id::text,true),set_config('probe.payment',provider_payment::text,true)
      FROM club.payment_order WHERE (tenant,venue,kind,customer,state)=(1,1,'booking','player','confirmed');
    SELECT set_config('probe.guest',id::text,true)
      FROM club.payment_order WHERE (tenant,venue,kind,customer,state)=(1,1,'booking','guest','confirmed');
    SELECT set_config('probe.seat',id::text,true)
      FROM club.payment_order WHERE (tenant,venue,kind,state)=(1,1,'seat','confirmed');
    """
    sale, guest, seat = (f"current_setting('probe.{key}')::uuid" for key in ("sale", "guest", "seat"))
    decisions = []

    def record(order, amount, outcome, expected, *, part=None, event=None, currency="RUB",
               env="training", merchant="club-1-1"):
        nonlocal sql
        kind = "refund" if part else "sale"
        request = f"'{part}'" if part else order
        sql += f"""SET LOCAL ROLE club_payment_input;
        SELECT club.record_cash_event(1,1,'{env}','{merchant}',{order},'{kind}',{request},
            '{event or uuid4()}',{amount},'{currency}','{outcome}') AS verdict;
        RESET ROLE;
        """
        decisions.append(expected.encode())

    record(sale, 120000, "confirmed", "denied", env="production")
    record(sale, 120000, "confirmed", "denied", merchant="club-2-1")
    record(sale, 120000, "confirmed", "denied", part=uuid4())
    record("gen_random_uuid()", 120000, "confirmed", "denied")
    sql += "SET LOCAL club.tenant='2';"
    record(sale, 120000, "confirmed", "denied")
    sql += "SET LOCAL club.tenant='1'; SET LOCAL club.venue='2';"
    record(sale, 120000, "confirmed", "denied")
    sql += "SET LOCAL club.venue='1'; SAVEPOINT trial;"
    record(sale, 120000, "declined", "applied")
    sql += "ROLLBACK TO trial;"
    event = uuid4()
    record(sale, 120000, "unknown", "applied")
    record(sale, 120000, "confirmed", "applied", event=event)
    record(sale, 120000, "confirmed", "duplicate", event=event)
    record(sale, 120000, "unknown", "ignored")
    record(sale, 120000, "confirmed", "ignored")
    for amount, outcome in ((35001, "confirmed"), (15000, "unknown")):
        part = uuid4()
        sql += f"""SET LOCAL ROLE club_refund_probe;
        SELECT decision FROM club.reserve_refund(1,1,{sale},'{part}',{amount});
        RESET ROLE;
        """
        record(sale, amount, "confirmed", "denied", part=part)
        sql += f"""SET LOCAL ROLE club_refund_probe;
        SELECT club.resolve_refund(1,1,{sale},'{part}',{amount},'local','training','club-1-1',
            current_setting('probe.payment')::uuid,'RUB',gen_random_uuid(),'confirmed');
        RESET ROLE;
        """
        record(guest, amount, outcome, "denied", part=part)
        record(sale, amount, outcome, "applied", part=part)
    # Reuse the sale identifier first on a different order and then on
    # a refund of the same sale. Only the affected part is disputed.
    sql += "SAVEPOINT reused;"
    record(guest, 120000, "confirmed", "reused", event=event)
    record(guest, 120000, "confirmed", "duplicate", event=event)
    record(sale, 15000, "confirmed", "reused", part=part, event=event)
    sql += """SET LOCAL ROLE club_payments;
    SELECT count(*) FILTER (WHERE c.reason='reused' AND c.operation='sale') AS affected,
           count(*) FILTER (WHERE c.reason='reused' AND c.operation='refund'
                            AND c.amount=15000 AND c.status='unknown') AS affected_return,
           count(*) FILTER (WHERE c.reason IS NULL AND c.operation='refund'
                            AND c.amount=35001 AND c.status='confirmed') AS clean_return FROM club.payment_order o
    CROSS JOIN LATERAL club.order_cash(1,1,o.kind,o.entry_id,o.item_id) c
    WHERE o.tenant=1 AND o.venue=1;
    RESET ROLE;
    ROLLBACK TO reused;
    """
    record(guest, 120001, "confirmed", "mismatch")
    record(guest, 120000, "confirmed", "mismatch", currency="USD")
    record(seat, 45000, "declined", "applied")
    record(seat, 45000, "confirmed", "conflict")
    sql += "SELECT count(*) AS stored FROM club.cash_event; COMMIT;"
    output = offline(folder, clean, sql.encode())
    require(re.findall(rb'verdict = "([a-z]+)"', output) == decisions and b'stored = "10"' in output
            and b'affected = "2"' in output and b'affected_return = "1"' in output
            and b'clean_return = "1"' in output,
            "Cash decision, duplicate or rollback changed")


def scope(folder, clean):
    sql = f"""BEGIN READ ONLY;
    SELECT set_config('probe.slot',starts::text,true),set_config('probe.number',number::text,true)
      FROM club.entry WHERE tenant=1 AND venue=1 AND customer='player' AND payment='paid';
    SET LOCAL ROLE club_runtime;
    SELECT has_function_privilege(current_user,'{INPUT}','EXECUTE') AS direct,
      has_function_privilege(current_user,'club.order_cash(int,int,text,uuid,uuid)','EXECUTE') AS helper,
      has_any_column_privilege(current_user,'club.cash_event','SELECT') AS storage,
      has_any_column_privilege('club_payment_input','club.cash_event','INSERT') AS direct_write,
      has_table_privilege('club_payments','club.cash_event','UPDATE,DELETE') AS mutable;
    """
    for actor, tenant, venue in (("finance", 1, 1), ("owner", 1, 1), ("admin", 1, 1),
                                 ("finance", 2, 1), ("finance", 1, 2)):
        sql += f"""SET LOCAL club.tenant='{tenant}'; SET LOCAL club.venue='{venue}'; SET LOCAL club.actor='{actor}';
        SELECT count(*) AS visible FROM club.finance_cash(1,1,current_setting('probe.slot')::timestamptz,
            current_setting('probe.number')::bigint,0);
        SELECT count(*) AS listed FROM club.finance_cash_page(1,1,current_setting('probe.slot')::timestamptz,
            current_setting('probe.slot')::timestamptz+interval '1 hour',0,0);
        """
    result = offline(folder, clean, (sql + "COMMIT;").encode())
    require(re.findall(rb'visible = "(\d+)"', result) == [b"3", b"0", b"0", b"0", b"0"]
            and re.findall(rb'listed = "(\d+)"', result) == [b"1", b"0", b"0", b"0", b"0"]
            and all(key + b' = "f"' in result for key in (b"direct", b"helper", b"storage", b"direct_write", b"mutable")),
            "Cash read or write scope changed")


def refund_report_scope(folder, clean):
    sql = """BEGIN READ ONLY;
    SELECT set_config('probe.slot',starts::text,true),set_config('probe.number',number::text,true)
      FROM club.entry WHERE tenant=1 AND venue=1 AND customer='player' AND payment='paid';
    SET LOCAL ROLE club_runtime;
    SELECT NOT has_function_privilege(current_user,'club.order_refunds(int,int,text,uuid,uuid)','EXECUTE')
      AND NOT has_any_column_privilege(current_user,'club.refund_part','SELECT')
      AND NOT has_any_column_privilege(current_user,'club.refund_event','SELECT') AS isolated;
    """
    for actor, tenant, venue in (("finance", 1, 1), ("owner", 1, 1), ("admin", 1, 1), ("coach", 1, 1),
                                 ("finance", 2, 1), ("finance", 1, 2)):
        sql += f"""SET LOCAL club.tenant='{tenant}'; SET LOCAL club.venue='{venue}'; SET LOCAL club.actor='{actor}';
        SELECT count(*) AS visible FROM club.finance_refunds(1,1,current_setting('probe.slot')::timestamptz,
            current_setting('probe.number')::bigint,0);
        """
    result = offline(folder, clean, (sql + "COMMIT;").encode())
    require(b'isolated = "t"' in result and re.findall(rb'visible = "(\d+)"', result) == [b"1"] + [b"0"]*5,
            "Refund record crossed role or site")


def check_owner_proof(folder, clean):
    # Only rewrite an observation in the disposable fixture, then roll back.
    # Neither a late confirmation nor absent proof may hide the order's three documents.
    sql = """BEGIN;
    SET LOCAL club.tenant='1'; SET LOCAL club.venue='1'; SET LOCAL club.actor='owner';
    SELECT set_config('probe.start',date_trunc('day',e.starts,'Asia/Novosibirsk')::text,true),
           set_config('probe.order',o.id::text,true) FROM club.entry e JOIN club.payment_order o
        ON (o.tenant,o.venue,o.kind,o.entry_id,o.item_id)=(e.tenant,e.venue,'booking',e.id,e.id)
        WHERE (e.tenant,e.venue,e.customer,e.payment)=(1,1,'player','paid');
    """
    for decision in ("late", "ignored"):
        sql += f"""SAVEPOINT observed;
        UPDATE club.payment_event SET decision='{decision}'
          WHERE (tenant,venue,order_id,outcome,decision)=(1,1,current_setting('probe.order')::uuid,'confirmed','applied');
        SET LOCAL ROLE club_runtime;
        SELECT concat_ws(',',documents,confirmed,pending,unknown_count,declined,flagged) AS counts
          FROM club.owner_cash_review(1,1,current_setting('probe.start')::timestamptz,
                                        current_setting('probe.start')::timestamptz+interval '24 hours')
          WHERE reason IS NULL;
        SELECT count(*) AS outside FROM (VALUES (1,2),(2,1)) site(t,v)
          CROSS JOIN LATERAL club.owner_cash_review(site.t,site.v,current_setting('probe.start')::timestamptz,
                                        current_setting('probe.start')::timestamptz+interval '24 hours') report;
        ROLLBACK TO observed;
        """
    result = offline(folder, clean, (sql + "ROLLBACK;").encode())
    require(re.findall(rb'counts = "([0-9,]+)"', result) == [b"5,2,0,1,0,2", b"5,0,0,0,0,5"]
            and re.findall(rb'outside = "(\d+)"', result) == [b"0", b"0"],
            "Late or missing proof hid receipts, attributed a refund twice or changed scope")
    print("Owner orders: late and missing payment proof, two partial returns, five receipts and two outside scopes OK.")


def check(folder, clean):
    day, other = prepare_issue_orders(folder, clean, 5)
    simulate(folder, clean)
    scope(folder, clean)
    refund_report_scope(folder, clean)
    before = evidence(folder, clean, TABLES)
    check_owner_proof(folder, clean)

    def verify(port, key):
        post, login = staff_client(Club(port, key), credentials(folder.with_suffix(".txt")))
        finance, peer, owner = login(6), login(7), login(0)
        rows = post("/report", dict(actor="finance", date=day), finance)["rows"]
        unpaid = post("/report", dict(actor="finance", date=other), finance)["rows"][0]
        batch = dict(actor="finance", date=day, cashReview=True)
        page = post("/report", batch, finance)
        require(page == post("/report", batch, peer) and set(page) == {"actor", "date", "days", "total", "rows"}
                and page["total"] == dict(sale=285000, refunds=50001, verifiedSale=120000, verifiedRefunds=35001,
                                           confirmed=2, pending=0, unknown=1, declined=0, flagged=2),
                "Cash review double counted a disputed document")
        require([r["start"] for r in page["rows"] if r["matched"] and r["cash"]["flagged"]] == ["11:00", "14:00"],
                "Matched payments hid cash disputes")
        options = post("/staff/dispute", dict(action="options", actor="owner"), owner)
        post("/staff/dispute", dict(action="inspect", actor="owner", run=options["run"],
                                     revision=options["revision"], date=other, start=unpaid["start"],
                                     number=unpaid["number"]), owner, 409)
        for row in page["rows"]:
            lookup = dict(action="inspect", actor="owner", run=options["run"], revision=options["revision"],
                          date=row["date"], start=row["start"], number=row["number"])
            if row["start"] == "10:00":
                require(not row["matched"] and post("/staff/dispute", lookup, owner)["flagged"] == 0,
                        "Partial refund must stay separate from cash disputes")
                continue
            case = post("/staff/dispute", lookup, owner)
            require(case["reason"] == "receipt" and case["flagged"] == 1 and not case["closed"],
                    "Cash issue without payment discrepancy inaccessible")
            closed = post("/staff/dispute", dict(lookup, action="close", decision="reconciled",
                                                 stamp=case["stamp"]), owner)
            require(closed["closed"] and closed["resolution"]["sequence"] == 1, "Cash decision missing")
        require(post("/report", batch, finance) == page, "Decisions modified the receipt report")
        week = post("/report", dict(batch, date=None), peer)
        require(len(week["rows"]) == 4 and len(page["rows"]) == 3 and week["total"] == page["total"],
                "Unpaid record changed totals")
        summary = dict(actor="owner", discrepancySummary=True, completeSummary=True)
        deputy = login(1)
        for date in (day, None, other, week["days"][0]):
            original = post("/report", dict(summary, date=date), owner)
            totals = dict(documents=5, confirmed=2, pending=0, unknown=1, declined=0, flagged=2)
            if date not in (day, None):
                totals = dict.fromkeys(totals, 0)
            for identity in (owner, deputy):
                combined = post("/report", dict(summary, date=date, includeCash=True), identity)
                require(combined == dict(original, cash=totals), "Cash changed payment counts or exposed details")
                cases = dict(records=3, unreviewed=1, reopened=0, closed=2) if date in (day, None) else dict.fromkeys(
                    ("records", "unreviewed", "reopened", "closed"), 0)
                require(post("/report", dict(summary, date=date, includeCash=True, includeDecisions=True), identity)
                        == dict(combined, decisions=cases), "Missing receipt-only case or wrong day")
        decisions = dict(summary, includeCash=True, includeDecisions=True)
        for identity in (None, finance, peer, login(2), login(4)):
            post("/report", decisions, identity, 403)
        post("/report", dict(actor="finance", includeDecisions=True), finance, 403)
        for extra in (dict(includeCash=False), dict(tenant=2), dict(venue=2), dict(after=""), dict(start="10:00")):
            post("/report", dict(decisions, **extra), owner, 400)
        request = dict(summary, includeCash=True)
        for identity in (None, finance, peer, login(2), login(4)):
            post("/report", request, identity, 403)
        post("/report", dict(actor="finance", includeCash=True), finance, 403)
        for extra in (dict(completeSummary=False), dict(discrepancySummary=False), dict(tenant=2), dict(venue=2),
                      dict(after=""), dict(date=day, start="10:00")):
            post("/report", dict(request, **extra), owner, 400)
        for index, row in enumerate([*rows, unpaid]):
            query = dict(actor="finance", date=row["date"], start=row["start"], cashNumber=row["number"])
            result = post("/report", query, finance)
            require(result == post("/report", query, peer) and set(result) == {
                "actor", "date", "start", "number", "price", "payment", "matched", "total", "documents"}
                and all(result[k] == row[k] for k in ("date", "start", "number", "price", "payment", "matched")),
                "Wrong cash row or additional fields")
            expected = {
                "10:00": [(120000, "confirmed", None), (35001, "confirmed", None), (15000, "unknown", None)],
                "11:00": [(120000, "pending", "mismatch")],
                "14:00": [(45000, "declined", "conflict")],
                "12:00": [],
            }[row["start"]]
            require(result["documents"] == [
                dict(kind="refund" if i else "sale", amount=a, status=s, reason=r)
                for i, (a, s, r) in enumerate(expected)], "Sale and refund status changed")
            has_parts = row["start"] == "10:00"
            refund = dict(status="verified", reserved=0, returned=50001 if has_parts else 0,
                          remainder=row["price"] - (50001 if has_parts else 0),
                          pending=0, unknown=0, confirmed=2 if has_parts else 0, declined=0) if expected else dict(status="none")
            for principal in (finance, peer):
                require(post("/report", dict(query, includeRefunds=True), principal) == dict(result, refund=refund),
                        "Refund ledger must remain independent of receipt confirmations")
            require(result["total"] == dict(sale=expected[0][0] if expected else 0,
                    refunds=50001 if has_parts else 0, verifiedSale=120000 if has_parts else 0,
                    verifiedRefunds=35001 if has_parts else 0), "Cash totals differ")
            counts = dict(confirmed=2 if has_parts else 0, pending=0, unknown=int(has_parts),
                          declined=0, flagged=int(row["start"] in ("11:00", "14:00")))
            reviewed = dict(row, cash=dict(result["total"], **counts))
            require(week["rows"][index] == reviewed, "Weekly review differs from detail")
            hourly = post("/report", dict(batch, date=row["date"], start=row["start"]), peer)
            require(hourly["rows"] == [reviewed] and hourly["total"] == reviewed["cash"], "Wrong hour")
        for denied in (None, owner, login(2), login(4)):
            post("/report", batch, denied, 403)
            post("/report", query, denied, 403)
        post("/report", dict(query, actor="owner"), owner, 403)
        post("/report", dict(batch, actor="owner"), owner, 403)
        for extra in (dict(tenant=2), dict(venue=2), dict(after="bad"), dict(discrepanciesOnly=True),
                      dict(cashNumber="MG-0001", start="10:00"), dict(issueNumber="MG-0001"), dict(action="confirm")):
            post("/report", dict(batch, **extra), finance, 400)
        for extra in (dict(date=None), dict(start=None), dict(cashNumber="MG-1"), dict(venue=2),
                      dict(discrepanciesOnly=True), dict(after=""), dict(action="confirm")):
            post("/report", dict(query, **extra), finance, 400)
        post("/report", dict(query, start="09:00"), finance, 409)
        details = dict(query, includeRefunds=True)
        for principal in (None, owner, login(2), login(4)):
            post("/report", details, principal, 403)
        post("/report", dict(details, actor="owner"), owner, 403)
        for extra in (dict(cashNumber=None), dict(after=""), dict(tenant=2), dict(venue=2),
                      dict(cashReview=True), dict(amount=1), dict(action="confirm")):
            post("/report", dict(details, **extra), finance, 400)
        post("/report", dict(details, start="09:00"), finance, 409)

    run(folder, clean, verify)
    require(before == evidence(folder, clean, TABLES), "Report changed stored evidence")
    def revoke(port, key):
        post, login = staff_client(Club(port, key), credentials(folder.with_suffix(".txt")))
        finance, peer = login(6), login(7)
        row = post("/report", dict(actor="finance", date=day), finance)["rows"][0]
        request = dict(actor="finance", date=day, start=row["start"], cashNumber=row["number"])
        original = post("/report", request, finance)
        review = dict(actor="finance", cashReview=True)
        previous = post("/report", review, finance)
        search = dict(review, cashFilter="issues", after="")
        found = post("/report", search, finance)
        require(found["rows"] == [r for r in previous["rows"] if r["cash"]["unknown"] or r["cash"]["flagged"]]
                and found["total"] == previous["total"] and found["cashFilter"] == "issues", "Wrong cash search")
        owner, deputy = login(0), login(1)
        summary = dict(actor="owner", discrepancySummary=True, completeSummary=True, includeCash=True)
        saved = post("/report", summary, deputy)
        post("/staff", dict(action="access", person=2, role="owner", revision=1, enabled=False), owner)
        post("/report", summary, deputy, 403)
        post("/report", dict(summary, includeDecisions=True), deputy, 403)
        require(post("/report", summary, owner) == saved, "Active owner lost cash totals")
        post("/staff", dict(action="access", person=7, role="finance", revision=1, enabled=False), login(0))
        post("/report", request, finance, 403)
        post("/report", dict(request, includeRefunds=True), finance, 403)
        require(post("/report", dict(request, includeRefunds=True), peer)["refund"]["remainder"] == 69999,
                "Revoking one finance assignment changed the other")
        post("/report", review, finance, 403)
        post("/report", search, finance, 403)
        require(post("/report", search, peer) == found, "Other finance search affected")
        require(post("/report", review, peer) == previous, "Other finance review affected")
        require(post("/report", request, peer) == original, "Other finance account affected")

    run(folder, clean, revoke)

    # The guest's receipt-only dispute is already closed. A new payment issue
    # on the very same booking must reopen it, without creating a fourth case.
    offline(folder, clean, b"""BEGIN;
        SET LOCAL club.tenant='1'; SET LOCAL club.venue='1';
        SELECT club.record_payment(tenant,venue,provider,environment,merchant,id,provider_payment,
                   gen_random_uuid(),amount,currency,'declined')
        FROM club.payment_order WHERE tenant=1 AND venue=1 AND customer='guest' AND state='confirmed';
        COMMIT;""")
    offline(folder, clean, b"ALTER FUNCTION club.finance_refunds(int,int,timestamptz,bigint,bigint) RENAME TO saved_refunds;")

    def previous(port, key):
        post, login = staff_client(Club(port, key), credentials(folder.with_suffix(".txt")))
        review = post("/report", dict(actor="owner", discrepancySummary=True, completeSummary=True,
                      includeCash=True, includeDecisions=True), login(0))
        require(review["total"]["bookingDiscrepancies"] == 2 and review["cash"]["flagged"] == 2
                and review["decisions"] == dict(records=3, unreviewed=1, reopened=1, closed=1),
                "Payment and receipt dispute counted twice")
        print("Owner decisions: new payment issue reopened a receipt-only case without double counting.", flush=True)
        finance = login(7)
        row = post("/report", dict(actor="finance", date=day), finance)["rows"][0]
        request = dict(actor="finance", date=day, start=row["start"], cashNumber=row["number"])
        original = post("/report", request, finance)
        require(post("/report", dict(request, includeRefunds=True), finance)
                == dict(original, refund=dict(status="unsupported")), "Earlier club lost its receipts")

    run(folder, clean, previous)
    print("Refund record: full totals, unpaid booking, seat, 2 finance accounts, revoke and earlier club OK.", flush=True)

    # Reproduce an earlier installation on this temporary fixture only.
    offline(folder, clean, b"""ALTER FUNCTION club.finance_cash(int,int,timestamptz,bigint,bigint) RENAME TO saved_cash;
        ALTER FUNCTION club.finance_cash_page(int,int,timestamptz,timestamptz,bigint,bigint) RENAME TO saved_page;
        ALTER FUNCTION club.owner_cash_review(int,int,timestamptz,timestamptz) RENAME TO saved_summary;""")

    def legacy(port, key):
        post, login = staff_client(Club(port, key), credentials(folder.with_suffix(".txt")))
        peer, owner = login(7), login(0)
        summary = dict(actor="owner", discrepancySummary=True, completeSummary=True)
        original = post("/report", summary, owner)
        require("cash" not in original and post("/report", dict(summary, includeCash=True), owner) == original,
                "Legacy summary fabricated cash counts")
        row = post("/report", dict(actor="finance", date=day), peer)["rows"][0]
        request = dict(actor="finance", date=day, start=row["start"], cashNumber=row["number"])
        require(post("/report", request, peer, 409) == {"error": "unsupported"}, "Legacy cash status fabricated")

        for request in (dict(actor="finance", cashReview=True), dict(actor="finance", cashReview=True, after=""),
                        dict(actor="finance", cashReview=True, after="", cashFilter="issues")):
            require(post("/report", request, peer, 409) == {"error": "unsupported"}, "Empty legacy review")

    run(folder, clean, legacy)
    print("Owner cash: 2 owners, 5 documents, disjoint counts, day, week, empty, legacy and D2 revocation OK.")
    print("Cash review: 5 documents, 2 flagged despite matched payments, 1 unknown, hour/day/week, D2 scope OK.")
    print("Cash receipts: two finance accounts, revocation, legacy club, booking, seat, unpaid, two partial returns, "
          "replay, isolation, rollback, conflicts and 19 unchanged tables OK.")


def previous_refund_functions():
    """Reconstruct only the three trusted bodies from 0ef8f37 for a new test installation."""
    from upgrade_local_club import SQL, report_definition

    source = (SQL / "refunds.sql").read_text(encoding="utf-8")
    changes = {
        "reserve_refund": [
            ("    IF club.refund_ledger_ok(t,v,p_order,NULL) IS NOT TRUE THEN RETURN; END IF;\n", ""),
        ],
        "resolve_refund": [
            ("        IF part.state IN ('pending','unknown') AND club.refund_ledger_ok(t,v,p_order,p_request) IS NOT TRUE\n"
             "        THEN RETURN 'denied'; END IF;\n", ""),
        ],
        "lock_payment": [
            ("DECLARE\n    locked_order uuid;\nBEGIN\n    SELECT id INTO locked_order", "BEGIN\n    PERFORM"),
            (" AND club.refund_ledger_ok(t,v,locked_order,NULL)", ""),
        ],
    }
    for name, edits in changes.items():
        body = report_definition(source, name, paged=True)
        for current, previous in edits:
            require(body.count(current) == 1, "Unknown refund definition")
            body = body.replace(current, previous)
        yield f"CREATE OR REPLACE FUNCTION club.{name}(" + body


def check_refund_details(folder, clean, codes, day, *, disputed):
    before = evidence(folder, clean, TABLES)

    def verify(port, key):
        post, login = staff_client(Club(port, key), codes)
        principal = login(6)
        report = post("/report", dict(actor="finance", date=day), principal)
        expected = {
            "10:00": dict(status="events") if disputed else dict(status="verified", reserved=0,
                         returned=50001, remainder=69999, pending=0, unknown=0, confirmed=2, declined=0),
            "11:00": dict(status="payment") if disputed else dict(status="verified", reserved=300,
                         returned=0, remainder=119700, pending=1, unknown=1, confirmed=0, declined=1),
            "14:00": dict(status="balance"),
        }
        require([r["start"] for r in report["rows"]] == list(expected), "Wrong report scope after refund copy")
        for row in report["rows"]:
            query = dict(actor="finance", date=day, start=row["start"], cashNumber=row["number"])
            cash = post("/report", query, principal)
            detail = post("/report", dict(query, includeRefunds=True), principal)
            require(detail == dict(cash, refund=expected[row["start"]]),
                    "Incorrect refund detail after copy at " + row["start"])

    run(folder, clean, verify)
    require(evidence(folder, clean, TABLES) == before, "Refund detail reads changed records")


def check_refund_totals(target, clean, version, codes, day):
    """Exercise the reader on the updated temporary fixture, after validating the copier."""
    import subprocess
    import sys
    from check_club_upgrade import snapshot
    from club_state import installation
    from inspect_refunds import Totals, inspect_refunds, report
    from run_local_club import ROOT

    offline(target, clean, b"""BEGIN;
        SET LOCAL club.tenant='1'; SET LOCAL club.venue='1';
        DO $pending$
        DECLARE ord club.payment_order%ROWTYPE; part uuid; value int;
        BEGIN
            SELECT * INTO STRICT ord FROM club.payment_order
                WHERE (tenant,venue,kind,customer,state)=(1,1,'booking','guest','confirmed');
            FOREACH value IN ARRAY ARRAY[100,200,300] LOOP
                part := gen_random_uuid();
                IF (SELECT decision FROM club.reserve_refund(1,1,ord.id,part,value)) IS DISTINCT FROM 'pending'
                THEN RAISE EXCEPTION 'Missing reservation'; END IF;
                IF value>100 THEN
                    PERFORM club.resolve_refund(1,1,ord.id,part,value,ord.provider,ord.environment,ord.merchant,
                        ord.provider_payment,ord.currency,gen_random_uuid(),CASE value WHEN 200 THEN 'unknown' ELSE 'declined' END);
                END IF;
            END LOOP;
        END $pending$;
        UPDATE club.payment_order SET returned=1 WHERE (tenant,venue,kind)=(1,1,'seat');
        INSERT INTO club.entry(tenant,venue,id,customer,court,coach,starts,ends,price,status,provider,payment,version)
            SELECT s.t,s.v,e.id,e.customer,e.court,false,e.starts,e.ends,e.price,'cancelled',e.provider,e.payment,e.version
            FROM club.entry e CROSS JOIN (VALUES(1,2),(2,1)) s(t,v)
            WHERE (e.tenant,e.venue,e.customer,e.payment)=(1,1,'player','paid');
        INSERT INTO club.payment_order(tenant,venue,id,kind,entry_id,item_id,customer,request_id,revision,amount,provider,held)
            SELECT s.t,s.v,o.id,o.kind,o.entry_id,o.item_id,o.customer,o.request_id,o.revision,o.amount,o.provider,99
            FROM club.payment_order o CROSS JOIN (VALUES(1,2),(2,1)) s(t,v)
            WHERE (o.tenant,o.venue,o.kind,o.customer)=(1,1,'booking','player');
        INSERT INTO club.refund_part(tenant,venue,order_id,request_id,amount)
            SELECT tenant,venue,id,request_id,99 FROM club.payment_order WHERE held=99;
        COMMIT;""")
    saved = snapshot(target)
    mixed = Totals(3, 2, 1, 0, 0, 5, 1, 1, 2, 1, 240000, 300, 50001, 189699)
    require(inspect_refunds(target) == mixed, "Unexpected refund totals or sibling disclosure")
    command = [sys.executable, "-X", "utf8", ROOT / "scripts/inspect_refunds.py", "--state-dir", target]
    with installation(target, None, ROOT):
        busy = subprocess.run(command, capture_output=True, env=clean, timeout=60)
        require(busy.returncode == 1 and not busy.stdout and busy.stderr.decode().startswith("Сверка не завершена."),
                "Busy installation must refuse inspection without figures")
    result = subprocess.run(command, capture_output=True, env=clean, timeout=60, check=True)
    require(not result.stderr and result.stdout.decode().splitlines() == report(mixed).splitlines(),
            "Refund command returned extra information")
    require(snapshot(target) == saved, "Read-only inspection changed the stopped club")
    check_refund_details(target, clean, codes, day, disputed=False)
    offline(target, clean, b"""BEGIN;
        UPDATE club.refund_event SET amount=amount+1 WHERE (tenant,venue,outcome)=(1,1,'confirmed');
        UPDATE club.payment_order SET disputed=true WHERE (tenant,venue,customer,kind)=(1,1,'guest','booking');
        COMMIT;""")
    require(inspect_refunds(target) == Totals(3, 0, 1, 1, 1, 5, 1, 1, 2, 1, 0, 0, 0, 0),
            "Included money from unverified orders")
    require(not list(target.parent.glob(".migo-refunds-*")), "Refund reader left a copy")
    check_refund_details(target, clean, codes, day, disputed=True)
    print(f"Refund detail {version}: verified payments, pending and unknown reserves, 3 reasons without amounts.",
          flush=True)
    print(f"Refund reader {version}: 5 parts, 3 independent reasons, 2 sibling sites ignored, original intact.", flush=True)


def refund_copy(version):
    from check_cash_copy import RETURNS
    from check_club_upgrade import snapshot
    from check_owner_summary_copy import refuse
    from club_state import reopen
    from inspect_refunds import Totals, inspect_refunds
    from upgrade_local_club import RefundCopyRefused, RefundReportCopyRefused, upgrade

    clean = clean_environment()
    with TemporaryDirectory(prefix="migo-refund-balance-") as tmp:
        source = Path(tmp).resolve() / "previous"
        target = source.parent / "checked"
        day, _ = prepare_issue_orders(source, clean, version)
        codes = credentials(source.with_suffix(".txt"))
        require(inspect_refunds(source) == Totals(*([0] * 14)), "Purchases alone must not count as returns")
        prior = "\n".join(previous_refund_functions())
        offline(source, clean, ("BEGIN;\n" + prior +
                "\nDROP FUNCTION club.finance_refunds(int,int,timestamptz,bigint,bigint);" +
                "\nDROP FUNCTION club.order_refunds(int,int,text,uuid,uuid);" +
                "\nDROP FUNCTION club.refund_ledger_ok(int,int,uuid,uuid);\nCOMMIT;").encode("utf-8"))
        offline(source, clean, RETURNS)
        details = dict(refund_report_format=version)
        refuse(source, details, failure=RefundReportCopyRefused)
        # Compare the same 700.00 request before and after the change. The two
        # recorded returns leave 699.99. All experiments roll back.
        compare = b"""BEGIN;
            SET LOCAL club.tenant='1'; SET LOCAL club.venue='1';
            SELECT set_config('probe.order',id::text,true) FROM club.payment_order
                WHERE (tenant,venue,kind,customer,returned)=(1,1,'booking','player',50001);
            SET LOCAL ROLE club_refund_probe;
            SELECT decision AS verdict FROM club.reserve_refund(1,1,current_setting('probe.order')::uuid,gen_random_uuid(),70000);
            RESET ROLE;
            SAVEPOINT sample;
            UPDATE club.payment_order SET returned=0 WHERE (tenant,venue,id)=(1,1,current_setting('probe.order')::uuid);
            SET LOCAL ROLE club_refund_probe;
            SELECT decision AS verdict FROM club.reserve_refund(1,1,current_setting('probe.order')::uuid,gen_random_uuid(),70000);
            ROLLBACK TO sample;
            SET LOCAL ROLE club_refund_probe;
            SELECT decision AS verdict FROM club.reserve_refund(1,1,current_setting('probe.order')::uuid,gen_random_uuid(),69999);
            ROLLBACK;"""

        def attempts(folder):
            return re.findall(rb'verdict = "(\w+)"', offline(folder, clean, compare))

        require(attempts(source) == [b"exceeds", b"pending", b"pending"], "Earlier ledger did not reproduce")
        flags = dict(refund_format=version)
        offline(source, clean, b"REVOKE EXECUTE ON FUNCTION club.reserve_refund(int,int,uuid,uuid,bigint) FROM club_refund_probe;")
        refuse(source, flags, failure=RefundCopyRefused)
        offline(source, clean, b"GRANT EXECUTE ON FUNCTION club.reserve_refund(int,int,uuid,uuid,bigint) TO club_refund_probe;")
        before = evidence(source, clean, TABLES)
        frozen = snapshot(source)
        expected = Totals(1, 1, 0, 0, 0, 2, 0, 0, 2, 0, 120000, 0, 50001, 69999)
        require(inspect_refunds(source) == expected, "Failed to read the old ledger")
        require(upgrade(source, target, **flags) == version and reopen(target) == reopen(source),
                "Unexpected refund installation change")
        require(inspect_refunds(target) == expected, "Refund report changed after upgrade")
        require(attempts(target) == [b"exceeds", b"denied", b"pending"], "Incorrect available amount after copy")
        require(evidence(target, clean, TABLES) == before, "Refund copy changed existing rows")
        refuse(target, flags, failure=RefundCopyRefused)
        final = source.parent / "details"
        checked = snapshot(target)
        require(upgrade(target, final, **details) == version and reopen(final) == reopen(source),
                "Unexpected refund detail installation change")
        require(snapshot(target) == checked, "Intermediate club changed")
        require(evidence(final, clean, TABLES) == before, "Refund detail copy changed records")
        refuse(final, details, failure=RefundReportCopyRefused)
        check_refund_totals(final, clean, version, codes, day)
        require(snapshot(source) == frozen, "Original refund source changed")
        print(f"Refund copy {version}: reproduced drift, exact remainder allowed, {len(before)} tables and source intact.",
              flush=True)


if __name__ == "__main__":
    with TemporaryDirectory(prefix="migo-cash-") as tmp:
        check(Path(tmp).resolve() / "club", clean_environment())
    for version in (3, 5):
        refund_copy(version)
