"""HTTP checks for a fresh, disposable LocalClub instance started by the runner."""
import json
import secrets
import time
from concurrent.futures import ThreadPoolExecutor
from http.client import HTTPConnection
from threading import Barrier
from uuid import uuid4


def require(condition, message):
    if not condition:
        raise AssertionError(message)


def command(action, booking=None, **fields):
    if booking is not None:
        fields.update(id=booking["id"], version=booking["version"])
    return {"key": str(uuid4()), "action": action, **fields}


def slot(calendar, day, start, court):
    matches = [s for s in calendar["slots"] if (s["date"], s["start"], s["court"]) == (day, start, court)]
    require(len(matches) == 1, f"Expected one slot at {day} {start}, court {court}")
    return matches[0]


def choice(calendar, day, start, court, coach=False):
    offer = slot(calendar, day, start, court)
    require(offer["withCoach" if coach else "available"], "Fixture needs an unoccupied slot")
    return dict(date=day, start=start, court=court, coach=coach,
                price=offer["coachedPrice" if coach else "price"])


def visible(calendar, booking):
    return any(b["id"] == booking["id"] for b in calendar["bookings"])


def find(calendar, receipt):
    matches = [b for b in calendar["bookings"] if b["id"] == receipt["id"]]
    require(len(matches) == 1, "Missing or duplicate booking")
    row = matches[0]
    require(row["number"] and row["number"] == receipt["number"] and row["version"] == receipt["version"],
            "Booking and receipt disagree")
    return row


class Club:
    def __init__(self, port, secret):
        require(type(port) is int and 0 < port < 65536 and secret, "Expected local runner credentials")
        self.port = port
        self.run = None
        self.headers = {"Content-Type": "application/json", "X-Club-Key": secret}

    def post(self, actor, cmd=None, *, gate=None, statuses=(200,), lookup=False, run=None, both=False):
        # A separate direct socket per client, with no system proxies or automatic redirects.
        body = {"actor": actor}
        if cmd is not None:
            body["run"] = run or self.run
            body["lookup" if lookup else "command"] = cmd
            if both:
                body["command"] = cmd
        connection = HTTPConnection("127.0.0.1", self.port, timeout=10)
        try:
            connection.connect()
            if gate is not None:
                gate.wait(timeout=10)
            connection.request("POST", "/local/club", json.dumps(body), self.headers)
            response = connection.getresponse()
            action = cmd["action"] if cmd else "read"
            require(response.status in statuses, f"{actor} {action}: HTTP {response.status}, expected {statuses}")
            data = response.read()
            reply = json.loads(data) if data else {}
            if not reply and response.status == 404:
                return {}
            if response.status in (200, 409):
                require(reply.get("run") and (self.run is None or self.run == reply["run"]), "Wrong club run")
                self.run = reply["run"]
                require(reply.get("key") == (cmd and cmd["key"]) and reply["lookup"] == lookup, "Wrong command")
            if response.status == 200:
                require(not reply.get("error") and reply.get("calendar"), "Success without a calendar")
                if cmd is not None and not lookup:
                    require(reply.get("result"), "Successful command without a receipt")
            else:
                require(not reply.get("result") and reply.get("error") and "receiptPrice" not in reply,
                        "Unexpected failed command receipt")
                if response.status == 400:
                    require(reply["error"] == "invalid" and not reply.get("calendar"), "Invalid request leaked data")
                if response.status == 409:
                    require(reply["error"] in ("busy", "stale", "reset") and reply.get("calendar"),
                            "Conflict without a current calendar")
            return reply
        finally:
            connection.close()

    def read(self, actor):
        return self.post(actor)["calendar"]

    def write(self, actor, cmd):
        reply = self.post(actor, cmd)
        return find(reply["calendar"], reply["result"])

    def denied(self, actor, cmd=None):
        reply = self.post(actor, cmd, statuses=(403,))
        require(reply.get("error") == "denied" and not reply.get("calendar"), "Access denial exposed data")


