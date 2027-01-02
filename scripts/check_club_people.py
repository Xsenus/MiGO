"""Exercise directory permissions and races before the rest of the private demo is populated."""
from concurrent.futures import ThreadPoolExecutor
from http.client import HTTPConnection
import json
from threading import Barrier
import time
from uuid import uuid4

from check_local_club import Club, choice, command, find, require


def check_people(port, secret):
    api = Club(port, secret)
    calendar = api.read("admin")
    day = calendar["days"][4]

    def send(path="/people", expected=(200,), gate=None, **body):
        c = HTTPConnection("127.0.0.1", port, timeout=10)
        try:
            c.connect()
            if gate:
                gate.wait(timeout=10)
            payload = body if path == "/report" else {"run": api.run, **body}
            c.request("POST", "/local/club" + path, json.dumps(payload), api.headers)
            response = c.getresponse()
            data = json.loads(response.read())
            require(response.status in expected, f"{path} {body.get('action')}: {response.status} expected {expected}")
            if response.status != 200:
                require(set(data) == {"error"}, "Error exposed profile details")
            if response.getheader("X-Club-Session"):
                api.headers["X-Club-Session"] = response.getheader("X-Club-Session")
            return data
        finally:
            c.close()

    def read(actor="admin"):
        data = send(actor=actor, action="read")
        return {x["subject"]: x for x in data["cards"]}

    def change(who, restore=False):
        actor = "admin" if who in ("player", "guest") else "owner"
        return dict(actor=actor, subject=who, action="restore" if restore else "archive",
                    key=str(uuid4()), revision=read(actor)[who]["revision"],
                    reason="restore" if restore else "request" if actor == "admin" else "ended")

    def blocked(who, why):
        cmd = change(who)
        require(read(cmd["actor"])[who]["blocker"] == why and send(expected=(409,), **cmd)["error"] == why,
                "Archive ignored an active commitment")

    require(set(read()) == {"player", "guest", "coach", "admin"}, "Team visible to wrong role")
    require(set(read("owner")) == set(read()) | {"owner", "finance"}, "Owner missing cards")
    for actor in ("player", "guest", "coach", "finance", "visitor"):
        send(expected=(403,), actor=actor, action="read")
    cmd = change("player")
    for subject in ("coach", "admin", "owner", "finance", "unknown", "openplay"):
        send(expected=(403,), **dict(cmd, subject=subject))
    for subject in ("owner", "admin"):
        send(expected=(403,), **dict(cmd, actor="owner", subject=subject))
    for fields in ({"tenant": 2}, {"venue": 2}, {"reason": "notes"}, {"reason": "ended"}, {"revision": 0}):
        send(expected=(400,), **dict(cmd, **fields))
    send(expected=(409,), **dict(cmd, run=str(uuid4())))

    def start():
        options = send("/options", actor="player", action="read")
        code = send("/options", actor="player", action="start", method="email", revision=options["revision"])
        return dict(actor="player", action="verify", code=code["inbox"], challenge=code["challenge"])

    require(send("/options", **start())["signedIn"] == "player", "Initial login")
    pending = start()
    with ThreadPoolExecutor(2) as pool:
        gate = Barrier(2)
        commands = [cmd, dict(cmd, key=str(uuid4()))]
        futures = [pool.submit(send, expected=(200, 409), gate=gate, **c)
                   for c in commands]
        results = [f.result() for f in futures]
        require(sum(r.get("result") == "applied" for r in results) == 1
                and sum(r.get("error") == "stale" for r in results) == 1, "Two concurrent updates")
    cmd = commands[0] if "result" in results[0] else commands[1]
    require(len(read()["player"]["events"]) == 1, "Duplicate history")
    send(expected=(400,), **dict(cmd, reason="inactive"))
    api.denied("player")
    for path in ("/lines", "/play"):
        send(path, expected=(403,), actor="player")
    send("/options", expected=(403,), **pending)
    require(api.read("admin")["players"] == ["guest"], "Archived player selectable")
    send(**change("guest"))
    require(send("/options", actor="player", action="read")["players"] == [], "Both archived")
    api.post("admin", command("book", customer="player", **choice(calendar, day, "12:00", 1)), statuses=(409,))
    send(**change("guest", True))
    send(**change("player", True))
    require(send("/options", actor="player", action="read")["signedIn"] is None, "Restored a revoked session")
    send("/options", expected=(409,), **pending)
    send("/options", **start())
    restored = read()["player"]
    replay = send(**cmd)
    require(replay["result"] == "duplicate" and not restored["archived"] and
            [x for x in replay["cards"] if x["subject"] == cmd["subject"]] == [restored], "Wrong replay snapshot")
    require(send(**dict(cmd, key=str(uuid4())), expected=(409,))["error"] == "stale"
            and restored == read()["player"], "A stale update changed the restored profile")
    require(send("/options", actor="player", action="read")["signedIn"] == "player", "Old replay revoked new session")

    policy = dict(order="fifo", minutes=15, rejoin=True)
    terms = dict(capacity=1, minimum=1, seats=policy, fee=0, cutoffMinutes=60)
    slot = dict(date=day, start="13:00", court=2, coach=True)
    send(**change("finance"))
    send("/report", expected=(403,), actor="finance", date=day)
    send("/report", expected=(403,), actor="finance", date=day, discrepanciesOnly=True)
    send(**change("finance", True))
    send(**change("coach"))
    api.denied("coach")
    require(not any(s["withCoach"] for s in api.read("player")["slots"]), "Archived coach available")
    api.post("guest", command("book", **choice(calendar, day, "13:00", 2, True)), statuses=(409,))
    send("/play", expected=(409,), actor="admin", command=command("create", terms=terms, **slot))
    send(**change("coach", True))
    book = api.write("player", command("book", **choice(calendar, day, "13:00", 2, True)))
    blocked("player", "booking")
    blocked("coach", "booking")
    line = send("/lines", actor="admin", command=command("create", policy=policy, **slot))["changed"]
    send("/lines", actor="guest", command=command("wait", id=line, revision=1))
    blocked("guest", "line")
    send("/lines", actor="guest", command=command("withdraw", id=line, revision=2))
    paid = api.write("player", command("pay", book))
    cancelled = api.write("player", command("cancel", paid))
    send(**change("player"))
    card = read()["player"]
    require(card["visits"][0]["status"] == "cancelled" and "payment" not in json.dumps(card), "Visit projection")
    deadline = time.monotonic() + 30
    while find(api.read("admin"), cancelled)["payment"] != "refunded":
        require(time.monotonic() < deadline, "Refund stalled during archive")
        time.sleep(.25)
    before = send("/report", actor="finance", date=day)["rows"]
    send(**change("player", True))
    require(find(api.read("player"), cancelled)["payment"] == "refunded" and before
            and before == send("/report", actor="finance", date=day)["rows"], "Restoring changed reconciliation")

    game = send("/play", actor="admin", command=command("create", terms=terms, **dict(slot, coach=False)))["changed"]
    send("/play", actor="player", command=command("join", id=game, revision=1, fee=0))
    send("/play", actor="guest", command=command("wait", id=game, revision=2))
    blocked("player", "game")
    blocked("guest", "game")
    send("/play", actor="guest", command=command("withdraw", id=game, revision=3))
    send("/play", actor="player", command=command("leave", id=game, revision=4))

    visit = read()["player"]["visits"][0]
    require(visit["game"] and visit["status"] == "cancelled", "Seat history lost after withdrawal")
    # Repeat the same hour across two page boundaries. The older booking and
    # withdrawn seat must remain visible after archiving and restoring a player.
    for _ in range(10):
        lesson = api.write("admin", command("book", customer="player", **choice(calendar, day, "17:00", 3)))
        api.write("admin", command("cancel", lesson))
    for _ in range(4):
        send(**change("player"))
        send(**change("player", True))
    send(**change("player"))
    profile = read()["player"]
    require(profile["archived"] and len(profile["visits"]) == 5 and len(profile["events"]) == 6,
            "The customer preview leaked the extra record")
    def pages(section):
        cursor, entries = profile["earlier"][section], profile[section][:]
        require(cursor, "Missing continuation")
        for _ in range(2):
            query = dict(actor="owner", action=section, subject="player", revision=profile["revision"], before=cursor)
            reply = send(**query)
            require(reply == dict(query, run=api.run, entries=reply["entries"], earlier=reply["earlier"])
                    and reply["entries"] and reply["earlier"] != cursor, "Page did not advance")
            entries.extend(reply["entries"])
            cursor = reply["earlier"]
            if not cursor:
                break
        require(not cursor, "End of history not reached")
        return entries
    visits, events = pages("visits"), pages("events")
    require(len(visits) == len({row["number"] for row in visits}) == 12 and visits[-2] == visit
            and all(row["status"] == "cancelled" and set(row) == {"number","starts","court","status","game"}
                    for row in visits) and [r["number"] for r in visits] == sorted(
                        (r["number"] for r in visits), reverse=True), "Tied bookings, game or old cancellation lost")
    require([e["revision"] for e in events] == list(range(profile["revision"],1,-1))
            and all(set(e) == {"revision","reason","at","actor"} for e in events), "Access history incomplete")
    request = dict(actor="admin", action="events", subject="player", revision=profile["revision"],
                   before=profile["earlier"]["events"])
    for patch in (dict(tenant=2), dict(venue=2), dict(subject="guest"), dict(action="visits"), dict(key=str(uuid4()))):
        send(expected=(400,), **dict(request, **patch))
    send(expected=(403,), **dict(request, actor="finance"))
    send(**change("player", True))
    require(send(expected=(409,), **request)["error"] == "stale", "Old page accepted after access change")
    print("Directory history: 12 visits, ten at one hour, archived access log, stale revision denied.", flush=True)
    with ThreadPoolExecutor(2) as pool:
        for _ in range(8):
            gate = Barrier(2)
            book = command("book", customer="guest", **choice(calendar, day, "16:00", 3))
            claim = pool.submit(api.post, "admin", book, statuses=(200, 409), gate=gate)
            archive = pool.submit(send, expected=(200, 409), gate=gate, **change("guest"))
            booking, result = claim.result(), archive.result()
            if result.get("result") == "applied":
                require(booking.get("error") == "stale", "Archived customer obtained a booking")
                send(**change("guest", True))
            else:
                require(result.get("error") == "booking" and booking.get("result"), "Race lost both operations")
                api.write("admin", command("cancel", booking["result"]))
    print("Directory: role boundaries, replay, login revocation, games, lines, refunds and 8 archive races OK.")

    # Equal prices must not mask a swap of providers between seats. Bind receipts as each
    # participant joins, then exercise the reverse departure order with both routes disabled.
    initial = send("/options", actor="owner", action="read")
    enabled = dict(initial["choices"], localPay=False, yooKassa=True, tBank=True)

    def save(state, choices):
        return send("/options", actor="owner", action="save", key=str(uuid4()),
                    revision=state["revision"], choices=choices)

    state = save(initial, enabled)
    fee = 86500
    event = command("create", date=day, start="18:00", court=3, coach=False, terms=dict(terms, capacity=2, fee=fee))
    game = send("/play", actor="admin", command=event)["changed"]
    expected = {}

    def finance():
        return send("/report", actor="finance", date=day)

    def verify(report, payment):
        rows = [r for r in report["rows"] if r["seat"] and r["start"] == "18:00"]
        require(len(expected) == len(rows) == 2, "Two distinct paid seats required")
        for number, (provider, label) in expected.items():
            hits = [r for r in rows if r["number"] == number]
            require(len(hits) == 1 and hits[0]["provider"] == provider and hits[0]["price"] == fee
                    and hits[0]["payment"] == payment and hits[0]["matched"], "Seat lost original route")
            lines = [line for line in report["csv"].splitlines() if line.startswith(number + ";")]
            require(len(lines) == 1 and lines[0].endswith(";" + label), "Wrong seat provider in CSV")

    for actor, provider, label in (("guest", "yookassa", "ЮKassa"), ("player", "tbank", "Т-Банк")):
        join = command("join", revision=len(expected) + 1, id=game, fee=fee, provider=provider)
        send("/play", actor=actor, command=join)
        added = [r for r in finance()["rows"] if r["seat"] and r["start"] == "18:00" and r["number"] not in expected]
        require(len(added) == 1 and added[0]["provider"] == provider, "Seat registration mismatch")
        expected[added[0]["number"]] = (provider, label)
    verify(finance(), "paid")
    state = save(state, dict(enabled, yooKassa=False, tBank=False))
    archives = []
    for revision, actor in enumerate(("player", "guest"), 3):
        release = command("leave", id=game, revision=revision)
        send("/play", actor=actor, command=release)
        send("/play", actor=actor, command=release)
        archives.append(change(actor))
        send(**archives[-1])
    deadline = time.monotonic() + 32
    while True:
        settled = finance()
        if sum(r["seat"] and r["payment"] == "refunded" for r in settled["rows"]) == 2:
            break
        require(time.monotonic() < deadline, "Missing refund for an archived participant")
        time.sleep(.6)
    verify(settled, "refunded")
    for archive in archives:
        send(**change(archive["subject"], True))
        require(send(**archive)["result"] == "duplicate", "Old archive command executed again")
    require(finance() == settled, "Seat reconciliation changed after restore")
    save(state, initial["choices"])
    print("Archive history: both seat receipts and CSV routes stable through reverse refunds and replay OK.")

    from check_club_channels import check_channels
    check_channels(api, send, change)
