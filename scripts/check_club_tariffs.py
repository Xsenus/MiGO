"""Synthetic LocalClub pricing, authorization and reservation snapshots over loopback HTTP."""
from concurrent.futures import ThreadPoolExecutor
from datetime import date
from http.client import HTTPConnection
import json
from threading import Barrier
from uuid import uuid4

from check_local_club import Club, choice, command, find, require, slot


def check_tariffs(port, key, *, cutover=False):
    api = Club(port,key)

    def priced(actor, cmd, court, coach=None, *, lookup=False):
        reply = api.post(actor, cmd, lookup=lookup)
        require(reply.get("receiptPrice") == dict(currency="RUB", court=court, coach=coach,
                                                    total=court + (coach or 0)),
                "Missing or incorrect original court/coach price on booking receipt")
        return reply

    old = api.read("player")
    today, day, other = old["days"][:3]

    def send(body, statuses=(200,), gate=None, path="/tariffs"):
        c = HTTPConnection("127.0.0.1",port,timeout=10)
        try:
            c.connect()
            if gate:
                gate.wait(timeout=10)
            c.request("POST","/local/club"+path,json.dumps({"run":api.run, **body}),api.headers)
            r = c.getresponse()
            data = json.loads(r.read())
            require(r.status in statuses, f"{path} {body.get('action')}: HTTP {r.status} expected {statuses}")
            if r.status != 200:
                require(set(data)=={"error"}, "Tariff refusal leaked data")
            else:
                require(data["run"]==api.run, "Wrong club")
            return data
        finally:
            c.close()

    def write(rev, action="add", actor="owner", **args):
        return dict(actor=actor,revision=rev,**command(action,**args))

    def race(commands):
        gate = Barrier(len(commands))
        with ThreadPoolExecutor(len(commands)) as pool:
            return list(pool.map(lambda cmd: send(cmd,(200,409),gate),commands))

    if cutover:
        start, switch, following, last = old["days"][1:5]
        rule = {"from":start, "through":last, "days":list(range(1,8)), "court":2,
                "start":14, "end":16, "price":128000, "coach":50000}
        add = write(1,band=rule)
        saved = send(add)
        require(saved.get("tariffPartition") is None and send(dict(actor="owner",action="lookup",
                run=api.run,key=add["key"],revision=1,lookup="add"),(403,))=={"error":"denied"},
                "Shared demo cannot recover staff changes")
        rule_id = saved["rules"][0]["id"]
        before = api.read("player")
        original = command("book",**choice(before,switch,"15:00",2,True))
        stale = command("book",**choice(before,following,"15:00",2,True))
        first_reply = priced("player", original, 128000, 50000)
        first = find(first_reply["calendar"], first_reply["result"])
        require(first["price"]==178000 and saved["saved"]==2,"Initial quote")
        revised = dict(rule,price=114444,**{"from":switch})
        change = write(2,"reprice",id=rule_id,band=revised)
        split = send(change)
        require(split["saved"]==3 and len(split["rules"])==2 and split["history"][0]["previous"]==rule,
                "Cutover must keep previous terms")
        # Splitting creates a new ID for the prefix. Capture the full original fragment
        # by identity, not order or amount. A different price/coach pair may total the same.
        prefix = [r for r in split["rules"] if r["id"] != rule_id]
        require(len(prefix)==1 and prefix[0]["band"]==dict(rule,through=start) and
                {"id":rule_id,"band":revised} in split["rules"],"Wrong split identity or terms")
        current = api.read("player")
        for day_key,price in ((start,178000),(switch,164444),(following,164444),(last,164444)):
            require(slot(current,day_key,"14:00",2)["coachedPrice"]==price and
                    slot(current,day_key,"16:00",2)["coachedPrice"]==200000 and
                    slot(current,day_key,"14:00",3)["coachedPrice"]==200000,
                    "Cutover day, hour or adjacent court")
        require(api.post("player",stale,statuses=(409,))["error"]=="stale","Accepted stale coached price")
        second_cmd = command("book",**choice(current,following,"15:00",2,True))
        second_reply = priced("player", second_cmd, 114444, 50000)
        second = find(second_reply["calendar"], second_reply["result"])
        require(second["price"]==164444 and first["id"]!=second["id"],"New price not saved")
        # Page out the original addition. The audit still needs its previous terms to render v3.
        for revision in range(3,14):
            page = send(write(revision,"policy",policy=dict(adminEdit=revision%2==1,sameDay=False)))
        require([value["revision"] for value in page["history"]]==list(range(14,2,-1)) and
                page["history"][-1]==split["history"][0],"Truncated history changed the first visible event")
        query = dict(actor="owner",action="history",revision=14,historyThrough=2)
        require(send(query)["history"]==saved["history"], "Missing original addition at the page boundary")
        # A second editor publishes between owner page requests. Retain the independent
        # cutover proof's exact 15 entries including the seed and both original bookings.
        stop = send(write(14,"stop","admin",id=rule_id))
        require(stop["saved"]==15 and stop["history"][0]["actor"]=="admin", "Missing second editor")
        require(send(query,(409,))=={"error":"stale"}, "Mixed history before and after the stop")
        refreshed = send(dict(actor="owner",action="read"))
        require(refreshed["revision"]==15 and refreshed["history"]==stop["history"],
                "Refresh did not open on the colleague's latest decision")
        older = dict(query,revision=15,historyThrough=3)
        for actor in ("admin","owner"):
            result = send(dict(older,actor=actor))
            require(result==dict(run=api.run,actor=actor,revision=15,historyThrough=3,history=split["history"]),
                    "Wrong author, old price or new price")
            newest = send(dict(older,actor=actor,historyThrough=15))
            require(newest["history"]==stop["history"] and
                    [h["revision"] for h in newest["history"]+result["history"]]==list(range(15,1,-1)),
                    "History skipped or repeated an event")
        for bad in (dict(older,historyThrough=1),dict(older,historyThrough=16),dict(older,key=str(uuid4())),
                    dict(older,band=rule),dict(older,action="read"),dict(change,historyThrough=3)):
            send(bad,(400,))
        send(dict(older,actor="player"),(403,))
        send(dict(older,run=str(uuid4())),(409,))
        require(stop["history"][0]["band"]==revised and stop["history"][1:]==page["history"][:-1]
                and stop["rules"]==prefix,"Stopping new period altered the audit or original period")
        replay = send(change)
        require(replay["saved"]==3 and replay["revision"]==15 and replay["history"]==stop["history"]
                and replay["rules"]==prefix,
                "Replay of a command outside the history window")
        print("D2 tariff pages: 15 to 2, second editor, stale page denied, exact reprice replay, no duplicate.")
        now = api.read("player")
        require(slot(now,start,"14:00",2)["coachedPrice"]==178000 and
                slot(now,switch,"14:00",2)["coachedPrice"]==200000 and
                slot(now,last,"14:00",2)["coachedPrice"]==200000,"Stop must keep the original period")
        for cmd, booked in ((original,first),(second_cmd,second)):
            require(find(now,booked)["price"]==booked["price"] and api.write("player",cmd)["id"]==booked["id"],
                    "Changed stored booking after stop or retry")
        for saved_cmd, saved_reply, amount in ((original, first_reply, 128000), (second_cmd, second_reply, 114444)):
            for lookup in (True, False):
                again = priced("player", saved_cmd, amount, 50000, lookup=lookup)
                require(again["result"] == saved_reply["result"], "Tariff change replaced the booking receipt")
        return first["id"],second["id"]

    read = dict(actor="owner",action="read")
    state = send(read)
    require(state["revision"]==1 and not state["history"] and not state["rules"]
            and not send(dict(read,actor="admin"))["canEdit"],"Unsafe defaults")
    for actor in ("player","guest","coach","finance","unknown"):
        send(dict(read,actor=actor),(403,))
    send(dict(read,tenant=2),(400,))
    band = {"from":day,"through":other,"days":[date.fromisoformat(day).isoweekday()],
            "court":1,"start":16,"end":18,"price":157500,"coach":62500}
    policy = dict(adminEdit=True,sameDay=False)
    send(write(1,actor="admin",band=band),(403,))
    send(write(1,"policy","admin",policy=policy),(403,))
    send(dict(write(1,band=band),run=str(uuid4())),(409,))
    send(write(1,band=dict(band,**{"from":today})),(400,))
    for bad in (dict(price=-1),dict(end=16),dict(court=4),dict(days=[]),dict(coach=-1)):
        send(write(1,band=dict(band,**bad)),(400,))
    before = choice(old,day,"16:00",1,True)
    stale = choice(old,day,"17:00",1)
    original_cmd = command("book", **before)
    original_reply = priced("player", original_cmd, 120000, 80000)
    original = find(original_reply["calendar"], original_reply["result"])
    enabled = write(1,"policy",policy=policy)
    require(all(row.get("saved")==2 for row in race([enabled]*6)), "Policy replay")
    send(dict(enabled,policy=dict(policy,sameDay=True)),(400,))
    send(write(2,"policy","admin",policy=policy),(403,))
    add = write(2,actor="admin",band=band)
    review = dict(actor="admin", action="preview", compare=True, revision=2, band=band)
    send(dict(review, key=add["key"]), (400,))
    send(dict(add, compare=True), (400,))
    send(dict(read, compare=True), (400,))
    unchanged = send(read)
    calculation = send(review)
    proposed = dict(court=157500, coach=62500, total=220000)
    require(calculation == dict(run=api.run, actor="admin", revision=2, today=today, conflict=None, prices=[
        dict(row=1, start=16, end=17, current=dict(court=120000, coach=80000, total=200000), proposed=proposed),
        dict(row=1, start=17, end=18, current=dict(court=180000, coach=80000, total=260000), proposed=proposed),
    ]) and unchanged == send(read), "Invalid hourly comparison or changed history")
    changed = send(add)
    require(send(review,(409,))["error"]=="stale", "Old hourly preview remained valid")
    require(changed["saved"]==3 and changed["history"][0]["actor"]=="admin","Missing audit")
    require(send(add)["saved"]==3,"Missing receipt")
    require(send(write(3,band=dict(band,court=0)),(409,))["error"]=="overlap","Overlap not reported")
    current = api.read("player")
    for part in calculation["prices"]:
        hour = f'{part["start"]:02d}:00'
        for view, expected in ((old, part["current"]), (current, part["proposed"])):
            offer = slot(view,day,hour,1)
            require((offer["price"],offer["coachedPrice"]) == (expected["court"],expected["total"]),
                    "Player calendar disagrees with staff price comparison")
    print("D2 compared prices: both hours match the player calendar before and after the admin change.")
    require(find(current,original)["price"]==200000 and slot(current,day,"16:00",1)["coachedPrice"]==220000
            and slot(current,day,"17:00",1)["price"]==157500 and slot(current,day,"18:00",1)["price"]==180000
            and slot(current,day,"16:00",2)["price"]==120000 and slot(current,other,"16:00",1)["price"]==120000,
            "Historical, coach, court, weekday or boundary price")
    require(api.post("player",command("book",**stale),statuses=(409,))["error"]=="stale","Accepted stale quote")
    line = command("create",date=day,start="16:00",court=1,coach=True,
                   policy=dict(order="fifo",minutes=10,rejoin=True))
    queue = send(dict(actor="admin",command=line),path="/lines")
    require(queue["board"][0]["price"]==220000,"Wait list price drift")
    fresh = command("book",**choice(current,day,"17:00",1))
    plain = priced("player", fresh, 157500)
    booked = find(plain["calendar"], plain["result"])
    api.post("player", dict(fresh, receiptPrice=plain["receiptPrice"]), statuses=(400,))
    api.post("player", dict(fresh, price=180000), lookup=True, statuses=(400,))
    require(booked["price"]==157500,"Published price was not stored")
    adjacent = dict(band,start=18,end=20)
    another = dict(band,court=2)
    answers = race([write(3,band=adjacent),write(3,actor="admin",band=another)])
    require(sum(a.get("saved")==4 for a in answers)==1 and sum(a.get("error")=="stale" for a in answers)==1,
            "Two writes to one tariff revision")
    current = send(write(4,"policy",policy=dict(adminEdit=False,sameDay=True)))
    require(len(current["history"])==4 and not current["policy"]["adminEdit"],"Lost audit")
    send(add,(403,))
    send(write(5,"stop","admin",id=changed["rules"][0]["id"]),(403,))
    stopped = send(write(5,"stop",id=changed["rules"][0]["id"]))
    require(stopped["revision"]==6 and len(stopped["rules"])==1,"Rule not stopped")
    require(changed["history"][0]["band"]==band==stopped["history"][0]["band"]
            and stopped["history"][1]["band"] is None,"Audit lost original terms")
    after = api.read("player")
    require(slot(after,day,"17:00",1)["price"]==180000 and find(after,booked)["price"]==157500
            and api.write("player",fresh)["id"]==booked["id"],"Rate changed booking or replay")
    require(send(dict(actor="player"),path="/lines")["board"][0]["price"]==200000,"Stale queue quote")
    priced("player", fresh, 157500, lookup=True)
    priced("player", original_cmd, 120000, 80000, lookup=True)
    paid = api.write("player",command("pay",booked,provider="local"))
    require(paid["price"]==157500 and paid["payment"]=="paid","Payment lost original price")
    require(api.post("player", command("move",paid,**choice(after,other,"17:00",2)),statuses=(409,))["error"]=="stale",
            "Paid booking repriced on move")
    same = dict(band,through=today,days=[date.fromisoformat(today).isoweekday()],**{"from":today})
    added = send(write(6,band=same))
    require(added["saved"]==7, "Same-day policy")
    grant = send(write(7,"policy",policy=dict(adminEdit=True,sameDay=True)))
    original_id = grant["rules"][-1]["id"]
    updated = dict(same,price=98234,coach=0)
    replace = write(8,"reprice","admin",id=original_id,band=updated)
    send(dict(replace,band=dict(updated,court=3)),(400,))
    repriced = send(replace)
    row = repriced["history"][0]
    require(row["band"]==updated and row["previous"]==same and row["action"]=="reprice"
            and row["id"]==original_id and repriced["saved"]==9 and send(replace)["saved"]==9,
            "Missing price change history or replay")
    view = api.read("player")
    require(slot(view,today,"16:00",1)["coachedPrice"]==98234 and find(view,paid)["price"]==157500,
            "Price replacement lost quote or affected payment")
    send(write(9,"policy",policy=dict(adminEdit=False,sameDay=True)))
    send(replace,(403,))
    morning = dict(band, court=3, start=9, end=12, price=80000)
    lunch = dict(morning, start=12, end=14, price=110000)
    group = write(10, bands=[morning, lunch])
    send(dict(group, actor="admin"), (403,))
    send(dict(read, bands=group["bands"]), (400,))
    send(dict(group, band=morning), (400,))
    require(send(dict(group, bands=[morning, dict(lunch, start=11)]), (409,))["error"] == "overlap",
            "Overlapping group accepted")
    preview = dict(group, action="preview")
    send(preview, (400,))
    del preview["key"]
    send(dict(preview, actor="admin"), (403,))
    before_check = send(read)
    require(send(preview) == dict(run=api.run, actor="owner", revision=10, today=today, conflict=None)
            and before_check == send(read), "Preview changed a tariff or returned extra data")
    competitor = write(10, bands=[dict(morning, price=90000), dict(lunch, price=140000)])
    answers = race([group, competitor])
    require(send(preview, (409,))["error"] == "stale", "Preview accepted the previous version")
    require(sum(a.get("saved") == 11 for a in answers) == sum(a.get("error") == "stale" for a in answers) == 1,
            "Expected one complete tariff revision")
    winner = group if answers[0].get("saved") else competitor
    result = send(winner)
    additions = result["history"][0]["added"]
    require(result["revision"] == result["saved"] == 11 and [r["band"] for r in additions] == winner["bands"]
            and result["rules"][-2:] == additions and result["history"][0]["id"] == additions[0]["id"]
            and not any(h.get("added") for h in result["history"][1:]), "Mixed tariff revision or duplicate")
    send(dict(winner, bands=[winner["bands"][0], dict(lunch, price=77000)]), (400,))
    final = send(write(11, "stop", id=additions[1]["id"]))
    again = send(winner)
    require(again["saved"] == 11 and again["revision"] == 12 and again["history"] == final["history"]
            and again["history"][1] == result["history"][0] and additions[0] in again["rules"]
            and additions[1] not in again["rules"], "Replay rewrote a grouped tariff or restored a stopped rate")
    print("D2 tariff groups: one winner, exact replay, one independent stop and unchanged history.")
    source = additions[0]
    target = dict(source["band"], court=2, start=10, end=13, days=list(range(1,8)), price=95555)
    edit = write(12, "reprice", id=source["id"], original=source["band"], band=target)
    inspect = dict(edit, action="preview")
    send(inspect, (400,))
    del inspect["key"]
    send(dict(read, original=source["band"]), (400,))
    for request in [edit, inspect]:
        send(dict(request, actor="admin"), (403,))
        send(dict(request, original=dict(source["band"], court=2)), (409,))
        send(dict(request, compare=True), (400,))
    before_edit = send(read)
    expected = dict(inspect, run=api.run, today=today, conflict=None, retained=None)
    del expected["action"]
    require(send(inspect) == expected and send(read) == before_edit,
            "Replacement preview changed plan or exposed extra data")
    alternate = dict(edit, key=str(uuid4()), band=dict(target, start=11, price=102222))
    answers = race([edit, alternate])
    require(sum(a.get("saved")==13 for a in answers)==sum(a.get("error")=="stale" for a in answers)==1,
            "Competing replacements must publish once")
    winner = edit if answers[0].get("saved") else alternate
    done = send(winner)
    send(dict(winner, original=dict(source["band"], price=1)), (400,))
    require(send(inspect, (409,))["error"]=="stale" and done["revision"]==done["saved"]==13
            and done["history"][0]["previous"]==source["band"] and done["history"][0]["band"]==winner["band"]
            and done["history"][1:]==final["history"][:11] and len(done["rules"])==len(final["rules"])
            and done["rules"][-1]==dict(source,band=winner["band"]), "Replacement lost snapshot or replay")
    calendar = api.read("player")
    require(slot(calendar,day,"11:00",3)["price"]==120000
            and slot(calendar,other,"11:00",2)["price"]==winner["band"]["price"]
            and find(calendar,paid)["price"]==157500, "Replacement calendar or paid booking price")
    print("D2 tariff replacement: exact preview, one winner, replay, calendar and paid snapshot OK.")

    # Keep one real invitation open while changing only the split of its quoted price.
    date_key = calendar["days"][5]
    target = dict(date=date_key, start="10:00", court=3)
    repair = api.write("admin", command("repair", **target))
    line = command("create", **target, coach=True, policy=dict(order="fifo", minutes=15, rejoin=True))
    line_id = send(dict(actor="admin", command=line), path="/lines")["changed"]
    send(dict(actor="player", command=command("wait", id=line_id, revision=1)), path="/lines")
    api.write("admin", command("cancel", repair))

    def invitation():
        rows = send(dict(actor="player"), path="/lines")["board"]
        return next(r for r in rows if r["id"] == line_id)

    first = invitation()
    require(first["courtPrice"] == 120000 and first["price"] == 200000 and first["offer"], "Initial offer")
    accept = command("book", **target, coach=True, invitation=first["offer"]["id"],
                     price=first["price"], expectedCourtPrice=first["courtPrice"])
    split = {"from": date_key, "through": date_key, "days": [date.fromisoformat(date_key).isoweekday()],
             "court": 3, "start": 10, "end": 11, "price": 200000, "coach": 0}
    published = send(write(13, band=split))
    require(api.post("player", accept, statuses=(409,))["error"] == "stale", "Old split accepted")
    require(api.post("player", accept, lookup=True)["result"] is None, "Refusal generated a receipt")
    latest = invitation()
    require(latest == dict(first, courtPrice=200000), "Repricing consumed the invitation or changed the total")
    reviewed = dict(accept, key=str(uuid4()), expectedCourtPrice=latest["courtPrice"])
    booking = priced("player", reviewed, 200000, 0)["result"]
    send(write(14, "stop", id=published["history"][0]["id"]))
    require(priced("player", reviewed, 200000, 0, lookup=True)["result"] == booking
            and priced("player", reviewed, 200000, 0)["result"] == booking, "Invitation lost its original price")
    require(invitation()["booked"] and invitation()["courtPrice"] == 120000, "Expected a new live quote")
    print("D2 coached invitation: unchanged total, old split refused, same offer, zero surcharge and replay OK.")
    print("Tariffs: grant and revoke, replay, revision race, calendar, queue, price snapshot, payment and move OK.")