def race(api, day, start, *, coach, count):
    calendar = api.read("admin")
    clients = [("player" if i % 2 == 0 else "guest",
                command("book", **choice(calendar, day, start, 1 + i % 2 if coach else 1, coach)))
               for i in range(count)]
    gate = Barrier(count)

    def compete(client):
        return api.post(*client, gate=gate, statuses=(200, 409))

    with ThreadPoolExecutor(max_workers=count) as pool:
        replies = list(pool.map(compete, clients))
    winners = [i for i, reply in enumerate(replies) if reply.get("result")]
    require(len(winners) == 1, f"Expected a single winner among {count} requests")
    winner = winners[0]
    actor, cmd = clients[winner]
    receipt = replies[winner]["result"]
    admin = api.read("admin")
    occupied = [b for b in admin["bookings"] if (b["date"], b["start"]) == (day, start)]
    require(occupied == [find(admin, receipt)], "Conflict created another booking")
    booking = occupied[0]
    require(booking["status"] == "confirmed" and booking["payment"] == "unpaid"
            and all(booking[k] == cmd[k] for k in ("court", "price", "coach")), "Wrong winning reservation")
    find(api.read(actor), receipt)
    require(visible(api.read("coach"), receipt) == coach, "Coach received the wrong schedule")
    for (other, attempt), reply in zip(clients, replies):
        if reply.get("result"):
            continue
        require(reply["error"] == "busy", "Losing request did not report a conflict")
        refreshed = slot(reply["calendar"], day, start, attempt["court"])
        require(not refreshed["withCoach" if coach else "available"], "Conflict response offers a busy slot")
        if other != actor:
            require(not visible(reply["calendar"], receipt), "Conflict exposed another player's details")
    if coach:
        other_court = 3 - booking["court"]
        free = slot(admin, day, start, other_court)
        require(free["available"] and not free["withCoach"], "Failed reservation kept the other court")
        loser = "guest" if actor == "player" else "player"
        api.write(loser, command("book", **choice(admin, day, start, other_court)))
    require(api.post(actor, cmd)["result"] == receipt, "Retry changed the winning receipt")


def check_reciprocal_moves(api, day):
    free = api.read("admin")
    a = choice(free, day, "15:00", 1, True)
    b = choice(free, day, "16:00", 2, True)
    one = api.write("player", command("book", **a))
    two = api.write("guest", command("book", **b))
    gate = Barrier(2)

    def transfer(actor, booking, destination):
        return api.post(actor, command("move", booking, **destination), gate=gate, statuses=(409,))

    with ThreadPoolExecutor(max_workers=2) as pool:
        left = pool.submit(transfer, "player", one, b)
        right = pool.submit(transfer, "guest", two, a)
        require(left.result()["error"] == right.result()["error"] == "busy", "Reciprocal move lost a conflict")
    current = api.read("admin")
    for original in (one, two):
        row = find(current, original)
        require(all(row[k] == original[k] for k in ("court", "date", "start", "coach", "price", "status")),
                "A failed reciprocal move changed the original")


