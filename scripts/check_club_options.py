"""Login and provider changes in the private, disposable LocalClub only."""
from http.client import HTTPConnection
import json
import time
from uuid import uuid4


def check_options(port, secret):
    from check_local_club import Club, choice, command, find, require
    api = Club(port, secret)
    api.read("player")

    def send(path="/options", expected=200, **body):
        c = HTTPConnection("127.0.0.1", port, timeout=10)
        try:
            payload = body if path in ("/report", "/receipt") else {"run": api.run, **body}
            c.request("POST", "/local/club" + path, json.dumps(payload), api.headers)
            r = c.getresponse()
            data = json.loads(r.read())
            require(r.status == expected, f"{path} {body.get('action')}: {r.status} expected {expected}")
            token = r.getheader("X-Club-Session")
            if expected != 200:
                require(set(data) == {"error"} and not token, "Failed request disclosed data")
            elif token:
                require(body.get("action") in ("verify", "logout"), "Unexpected session")
                if token == "clear":
                    api.headers.pop("X-Club-Session", None)
                else:
                    require(len(token) == 64 and token not in json.dumps(data), "Unsafe ticket")
                    api.headers["X-Club-Session"] = token
            return data
        finally:
            c.close()

    state = send(action="read", actor="owner")
    initial = state["choices"]
    require(not api.read("player").get("clientPartition"), "Unsigned calendar received a personal slot")
    for path in ("/play", "/lines"):
        require(not send(path, actor="player", requirePublic=True).get("clientPartition"),
                "Unsigned board received a personal slot")
        send(path, actor="player", requireClient=True, expected=403)
        send(path, actor="guest", requireClient=True, requirePublic=True, expected=400)
        send(path, actor="admin", requirePublic=True, expected=400)
        send(path, actor="player", clientPartition=str(uuid4()), expected=400)
    send("", actor="admin", requireClient=True, expected=400)
    send("", actor="admin", requirePublic=True, expected=400)
    send("", actor="coach", requirePublic=True, expected=400)
    send("", actor="guest", requirePublic=True, requireClient=True, expected=400)
    require(not send("", actor="player", requirePublic=True)["calendar"].get("clientPartition"),
            "Public read received a personal calendar")
    send("", actor="player", clientPartition=str(uuid4()), expected=400)
    send("", actor="player", requireClient=True, expected=403)
    sample = dict(run=api.run, number="MG-0042")
    send("/receipt", actor="player", query=sample, expected=403)
    send("/receipt", actor="admin", query=sample, expected=400)
    send("/receipt", actor="player", query=sample, clientPartition=str(uuid4()), expected=400)
    routes = dict(initial, email=False, sms=True, requireCode=True, localPay=False, yooKassa=True, tBank=True)

    def save(choices):
        nonlocal state
        cmd = dict(actor="owner", action="save", revision=state["revision"], key=str(uuid4()), choices=choices)
        state = send(**cmd)
        require(state["revision"] == cmd["revision"] + 1 and state["choices"] == choices, "Settings lost")
        require(send(**cmd) == state, "Save replay created another revision")
        send(**dict(cmd, key=str(uuid4())), expected=409)
        send(**dict(cmd, choices=dict(choices, tBank=not choices["tBank"])), expected=400)

    bad = dict(actor="owner", action="save", revision=state["revision"], key=str(uuid4()), choices=routes)
    send(**dict(bad, actor="player"), expected=403)
    send(**dict(bad, actor="admin"), expected=403)
    send(**dict(bad, tenant=2), expected=400)
    send(**dict(bad, run=str(uuid4())), expected=409)
    send(**dict(bad, choices=dict(routes, sms=False)), expected=400)
    send(**dict(bad, choices=dict(routes, bank="unknown")), expected=400)
    save(routes)
    send("", actor="player", requirePublic=True, expected=403)
    for path in ("", "/lines", "/play"):
        send(path, actor="player", expected=403)
    send("/channels", actor="player", action="read", expected=403)
    start = dict(actor="player", action="start", revision=state["revision"], method="sms")
    send(**dict(start, method="email"), expected=403)
    old = send(**start)
    send(actor="player", action="cancel", challenge=old["challenge"])
    send(actor="player", action="verify", code=old["inbox"], challenge=old["challenge"], expected=409)
    code = send(**start)
    confirm = dict(actor="player", action="verify", code=code["inbox"], challenge=code["challenge"])
    send(**dict(confirm, actor="guest"), expected=409)
    require(send(**confirm)["signedIn"] == "player", "Wrong player")
    send("/channels", actor="player", action="read")
    send("/channels", actor="guest", action="read", expected=403)
    send(**confirm, expected=409)
    for path in ("", "/lines", "/play"):
        send(path, actor="guest", expected=403)
        send(path, actor="player")
    calendar = api.read("player")
    partition = calendar["clientPartition"]
    require(partition and send("", actor="player", requireClient=True)["calendar"]["clientPartition"] == partition,
            "Missing personal client calendar")
    require(calendar["providers"] == ["yookassa", "tbank"], "Route set lost")
    day = calendar["days"][-1]
    free = [s for s in calendar["slots"] if s["date"] == day and s["available"] and s["withCoach"]]
    # Only the middle slot is the service paid for. A later move must not invalidate that sale.
    target = next((s for s in free[3:] if s["coachedPrice"] == free[0]["coachedPrice"]), None)
    require(target is not None, "Need two equal-priced slots besides the two games")
    book = command("book", **choice(calendar, day, free[1]["start"], free[1]["court"]))
    send("", actor="player", requirePublic=True, command=book, expected=403)
    require(send("", actor="player", requireClient=True, lookup=book)["result"] is None,
            "A public command was written before checking the personal login")
    booked = send("", actor="player", command=book, requireClient=True)["result"]
    send("", actor="player", requirePublic=True, command=book, expected=403)
    send("", actor="player", requirePublic=True, lookup=book, expected=403)
    send("", actor="player", requirePublic=True, lookup=book, run=str(uuid4()), expected=403)
    require(send("", actor="player", lookup=book, requireClient=True)["result"] == booked,
            "Personal client lookup did not recover the booking")
    before = command("move", booked, expectedCourtPrice=target["price"],
                     **choice(calendar, day, target["start"], target["court"], True))
    moved = api.post("player", before)["result"]
    pay = command("pay", moved, provider="yookassa")
    send("", actor="player", requirePublic=True, command=pay, expected=403)
    require(send("", actor="player", requireClient=True, lookup=pay)["result"] is None,
            "A public payment was applied after login")
    print("D2 profile: refused public book, replay, lookup, stale run and simulated payment under a personal login.")
    for route in (None, "local", "unknown"):
        api.post("player", dict(pay, provider=route), statuses=(409,))
    paid = api.post("player", pay)
    require(find(paid["calendar"], paid["result"])["provider"] == "yookassa", "Payment provider lost")
    query = dict(run=api.run, number=booked["number"])
    send("/receipt", actor="guest", query=query, expected=403)
    send("/receipt", actor="player", query=dict(query, run=str(uuid4())), expected=409)
    original = dict(id=booked["id"], number=booked["number"], kind="book", date=book["date"],
                    start=book["start"], court=book["court"], currentVersion=paid["result"]["version"],
                    price=dict(currency="RUB", court=book["price"], coach=None, total=book["price"]))
    require(send("/receipt", actor="player", query=query) ==
            dict(run=api.run, clientPartition=partition, receipt=original), "Wrong personal receipt after move and payment")

    def game(slot, fee):
        terms = dict(minimum=1, capacity=2, cutoffMinutes=60, fee=fee,
                     seats=dict(order="fifo", minutes=15, rejoin=True))
        create = command("create", date=day, start=slot["start"], court=slot["court"], coach=False, terms=terms)
        result = send("/play", actor="admin", command=create)
        return command("join", id=result["changed"], revision=1, fee=fee)

    join = dict(game(free[1], 50000), provider="tbank")
    # The game occupies the court. No player has joined it yet.
    line = send("/lines", actor="admin", command=command(
        "create", date=day, start=free[1]["start"], court=free[1]["court"], coach=False,
        policy=dict(order="fifo", minutes=15, rejoin=True)))
    wait = command("wait", id=line["changed"], revision=1)
    for path, action, field in (("/lines", wait, "waiting"), ("/play", join, "registered")):
        send(path, actor="player", requirePublic=True, expected=403)
        send(path, actor="player", requirePublic=True, command=action, expected=403)
        board = send(path, actor="player", requireClient=True)
        row = next(item for item in board["board"] if item["id"] == action["id"])
        require(board["clientPartition"] == partition and not row[field] and row["revision"] == 1,
                "Rejected queue action changed the board or the profile")
    send("/play", actor="player", command=dict(join, provider="local"), expected=409)
    joined = send("/lines", actor="player", command=wait, requireClient=True)
    require(any(r["id"] == wait["id"] and r["waiting"] for r in joined["board"]), "Missing court request")
    send("/lines", actor="player", command=wait, requirePublic=True, expected=403)
    send("/lines", actor="player", command=command("withdraw", id=wait["id"], revision=2), requireClient=True)
    seat = send("/play", actor="player", command=join, requireClient=True)
    send("/play", actor="player", command=join, requirePublic=True, expected=403)
    require(seat["clientPartition"] == joined["clientPartition"] == partition, "Queue login changed")
    save(dict(routes, tBank=False, yooKassa=False))
    require(api.read("player")["providers"] == [], "Disabled routes still available")
    require(api.post("player", pay)["result"] == paid["result"], "Old charge lost after routing change")
    api.post("player", dict(pay, provider="tbank"), statuses=(400,))
    require(send("/play", actor="player", command=join)["changed"] == seat["changed"], "Seat replay lost")
    send("/play", actor="player", command=dict(join, key=str(uuid4()), revision=2), expected=409)
    send("/play", actor="player", command=game(free[2], 0))
    send("/play", actor="player", command=command("leave", id=join["id"], revision=2))
    after = command("move", paid["result"], expectedCourtPrice=free[0]["price"],
                    **choice(calendar, day, free[0]["start"], free[0]["court"], True))
    final = api.post("player", after)["result"]
    require(final["version"] == 4 and api.post("player", pay, lookup=True)["result"] == paid["result"],
            "Paid receipt changed after the second move")
    cancel = api.post("player", command("cancel", final))["result"]
    until = time.monotonic() + 32
    while True:
        row = find(api.read("player"), cancel)
        games = send("/play", actor="player")["board"]
        game_row = next(g for g in games if g["id"] == join["id"])
        if row["payment"] == "refunded" and game_row["refunded"] == 50000:
            break
        require(time.monotonic() < until, "Disabled providers blocked an existing refund")
        time.sleep(0.6)
    require(row["provider"] == "yookassa", "Refund used another route")
    report = send("/report", actor="finance", date=day)
    for route, label, amount, seat_row in (("tbank", "Т-Банк", 50000, True),
                                           ("yookassa", "ЮKassa", before["price"], False)):
        hits = [r for r in report["rows"] if r["provider"] == route and r["seat"] == seat_row]
        require(len(hits) == 1 and hits[0]["price"] == amount and hits[0]["payment"] == "refunded"
                and hits[0]["matched"], "Finance lost the original provider")
        line = next(r for r in report["csv"].splitlines() if r.startswith(hits[0]["number"] + ";"))
        require(line.endswith(";" + label), "Wrong CSV provider")
    before = send(**dict(start, revision=state["revision"]))
    save(dict(routes, email=True, sms=False))
    send(actor="player", action="verify", code=before["inbox"], challenge=before["challenge"], expected=409)
    send("", actor="player", lookup=pay, expected=403)
    send("/play", actor="player", command=join, expected=403)
    fresh = send(**dict(start, revision=state["revision"], method="email"))
    send(actor="player", action="verify", challenge=fresh["challenge"], code=fresh["inbox"])
    last = api.headers["X-Club-Session"]
    send(actor="player", action="logout")
    api.headers["X-Club-Session"] = last
    send("", actor="player", expected=403)
    save(initial)
    # Optional code mode is public again. An in-flight signed command still requires the original login.
    for path, action in (("/lines", wait), ("/play", join)):
        send(path, actor="player", requireClient=True, command=action, expected=403)
        require(not send(path, actor="player", requirePublic=True).get("clientPartition"),
                "Public board inherited a signed client slot")
    print("D2 queues: signed and public reads, court wait, game seat, refused cross-mode writes and replays OK.")
    send("", actor="player", requireClient=True, lookup=book, expected=403)
    send("", actor="player", requireClient=True, command=book, expected=403)
    send("", actor="player", requireClient=True, lookup=book, run=str(uuid4()), expected=403)
    send("/receipt", actor="player", query=query, expected=403)
    print("D2 client receipt: original price after move and pay, guest, old run and optional login after logout denied.")
    require(not api.read("player").get("clientPartition"), "Public calendar inherited a signed client slot")
    print("Payment origin: book, move, pay, move, disabled provider, replay, finance and refund OK.")
    print("LocalClub options: roles, revision conflicts, codes, sessions, provider choice, replay and refunds OK.")
