"""Synthetic LocalClub pricing, authorization and reservation snapshots over loopback HTTP."""
from concurrent.futures import ThreadPoolExecutor
from datetime import date
from http.client import HTTPConnection
import json
from threading import Barrier
from uuid import uuid4

from check_local_club import Club, choice, command, find, require, slot


def check_tariffs(port, key):
    api = Club(port,key)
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
    original = api.write("player",command("book",**before))
    enabled = write(1,"policy",policy=policy)
    require(all(row.get("saved")==2 for row in race([enabled]*6)), "Policy replay")
    send(dict(enabled,policy=dict(policy,sameDay=True)),(400,))
    send(write(2,"policy","admin",policy=policy),(403,))
    add = write(2,actor="admin",band=band)
    changed = send(add)
    require(changed["saved"]==3 and changed["history"][0]["actor"]=="admin","Missing audit")
    require(send(add)["saved"]==3,"Missing receipt")
    require(send(write(3,band=dict(band,court=0)),(409,))["error"]=="overlap","Overlap not reported")
    current = api.read("player")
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
    booked = api.write("player",fresh)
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
    print("Tariffs: grant and revoke, replay, revision race, calendar, queue, price snapshot, payment and move OK.")