def check_desk_race(api, day, start, *, repair):
    """Use separate connections and each side's own offer for the same court."""
    court = 3
    target = dict(date=day, start=start, court=court)
    desk = choice(api.read("admin"), day, start, court)
    online = choice(api.read("player"), day, start, court)
    first = command("repair", **target) if repair else command("book", customer="guest", **desk)
    clients = [("admin", first), ("player", command("book", **online))]
    gate = Barrier(2)

    def send(client):
        return api.post(*client, gate=gate, statuses=(200, 409))

    with ThreadPoolExecutor(max_workers=2) as pool:
        replies = list(pool.map(send, clients))
    winners = [i for i, reply in enumerate(replies) if reply.get("result")]
    require(len(winners) == 1, "Desk and player need exactly one confirmation")
    winner, loser = winners[0], 1 - winners[0]
    accepted, refused = replies[winner], replies[loser]
    require(refused["error"] == "busy" and not slot(refused["calendar"], day, start, court)["available"],
            "The other actor needs the occupied hour in the conflict response")
    missing = api.post(*clients[loser], lookup=True)
    require(missing["result"] is None and "receiptPrice" not in missing, "Conflict left a receipt")
    if loser == 1:
        require(not visible(refused["calendar"], accepted["result"]), "Desk details leaked on conflict")
    else:
        find(refused["calendar"], accepted["result"])

    def current(client, reply):
        actor, cmd = client
        calendar = api.read("admin")
        row = find(calendar, reply["result"])
        active = [b for b in calendar["bookings"] if b["status"] != "cancelled"
                  and all(b[k] == v for k, v in target.items())]
        require(active == [row] and not slot(calendar, day, start, court)["available"], "Wrong court occupancy")
        maintenance = cmd["action"] == "repair"
        require(row["repair"] == maintenance and row["status"] == ("maintenance" if maintenance else "confirmed")
                and row["payment"] == "unpaid" and row["price"] == cmd.get("price", 0), "Wrong desk entry")
        expected = None if maintenance else dict(currency="RUB", court=cmd["price"], coach=None, total=cmd["price"])
        require(reply.get("receiptPrice") == expected, "Wrong price on the winning receipt")
        for role in ("player", "guest"):
            own = not maintenance and role == cmd.get("customer", actor)
            require(visible(api.read(role), row) == own, "Booking was shown to the wrong customer")
        return row

    original = current(clients[winner], accepted)
    cancelled = api.write("admin", command("cancel", original))
    require(cancelled["id"] == original["id"] and cancelled["version"] == original["version"] + 1
            and cancelled["status"] == "cancelled" and cancelled["repair"] == original["repair"],
            "Cancellation lost the entry kind")
    # Use a new intent after reading the released hour. Never retry a failed write implicitly.
    actor, attempt = clients[loser]
    require(slot(api.read(actor), day, start, court)["available"], "Cancelled hour stayed unavailable")
    replacement = (actor, dict(attempt, key=str(uuid4())))
    booked = api.post(*replacement)
    require(booked["result"]["id"] != original["id"] and booked["result"]["number"] != original["number"],
            "Reused the cancelled entry")
    replay = api.post(*clients[winner])
    require(replay["result"] == accepted["result"] and replay.get("receiptPrice") == accepted.get("receiptPrice"),
            "A late retry lost the original receipt")
    require(find(replay["calendar"], cancelled)["status"] == "cancelled", "A late retry reopened the cancelled entry")
    current(replacement, booked)


def check_race(port: int, secret: str) -> None:
    """Run independent gates on untouched hours, before or after check()."""
    api = Club(port, secret)
    day = api.read("admin")["days"][5]
    for hour in ("10:00", "11:00", "12:00", "13:00"):
        race(api, day, hour, coach=True, count=12)
    print("LocalClub HTTP: 4 shared-coach races across courts, 1 winner and 11 conflicts each.")
    race(api, day, "14:00", coach=False, count=100)
    print("LocalClub HTTP: 100 independent requests, 1 confirmation and 99 conflicts.")
    check_reciprocal_moves(api, day)
    print("LocalClub HTTP: reciprocal moves return two conflicts and preserve both bookings.")
    check_desk_race(api, day, "17:00", repair=False)
    check_desk_race(api, day, "18:00", repair=True)
    print("LocalClub HTTP: desk booking and repair vs player, two conflicts, replacements and late retries OK.")


