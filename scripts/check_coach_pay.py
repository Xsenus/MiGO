"""Independent expectations for a disposable staff club, after the tariff checks."""
from concurrent.futures import ThreadPoolExecutor
from datetime import date, timedelta
from threading import Barrier
from uuid import uuid4

from check_local_club import choice, command, require


def check_coach_pay(post, first, second, player, days, roster, fixture):
    def pay(body, who=first, expected=200):
        return post("/coach-pay", dict(actor="owner", **body), who, expected)

    day = days[3]
    read = dict(action="read", day=day)
    initial = pay(read)
    partition = initial["coachPayPartition"]
    peer_partition = pay(read, second)["coachPayPartition"]
    require(partition and peer_partition and partition != peer_partition, "Two owners share a coach pay slot")

    def reference(operation, lookup=None):
        source = "sequence" if "sequence" in operation else "revision"
        return dict(action="lookup", lookup=lookup or operation["action"], run=player.run,
                    key=operation["key"], **{source: operation[source]})

    def verify(operation, version, who=first, *, lookup=None):
        query = reference(operation, lookup)
        expected = dict(run=player.run, coachPayPartition=partition if who is first else peer_partition,
                        lookup=query["lookup"], key=query["key"], saved=version)
        require(pay(query, who) == expected, "Coach receipt missing, foreign, or exceeded the reference")

    require(initial["revision"] == 0 and initial["preview"] == {"rows": [], "total": 0, "recorded": 0},
            "Pay enabled by default")
    pay(dict(read, tenant=2), expected=400)
    pay(dict(read, venue=2), expected=400)
    pay(dict(read, terms={}), expected=400)
    terms = dict(lesson=dict(kind="percent", value=3750))
    standard = {"action": "set", "from": day, "key": str(uuid4()), "run": player.run,
                "terms": terms, "revision": 0}
    pay(dict(standard, coachId=3), expected=400)
    pay(dict(standard, coachId=99), expected=400)
    pay(dict(standard, terms=dict(terms, trigger="unknown")), expected=400)
    pay(dict(standard, terms=dict(lesson=dict(kind="percent", value=10001))), expected=400)
    pay(dict(standard, run=str(uuid4())), expected=409)
    verify(standard, None)
    require(pay(read) == initial, "Checking a new rule published it")
    require(pay(standard)["saved"] == 1, "Missing first rule")
    verify(standard, 1)
    verify(standard, None, second)
    rule_check = reference(standard)
    pay(dict(standard, lookup="set"), expected=400)
    for fields in (dict(amount=0), dict(coachId=5), dict(sequence=0), dict(revision=1),
                   dict(lookup="stop"), dict(lookup="other"), dict(tenant=2), dict(venue=2)):
        pay(dict(rule_check, **fields), expected=400)
    pay(dict(rule_check, run=str(uuid4())), expected=409)
    pay(standard, second, 409)
    pay(dict(standard, coachId=5), expected=400)

    # The same total must not hide a changed coach, court or fee split.
    band = {"from": day, "through": day, "days": list(range(1, 8)), "start": 10, "end": 12,
            "court": 2, "price": 149999, "coach": 50001}
    tariff = dict(actor="owner", action="add", revision=5, run=player.run, key=str(uuid4()), band=band)
    added = post("/tariffs", tariff, first)
    row = player.write("player", command("book", coachId=5,
                       **choice(player.read("player"), day, "10:00", 1, True)))
    require(pay(read)["preview"]["rows"][0]["estimate"] ==
            dict(ruleRevision=1, fee=80000, reason="awaiting_payment", amount=None), "Unpaid lesson accrued")
    row = player.write("player", command("pay", row, provider="local"))
    require(pay(read)["preview"]["rows"][0]["estimate"]["reason"] == "awaiting_attendance",
            "Paid only incorrectly triggered the default")
    row = player.write("player", command("move", row, coachId=6,
                       **choice(player.read("player"), day, "11:00", 2, True)))
    post("/tariffs", dict(tariff, action="reprice", revision=6, key=str(uuid4()), id=added["history"][0]["id"],
                         band=dict(band, price=100000, coach=100000)), first)
    changed = dict(lesson=dict(kind="percent", value=5000), trigger="paid",
                   cancellation=dict(kind="fixed", value=15300), noShow=dict(kind="fixed", value=3700))
    personal = dict(standard, key=str(uuid4()), revision=1, coachId=6, terms=changed)
    require(pay(personal, second)["saved"] == 2, "Personal terms were not saved")
    require(pay(standard)["saved"] == 1, "Old request replay reconfigured the club")
    actual = pay(read)
    require([h["author"] for h in actual["history"]] == [roster[1][2], roster[0][2]], "Wrong rule author")
    require(actual["preview"] == {"rows": [dict(id=row["id"], number=row["number"], coachId=6,
            version=3, status="confirmed", posted=None, canRecord=False, noShowAmount=None,
            payment="paid", start="11:00", court=2, quoteVersion=3, tariffRevision=6,
            estimate=dict(ruleRevision=2, fee=50001, reason="lesson", amount=25001))], "total": 25001, "recorded": 0},
            "Latest quote is not the price of the moved lesson")
    attempt = dict(action="record", day=day, run=player.run, entry=row["id"], key=str(uuid4()),
                   version=3, revision=2, sequence=0, amount=25001)
    pay(attempt, expected=409)
    pay(dict(attempt, action="record_no_show", amount=3700), expected=409)
    journal = dict(action="journal", entry=row["id"])
    require(not pay(journal)["journal"], "Future lesson was posted")
    require(not pay(dict(read, day=days[2]))["effective"], "Rule active before effective date")
    require(pay(dict(read, before=2))["history"] == actual["history"][1:], "Rule cursor lost old version")
    row = player.write("player", command("cancel", row))
    cancelled = pay(read)["preview"]
    require(cancelled["total"] == 15300 and cancelled["rows"][0]["estimate"] ==
            dict(ruleRevision=2, fee=50001, reason="cancelled", amount=15300), "Cancellation reused lesson terms")
    record = dict(attempt, version=4, amount=15300)
    pay(dict(record, amount=25001), expected=409)
    pay(dict(record, entry=str(uuid4())), expected=403)
    # A fresh key cannot move a posting to another day. A used key is bound to the exact day.
    other_day = dict(record, day=days[4])
    pay(dict(other_day, key=str(uuid4())), expected=403)
    require(not pay(journal)["journal"], "Wrong day created an accrual")
    verify(record, None)
    require(not pay(journal)["journal"], "Checking a new posting created a row")
    require(pay(record)["saved"] == pay(record)["saved"] == 1, "Duplicate base")
    verify(record, 1)
    verify(record, None, second)
    pay(reference(record, "record_no_show"), expected=400)
    pay(other_day, expected=400)
    pay(dict(record, key=str(uuid4())), second, 409)
    original, = pay(journal)["journal"]
    require(original["reason"] == "cancelled" and original["author"] == roster[0][2]
            and original["ruleRevision"] == 2 and original["terms"] == changed
            and original["fee"] == 50001 and original["quoteVersion"] == 3
            and original["version"] == 4 and original["delta"] == original["amount"] == 15300,
            "Missing original evidence")

    barrier = Barrier(2)

    def stop(who):
        barrier.wait(timeout=10)
        return pay({k: v for k, v in dict(personal, action="stop", key=str(uuid4()), revision=2).items()
                    if k != "terms"}, who, (200, 409))

    with ThreadPoolExecutor(max_workers=2) as pool:
        race = list(pool.map(stop, [first, second]))
    require(sum(r.get("saved") == 3 for r in race) == 1 and sum(r.get("error") == "stale" for r in race) == 1,
            "Competing owners both changed the same version")
    current = pay(read)
    require(current["preview"]["rows"][0]["estimate"] ==
            dict(ruleRevision=1, fee=50001, reason="cancelled", amount=None) and
            current["history"][1:] == actual["history"], "Stopping a personal rule rewrote history")
    require(pay(record)["saved"] == 1 and current["preview"]["recorded"] == 15300,
            "Rule change rewrote posted amount")
    correction = dict(record, key=str(uuid4()), revision=3, action="correct", sequence=1,
                      amount=12500, reason="rate_error")
    pay(dict(correction, reason="void"), expected=400)
    pay(dict(correction, amount=15300), expected=400)
    require(pay(correction, second)["saved"] == pay(correction, second)["saved"] == 2, "Duplicate correction")
    pay(dict(correction, amount=12000), second, 400)
    pay(correction, first, 409)
    latest, unchanged = pay(journal)["journal"]
    require(unchanged == original and latest["delta"] == -2800 and latest["amount"] == 12500
            and latest["author"] == roster[1][2] and latest["terms"] == changed
            and latest["ruleRevision"] == 2 and pay(read)["preview"]["recorded"] == 12500
            and pay(dict(journal, before=2))["journal"] == [original], "Correction lost the original rule")
    void = dict(correction, sequence=2, key=str(uuid4()), amount=0, reason="void")
    require(pay(void)["saved"] == 3, "Void not recorded")
    saved = pay(journal)
    verify(record, 1)
    verify(correction, 2, second)
    verify(correction, None)
    verify(void, 3, lookup="void")
    pay(reference(void), expected=400)
    pay(reference(correction, "void"), second, 400)
    pay(dict(reference(correction), sequence=2), second, 400)
    require(pay(journal) == saved, "A lookup rewrote the posting or correction")
    require(sum(line["delta"] for line in pay(journal)["journal"]) == pay(read)["preview"]["recorded"] == 0,
            "Accrual journal did not balance")
    print("Coach pay: D2, two owners, move, reprice, cancellation, correction, void, history and replay OK.")

    fixture("past-lessons")
    yesterday = (date.fromisoformat(initial["today"]) - timedelta(days=1)).isoformat()
    report = dict(read, day=yesterday)
    past = pay(report)
    pending, = [r for r in past["preview"]["rows"] if r["start"] == "11:00"]
    rows = {r["coachId"]: r for r in past["preview"]["rows"] if r["start"] == "10:00"}
    require(past["revision"] == 4 and len(rows) == 2 and len(past["preview"]["rows"]) == 3
            and past["preview"]["total"] == 30000 and
            past["preview"]["recorded"] == 0, "Inferred absence or missed attendance")
    require(rows[5]["canRecord"] and rows[5]["noShowAmount"] is None and not rows[6]["canRecord"]
            and rows[6]["noShowAmount"] == 3700 and rows[6]["estimate"]["reason"] == "awaiting_attendance",
            "The two outcomes are not independent")
    for coach, action, amount in ((5, "record", 30000), (6, "record_no_show", 3700)):
        confirm = dict(attempt, day=yesterday, version=rows[coach]["version"], entry=rows[coach]["id"],
                       key=str(uuid4()), revision=4, action=action, amount=amount)
        pay(dict(confirm, action="record" if coach == 6 else "record_no_show"), expected=409)
        require(pay(confirm)["saved"] == pay(confirm)["saved"] == 1, "Posting replay")
        verify(confirm, 1)
        proof, = pay(dict(journal, entry=confirm["entry"]))["journal"]
        require(proof["reason"] == ("lesson" if coach == 5 else "no_show") and proof["amount"] == amount,
                "Posted the wrong outcome")
    final = pay(report)["preview"]
    require(final["total"] == final["recorded"] == 33700, "Attendance and no-show do not reconcile")
    print("Coach pay outcomes: 30000 for paid attendance, 3700 only after explicit no-show, 33700 total OK.")
    require(pending["noShowAmount"] == 3700 and pending["version"] == 2, "Invalid lesson for pending attendance")
    stale = dict(attempt, day=yesterday, entry=pending["id"], key=str(uuid4()), revision=4,
                 version=pending["version"], action="record_no_show", amount=pending["noShowAmount"])
    fixture("pending-attendance", lambda: pay(stale, expected=409))
    require(not pay(dict(journal, entry=pending["id"]))["journal"], "Stale no-show posted")
    attended, = [r for r in pay(report)["preview"]["rows"] if r["id"] == pending["id"]]
    require(attended["status"] == "attended" and attended["version"] == 3 and attended["noShowAmount"] is None
            and attended["estimate"]["amount"] == 30000, "Attendance not visible after commit")
    lawful = dict(stale, action="record", version=3, amount=30000, key=str(uuid4()))
    require(pay(lawful)["saved"] == 1 and pay(report)["preview"]["recorded"] == 63700, "Lost lawful posting")
    print("Coach pay race: pending attendance blocked owner, stale no-show rejected, version 3 posted once OK.")
    equal_total(post, first, player, days)
    # A stop is dated. It must not delete an already scheduled later rule.
    next_day = days[5]
    future = dict(standard, revision=4, key=str(uuid4()), **{"from": next_day})
    require(pay(future)["saved"] == 5, "Missing planned restart")
    stop_all = dict(action="stop", key=str(uuid4()), revision=5, run=player.run, **{"from": day})
    require(pay(stop_all)["saved"] == 6, "Missing general stop")
    verify(stop_all, 6)
    verify(standard, 1)
    verify(personal, 2, second)
    print("Coach receipts: two owners, set, stop, record, no-show, correction and void read without replay.")
    require(all(r["terms"] is None for r in pay(read)["effective"]), "Rule survived same-day stop")
    resumed, = [r for r in pay(dict(read, day=next_day))["effective"] if r["coachId"] is None]
    require(resumed["revision"] == 5 and resumed["terms"]["lesson"] == terms["lesson"], "Planned rule lost")
    require(pay(dict(future, revision=6, key=str(uuid4()), terms=changed))["saved"] == 7, "Replacement failed")
    latest, = [r for r in pay(dict(read, day=next_day))["effective"] if r["coachId"] is None]
    require(latest["revision"] == 7 and latest["terms"] == changed, "Wrong same-day revision")
    print("Coach pay calendar: general stop, scheduled restart and latest same-day revision OK.")

    # Both owners see the same version of yesterday's attended lesson. Only one
    # correction can win. Its original evidence must survive today's new rule.
    gate = Barrier(2)
    owners = (first, second)
    proposals = [dict(lawful, action="correct", sequence=1, revision=7, amount=value,
                      reason="rate_error", key=str(uuid4())) for value in (12500, 14200)]

    def adjust(index):
        gate.wait(timeout=10)
        return pay(proposals[index], owners[index], (200, 409))

    with ThreadPoolExecutor(max_workers=2) as pool:
        results = list(pool.map(adjust, range(2)))
    winner, = [i for i, result in enumerate(results) if result.get("saved") == 2]
    require(results[1-winner].get("error") == "stale", "Overlapping correction was not rejected")
    require(pay(proposals[winner], owners[winner])["saved"] == 2, "Winner replay wrote another correction")
    pay(proposals[1-winner], owners[1-winner], 409)
    changed, prior = pay(dict(journal, entry=pending["id"]))["journal"]
    amount = proposals[winner]["amount"]
    require(prior["sequence"] == 1 and prior["amount"] == 30000 and changed["sequence"] == 2
            and changed["amount"] == amount and changed["delta"] == amount - 30000
            and changed["author"] == roster[winner][2] and changed["ruleRevision"] == prior["ruleRevision"] == 4
            and changed["terms"] == prior["terms"] and changed["quoteVersion"] == prior["quoteVersion"]
            and pay(report)["preview"]["recorded"] == 33700 + amount, "Correction race lost evidence or balance")
    print("Coach pay corrections: wrong day refused, one winner, one stale, exact replay and two versions OK.")

    # The statement uses lesson dates, the latest posting and the original evidence,
    # even when the policy no longer applies. Do not mix in yesterday's day boundary.
    query = dict(action="statement", run=player.run, day=days[5], **{"from": yesterday})
    data = pay(query)["report"]
    lines = data["rows"]
    require(data["from"] == yesterday and data["through"] == days[5] and data["coachId"] is None,
            "Wrong period")
    require(len([line for line in lines if line["date"] == yesterday]) == 3, "Missing past lessons")
    actual = [line for line in lines if line["date"] == yesterday and line["start"] == "11:00"]
    require(len(actual) == 1 and actual[0]["sequence"] == 2 and actual[0]["original"] == 30000
            and actual[0]["delta"] == amount-30000 and actual[0]["recorded"] == amount
            and actual[0]["ruleRevision"] == 4 and actual[0]["coachId"] == 6,
            "Correction was counted twice or the rule was replaced")
    void, = [line for line in lines if line["reason"] == "void"]
    require(void["sequence"] == 3 and void["recorded"] == 0 and void["original"] == 15300
            and void["delta"] == -15300 and void["fee"] == 50001 and void["ruleRevision"] == 2,
            "Void was dropped or valued at a later rate")
    total = data["total"]
    require(total["recorded"] == 33700+amount and total["original"] == 79000
            and total["original"]+total["delta"] == total["recorded"] and total["posted"] == 4
            and total["voided"] == 1 and total["unposted"] == len(lines)-4, "Unbalanced statement")
    pending_rows = [line for line in lines if line["sequence"] is None]
    require(pending_rows and all(line["recorded"] is None and line["delta"] is None for line in pending_rows),
            "Unposted rows shown as zero")
    require(any(line["fee"] == 0 and line["date"] == days[5] for line in pending_rows), "Missing zero-fee lesson")
    csv = data["csv"].splitlines()
    require(len(csv) == len(lines)+1 and all(len(line.split(";")) == 13 for line in csv)
            and all(row.split(";")[3] == line["number"] and row.split(";")[-1] ==
                    ("" if line["recorded"] is None else str(line["recorded"]))
                    for row, line in zip(csv[1:], lines, strict=True)), "Statement CSV differs")
    subset = pay(dict(query, coachId=5), second)["report"]
    require(subset["total"]["recorded"] == 30000 and subset["rows"] ==
            [line for line in lines if line["coachId"] == 5], "Wrong individual statement")
    single = pay(dict(query, day=yesterday, **{"from": yesterday}), first)["report"]
    require(single["total"]["recorded"] == 33700+amount and len(single["rows"]) == 3, "One day mismatch")
    require(pay(dict(query, coachId=6))["report"]["total"]["recorded"] == 3700+amount, "Personal totals do not reconcile")
    earlier = (date.fromisoformat(yesterday)-timedelta(days=30)).isoformat()
    exact = pay(dict(query, day=yesterday, **{"from": earlier}))["report"]
    require(exact["rows"] == single["rows"], "31 day inclusive limit")
    unused = pay(dict(query, day=earlier, **{"from": earlier}))["report"]
    require(not unused["rows"] and unused["total"]["recorded"] == 0 and len(unused["csv"].splitlines()) == 1,
            "Empty report")
    for patch in (dict(day=days[0], **{"from": earlier}), {"from": days[6]}, {"from": None},
                  dict(day=None), dict(coachId=3), dict(coachId=0), dict(before=1), dict(key=str(uuid4())),
                  dict(amount=0), dict(entry=record["entry"]), dict(revision=7)):
        pay(dict(query, **patch), expected=400)
    pay(dict(query, run=str(uuid4())), expected=409)
    require(pay(query)["report"] == data, "Report changed journal")
    print("Coach statement: two coaches, date bounds, latest correction, void, zero fee, unposted and CSV OK.")


def equal_total(post, owner, player, days):
    """Same 220000 total across tariff versions. Retain the last accepted fee and trainer."""
    first, second, last = days[3:6]
    terms = {"from": first, "through": last, "days": list(range(1, 8)), "start": 15, "end": 17, "court": 2}
    settings = dict(actor="owner", run=player.run)
    revision = post("/tariffs", dict(settings, action="read"), owner)["revision"]

    def price(fee, current, rule=None):
        body = dict(settings, action="add" if rule is None else "reprice", key=str(uuid4()), revision=current,
                    band=dict(terms, price=220000-fee, coach=fee))
        if rule is not None:
            body["id"] = rule
        return post("/tariffs", body, owner)["history"][0]["id"]

    def rows(day):
        return post("/coach-pay", dict(settings, action="read", day=day), owner)["preview"]["rows"]

    def receipt(cmd, court, fee, lookup=False):
        reply = player.post("player", cmd, lookup=lookup)
        require(reply.get("receiptPrice") == dict(currency="RUB", court=court, coach=fee, total=cmd["price"]),
                "Booking receipt lost the accepted court/coach amounts")
        return reply["result"]

    rule = price(80000, revision)
    book = command("book", coachId=5, **choice(player.read("player"), first, "15:00", 2, True))
    require(book["price"] == 220000, "Initial total")
    book["expectedCourtPrice"] = 140000
    player.post("player", dict(book, expectedCourtPrice=0), statuses=(400,))
    booked = receipt(book, 140000, 80000)
    player.post("player", dict(book, expectedCourtPrice=170000), lookup=True, statuses=(400,))
    paid = player.write("player", command("pay", booked, provider="local"))
    price(50000, revision+1, rule)
    old, = [r for r in rows(first) if r["id"] == paid["id"]]
    require(old["coachId"] == 5 and old["estimate"]["fee"] == 80000
            and old["tariffRevision"] == revision+1 and old["quoteVersion"] == 1, "Repriced first trainer")
    transfer = command("move", paid, coachId=6, **choice(player.read("player"), second, "16:00", 2, True))
    stale = dict(transfer, expectedCourtPrice=140000)
    require(player.post("player", stale, statuses=(409,))["error"] == "stale", "Equal total hid a new coach fee")
    require(player.post("player", stale, lookup=True)["result"] is None, "Stale move left a receipt")
    transfer.update(key=str(uuid4()), expectedCourtPrice=170000)
    moved = receipt(transfer, 170000, 50000)
    price(120000, revision+2, rule)
    current = choice(player.read("player"), last, "16:00", 2, True)
    court = choice(player.read("player"), last, "16:00", 2)
    require(current["price"] == transfer["price"] == 220000 and court["price"] == 100000,
            "Current quote not independently verified")
    require(receipt(transfer, 170000, 50000) == moved and
            receipt(book, 140000, 80000, lookup=True) ==
            dict(id=booked["id"], number=booked["number"], version=1), "Replay lost original result")
    require(not any(r["id"] == paid["id"] for r in rows(first)), "Previous trainer retained the lesson")
    actual, = [r for r in rows(second) if r["id"] == paid["id"]]
    require(actual["coachId"] == 6 and actual["tariffRevision"] == revision+2
            and actual["quoteVersion"] == actual["version"] == 3 and actual["estimate"]["fee"] == 50000,
            "Current 120000 replaced the accepted 50000")
    plain = receipt(command("book", **court), 100000, None)
    price(0, revision+3, rule)
    free = receipt(command("book", coachId=5, **choice(player.read("player"), last, "15:00", 2, True)), 220000, 0)
    last_rows = rows(last)
    zero, = [r for r in last_rows if r["id"] == free["id"]]
    require(not any(r["id"] == plain["id"] for r in last_rows) and zero["coachId"] == 5
            and zero["estimate"]["fee"] == 0, "Zero fee confused with no coach")
    print("Coach quotes: 220000 total, fees 80000/50000/120000, two trainers, zero and no coach OK.")
    return transfer, moved, actual