def check(port: int, secret: str) -> None:
    api = Club(port, secret)
    wrong = Club(port, secrets.token_hex(32))
    require(not wrong.post("admin", statuses=(404,)), "Wrong key exposed the club")
    browser = Club(port, secret)
    browser.headers["Origin"] = "https://example.invalid"
    require(not browser.post("admin", statuses=(404,)), "Direct browser request exposed the club")
    api.denied("unknown")
    calendar = api.read("player")
    require(len(calendar["days"]) == 7, "Expected the seven-day club calendar")
    day, later = calendar["days"][2:4]
    race(api, day, "09:00", coach=False, count=2)
    race(api, day, "10:00", coach=True, count=2)

    # Keep offers from before the competing writes to reproduce stale client decisions.
    original = choice(calendar, later, "11:00", 1, True)
    occupied = choice(calendar, later, "12:00", 2)
    evening = choice(calendar, later, "18:00", 2, True)
    require(slot(calendar, later, "16:00", 1)["price"] == 120000
            and slot(calendar, later, "17:00", 1)["price"] == 180000
            and (original["price"], evening["price"]) == (200000, 260000), "Synthetic tariff mismatch")
    api.denied("coach", command("book", **original))
    api.denied("player", command("book", customer="guest", **original))
    api.post("player", command("book", tenant=2, **original), statuses=(400,))
    tampered = api.post("player", command("book", **{**original, "price": 1}), statuses=(409,))
    require(tampered["error"] == "stale", "Tampered price did not trigger a new quote")
    create = command("book", **original)
    api.post("player", create, lookup=True, both=True, statuses=(400,))
    for lookup in (False, True):
        reset = api.post("player", create, lookup=lookup, run=str(uuid4()), statuses=(409,))
        require(reset["error"] == "reset", "Accepted a command from a prior run")
    missing = api.post("player", create, lookup=True)
    require(missing["result"] is None and slot(missing["calendar"], later, "11:00", 1)["available"],
            "Checking an unknown command created a booking")
    first = api.write("player", create)
    receipt = api.post("player", create, lookup=True)["result"]
    require(find(api.read("player"), receipt) == first, "Lookup lost the committed result")
    require(api.post("guest", create, lookup=True)["result"] is None, "Lookup exposed another player's receipt")
    api.post("coach", create, lookup=True, statuses=(403,))
    api.post("player", {**create, **evening}, lookup=True, statuses=(400,))
    require(first["price"] == original["price"] and first["canChange"], "Wrong price or permissions")
    api.post("player", {**create, **evening}, statuses=(400,))
    require(slot(api.read("admin"), later, "18:00", 2)["withCoach"], "Key reuse caused another write")
    require(not visible(api.read("guest"), first), "Private booking exposed to another player")
    for action in ("cancel", "pay"):
        api.denied("guest", command(action, first))
    api.denied("player", command("attend", first))
    api.denied("coach", command("cancel", first))

    manual = api.write("admin", command("book", customer="guest", **occupied))
    find(api.read("guest"), manual)
    require(not visible(api.read("player"), manual), "Manual booking assigned to the wrong player")
    blocked_target = choice(calendar, later, "12:00", 2, True)
    blocked = api.post("admin", command("move", first, **blocked_target), statuses=(409,))
    require(blocked["error"] == "busy", "Occupied move did not report busy")
    unchanged = api.read("admin")
    require(all(find(unchanged, first)[k] == v for k, v in original.items()), "Failed move changed booking")
    find(unchanged, manual)
    require(not slot(unchanged, later, "11:00", 1)["available"]
            and not slot(unchanged, later, "11:00", 3)["withCoach"]
            and slot(unchanged, later, "12:00", 3)["withCoach"], "Failed move lost or leaked a resource")

    move = command("move", first, **evening)
    gate = Barrier(2)
    with ThreadPoolExecutor(max_workers=2) as pool:
        repeats = list(pool.map(lambda _: api.post("player", move, gate=gate), range(2)))
    require(repeats[0]["result"] == repeats[1]["result"], "Concurrent retries produced different receipts")
    moved = find(repeats[0]["calendar"], repeats[0]["result"])
    require(moved["id"] == first["id"] and moved["version"] == first["version"] + 1
            and all(moved[k] == v for k, v in evening.items()), "Move lost identity, version or tariff")
    require(api.write("player", move) == moved, "Repeated move applied twice")
    stale = api.post("admin", command("cancel", first), statuses=(409,))
    require(stale["error"] == "stale", "Outdated cancellation was not rejected as stale")
    find(stale["calendar"], moved)
    require(slot(api.read("admin"), later, "11:00", 1)["withCoach"], "Old resource pair not released")
    target = choice(calendar, later, "19:00", 3, True)
    final = api.write("admin", command("move", moved, **target))
    require(final["id"] == first["id"] and final["version"] == moved["version"] + 1
            and all(final[k] == v for k, v in target.items()), "Admin move did not reach target")
    find(api.read("coach"), final)
    find(api.read("player"), final)

    pay = command("pay", final)
    paid = api.write("player", pay)
    require(paid["payment"] == "paid" and paid["fullRefund"], "Test payment/refund eligibility mismatch")
    require(api.write("player", pay) == paid, "Repeated payment changed the record")
    coach = find(api.read("coach"), paid)
    require(not coach["canChange"] and not coach["canAttend"] and coach["price"] == 0
            and coach["payment"] != "paid", "Coach received payment details or change rights")
    repriced = api.post("admin", command("move", paid, **original), statuses=(409,))
    require(repriced["error"] == "stale" and find(repriced["calendar"], paid)["price"] == target["price"],
            "A move changed the paid amount")
    cancel = command("cancel", paid)
    cancelled = api.write("player", cancel)
    require(cancelled["status"] == "cancelled" and cancelled["payment"] == "requested",
            "Cancellation must request the refund before any simulated provider confirmation")
    require(api.write("player", cancel) == cancelled, "Repeated cancellation changed the record")
    require(slot(api.read("admin"), later, "19:00", 3)["withCoach"], "Cancellation did not free both resources")
    replacement = api.write("guest", command("book", **target))
    deadline = time.monotonic() + 10
    while find(api.read("player"), cancelled)["payment"] != "refunded":
        require(time.monotonic() < deadline, "Missing independent local refund acknowledgement")
        time.sleep(0.2)
    require(api.write("player", cancel) == {**cancelled, "payment": "refunded"},
            "Retry after provider acknowledgement created a second refund or lost the result")
    historical = api.post("player", pay, lookup=True)
    require(historical["result"]["version"] == paid["version"]
            and find(historical["calendar"], cancelled)["payment"] == "refunded",
            "Checking a historical payment lost the current refund")
    require(api.post("player", pay)["result"]["version"] == paid["version"], "Late retry lost its receipt")
    after_retry = api.read("admin")
    require(find(after_retry, cancelled)["payment"] == "refunded"
            and find(after_retry, replacement)["status"] == "confirmed", "Late retry affected a resold slot")

    repair = command("repair", date=later, start="15:00", court=3)
    api.denied("player", repair)
    closure = api.write("admin", repair)
    require(closure["status"] == "maintenance", "Missing repair in the admin calendar")
    offer = choice(calendar, later, "15:00", 3)
    conflict = api.post("guest", command("book", **offer), statuses=(409,))
    require(conflict["error"] == "busy" and not slot(conflict["calendar"], later, "15:00", 3)["available"],
            "Repair did not prevent a booking")
    api.post("admin", command("cancel", closure))
    require(slot(api.read("guest"), later, "15:00", 3)["available"], "Repair cancellation kept the court")
    print("LocalClub HTTP: court and coach races, permissions, moves, payment, refund, retry and repair OK.")
    from check_club_reports import check_reports
    check_reports(api, later, cancelled, replacement)
    from check_club_play import check_play
    check_play(api)
    from check_club_wait import check_wait
    check_wait(api)
