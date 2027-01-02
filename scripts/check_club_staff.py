"""Private LocalClub: separate staff identities, access, audit and session lifetime."""
from http.client import HTTPConnection
import json
from uuid import UUID, uuid4

from check_local_club import Club, choice, require


def staff_client(api, codes):
    def post(path, body, who=None, expected=200, *, channel=None, pair=None, recovery=None, require_code=False):
        headers = dict(api.headers)
        if recovery is not None:
            headers["X-Club-Recovery"] = recovery
        if channel is not None:
            headers["X-Club-Channel"] = channel
        if pair is not None:
            headers["X-Club-Pair"] = pair
        if who:
            headers.update({"X-Club-Staff": who[0], "X-Club-View": who[1]})
        c = HTTPConnection("127.0.0.1", api.port, timeout=10)
        try:
            c.request("POST", "/local/club"+path, json.dumps(body), headers)
            r = c.getresponse()
            if expected == 404:
                problem = json.loads(r.read())
                require(r.status == problem.get("status") == 404 and problem.get("code") == "not_found"
                        and set(problem) == {"type", "title", "status", "code", "traceId"}
                        and not r.getheader("X-Club-Channel")
                        and not r.getheader("X-Club-Staff"), "Channel login should be absent")
                return
            result = json.loads(r.read())
            require(r.status in (expected if isinstance(expected, tuple) else (expected,)), f"{path} {body.get('action')}: {r.status} expected {expected}")
            if path in ("/staff/links/approve", "/staff/channel/client"):
                require(not any(r.getheader("X-Club-" + name) for name in
                                ("Staff", "View", "Session", "Recovery", "Pair", "Channel"))
                        and r.getheader("Cache-Control") == "no-store", "Link approval granted access")
            if path == "/staff/recovery/client":
                continuation = r.getheader("X-Club-Recovery")
                require(not any(r.getheader("X-Club-" + name) for name in ("Staff", "View", "Session", "Channel"))
                        and not r.getheader("Set-Cookie") and r.getheader("Cache-Control") == "no-store",
                        "Recovery must not grant access")
                if body.get("action") == "review" and r.status == 200:
                    require(continuation and len(continuation) == 32 and continuation not in json.dumps(result),
                            "Expected separate client continuation")
                    return result, continuation
                require(not continuation, "Unexpected continuation")
            ticket = r.getheader("X-Club-Channel")
            if path == "/staff/channel/request" and r.status == 200:
                number = result["number"]
                require(set(result) == {"number", "expires", "code"} and result["code"] is require_code
                        and isinstance(number, str) and len(number) == 8 and number.isdigit()
                        and ticket and len(ticket) == 32 and ticket not in json.dumps(result)
                        and not r.getheader("X-Club-Staff") and r.getheader("Cache-Control") == "no-store",
                        "Unexpected linked browser request")
                return ticket, number
            if ticket:
                require(path == "/staff/channel/start" and r.status == 200 and result == {"signedIn": False}
                        and r.getheader("Cache-Control") == "no-store" and not r.getheader("X-Club-Staff")
                        and len(ticket) == 32, "Unexpected channel authorization")
                return ticket
            if r.status != 200:
                require(set(result) == {"error"} and not r.getheader("X-Club-Staff"), "Refusal leaked data")
            customer = r.getheader("X-Club-Session")
            if customer:
                require(expected == 200 and path == "/options" and body["action"] in ("verify", "logout")
                        and customer not in json.dumps(result), "Invalid customer ticket")
                if customer == "clear":
                    api.headers.pop("X-Club-Session", None)
                else:
                    api.headers["X-Club-Session"] = customer
            if body.get("action") in ("login", "switch") and r.status == 200:
                handle = r.getheader("X-Club-Staff")
                if result.get("signedIn") is False:
                    require(not handle and body["action"] == "login" and set(result) == {"signedIn", "roles"},
                            "Unconfirmed selection received a device")
                    return result
                require(handle and handle not in json.dumps(result) and (not body.get("code") or body["code"] not in json.dumps(result))
                        and (not channel or channel not in json.dumps(result)),
                        "Private login material in payload")
                return handle, result["view"]
            return result
        finally:
            c.close()

    def login(index, expected=200, previous=None):
        return post("/staff", dict(action="login", code=codes[index]), previous, expected)

    return post, login


def customer_login(api, post, actor, expected=200):
    state = post("/options", dict(actor=actor, action="read"))
    api.run = state["run"]
    code = post("/options", dict(actor=actor, action="start", run=api.run, revision=state["revision"], method="email"))
    verified = post("/options", dict(actor=actor, action="verify", code=code["inbox"], challenge=code["challenge"],
                                     run=api.run), expected=expected)
    if expected == 200:
        require(verified["signedIn"] == actor and "X-Club-Session" in api.headers, "Missing customer session")


def require_codes(api, post, owner):
    state = post("/options", dict(actor="owner", action="read"), owner)
    choices = dict(state["choices"], requireCode=True)
    post("/options", dict(actor="owner", action="save", key=str(uuid4()), revision=state["revision"],
                          choices=choices, run=api.run), owner)


def check_staff(port, key, codes, roster, change_access):
    api = Club(port, key)
    calendar = api.read("player")
    days = calendar["days"]
    post, login = staff_client(api, codes)
    post("/staff", dict(action="login", code="0"*24), expected=403)
    post("/staff", dict(action="login", code=codes[2], actor="owner"), expected=400)
    post("/staff", dict(action="login", code=codes[2], role="owner"), expected=400)
    post("/staff", dict(action="login", code=codes[2], venue=2), expected=400)
    users = [login(n) for n in range(len(roster))]
    partitions = {}
    for user, (actor, _, label) in zip(users, roster, strict=True):
        current = post("/staff", dict(action="current"), user)
        expected = dict(signedIn=True, actor=actor, name=label, view=user[1], personalDevices=True,
                        **({"staffReissue": True} if actor == "owner" else {}))
        if actor == "admin":
            slot = current["calendarPartition"]
            require(str(UUID(slot)) == slot and UUID(slot).int and UUID(slot).hex not in user
                    and slot not in partitions.values(), "Calendar storage must be distinct from devices and peers")
            partitions[user] = slot
            expected["calendarPartition"] = slot
        require(current == expected, "Wrong confirmed employee")

    first, second, alice, bob, coach, _, finance, _ = users
    read = dict(action="read")
    routes = (
            ("", alice, "admin", coach), ("", coach, "coach", alice),
            ("/lines", alice, "admin", first), ("/play", bob, "admin", coach),
            ("/options", first, "owner", alice), ("/people", second, "owner", alice),
            ("/channels", bob, "admin", second), ("/tariffs", first, "owner", alice),
            ("/coach-pay", first, "owner", finance),
            ("/report", finance, "finance", first), ("/report", first, "owner", finance))
    probes = []
    for path, who, role, wrong in routes:
        request = dict(actor=role, **(read if path in ("/people", "/options", "/channels", "/tariffs", "/coach-pay") else {}))
        probes.append((path, request, who))
        post(path, request, who)
        post(path, request, None, 403)
        post(path, request, wrong, 403)
        post(path, request, (who[0], wrong[1]), 403)
    receipt_path = "/staff/receipt"
    empty = dict(run=api.run, number="MG-0001")
    probes.append((receipt_path, empty, alice))
    require(post(receipt_path, empty, alice) == dict(run=api.run, receipt=None), "Unexpected initial receipt")
    for wrong in (None, coach, finance, (alice[0], bob[1])):
        post(receipt_path, empty, wrong, 403)
    post("/tariffs", dict(actor="owner", venue=2, **read), first, 400)
    post("/tariffs", dict(actor="owner", staffId=2, **read), first, 400)
    people = post("/people", dict(actor="owner", **read), first)
    require({p["subject"] for p in people["cards"]} == {"player", "guest"}, "Legacy staff profiles visible")
    prior = dict(actor="admin", action="visits", run=api.run, subject="player", revision=1,
                 before="player/1/visits/2044-01-15T10:00/MG-0001")
    require(post("/people", prior, alice) == dict(prior, entries=[], earlier=None), "D2 directory history")
    for wrong in (None, coach, finance, first, (alice[0], bob[1])):
        post("/people", prior, wrong, 403)
    post("/people", dict(prior, subject="coach"), alice, 403)
    probes.append(("/people", prior, alice))
    post("/people", dict(actor="owner", action="archive", subject="coach", revision=1, reason="ended",
                         key=str(uuid4()), run=api.run), first, 403)
    post("/staff", dict(action="team"), bob, 403)
    team = post("/staff", dict(action="team"), first)["members"]
    require(len(team) == 8 and sum(m["self"] for m in team) == 1, "Wrong roster")
    post("/staff", dict(action="access", person=1, role="owner", revision=1, enabled=False), first, 409)

    require_codes(api, post, first)
    clients = []
    for role in ("player", "guest"):
        client = Club(port, key)
        visit, _ = staff_client(client, [])
        customer_login(client, visit, role)
        visit("", dict(actor=role))
        visit("", dict(actor="guest" if role == "player" else "player"), expected=403)
        clients.append((role, client, visit))

    # Change only D2 from a separate process. Check every staff surface,
    # including the attempted rotation of a still-valid local session.
    change_access("pause")
    for role, client, visit in clients:
        require(visit("/options", dict(actor=role, action="read"))["signedIn"] is None, "Inactive club showed identity")
        for path in ("", "/lines", "/play", "/channels"):
            visit(path, dict(actor=role, **(read if path == "/channels" else {})), expected=403)
        prior = client.headers["X-Club-Session"]
        customer_login(client, visit, role, 403)
        customer_login(client, visit, "guest" if role == "player" else "player", 403)
        require(client.headers["X-Club-Session"] == prior, "Failed profile change replaced the ticket")
    for path, request, who in probes:
        post(path, request, who, 403)
    post("/staff", dict(action="current"), coach, 403)
    post("/staff", dict(action="team"), first, 403)
    post("/staff", dict(action="access", person=3, role="admin", revision=1, enabled=False), first, 403)
    login(1, 403, previous=first)
    change_access("resume")
    for role, client, visit in clients:
        require(visit("/options", dict(actor=role, action="read"))["signedIn"] == role, "Customer rotation leaked")
        for path in ("", "/lines", "/play", "/channels"):
            visit(path, dict(actor=role, **(read if path == "/channels" else {})))
        visit("/options", dict(actor=role, action="logout", run=api.run))
        visit("", dict(actor=role), expected=403)
    require(post("/staff", dict(action="team"), first)["members"] == team, "Denied write or rotation committed")
    for path, request, who in probes:
        post(path, request, who)
    print("D2 tenant pause: player, guest and all staff routes denied, failed rotation rolled back, original sessions intact.")

    # Same key and even the exact same body must not replay a different person's result.
    shared = str(uuid4())
    policy = dict(actor="owner", action="policy", run=api.run, key=shared, revision=1,
                  policy=dict(adminEdit=True, sameDay=False))
    post("/tariffs", policy, first)
    post("/tariffs", policy, second, 409)
    other = dict(policy, revision=2, policy=dict(adminEdit=True, sameDay=True))
    post("/tariffs", other, second)
    require(post("/tariffs", policy, first)["saved"] == 2, "Owner replay crossed users")
    rule = {"from": days[1], "through": days[2], "days": list(range(1,8)), "court": 1,
            "start": 14, "end": 16, "price": 128000, "coach": 50000}
    add = dict(actor="admin", action="add", run=api.run, key=shared, revision=3, band=rule)
    post("/tariffs", add, alice)
    post("/tariffs", add, bob, 409)
    other = dict(add, revision=4, band=dict(rule, court=2))
    changes = post("/tariffs", other, bob)["history"]
    # Even identical keys and actions belong to the editor selected by the current D2 session.
    scopes = set()
    for who, change in ((first, policy), (second, dict(policy, revision=2)), (alice, add), (bob, other)):
        lookup = dict(actor=change["actor"], action="lookup", lookup=change["action"], run=api.run,
                      revision=change["revision"], key=shared)
        hit = post("/tariffs", lookup, who)
        scopes.add(hit["tariffPartition"])
        require(hit["saved"] == change["revision"] + 1 and hit["revision"] == 5, "Mixed editor receipts")
        post("/tariffs", dict(lookup, revision=change["revision"] + 1), who, 400)
    require(len(scopes) == 4, "Shared editor partition")
    require([(r["revision"], r["author"]) for r in changes] ==
            [(n+2, roster[n][2]) for n in reversed(range(4))], "Lost authorship")
    book = dict(action="book", key=shared, customer="player", **choice(calendar, days[1], "11:00", 1))
    body = dict(actor="admin", run=api.run, command=book)
    original = post("", body, alice)["result"]
    lookup = dict(actor="admin", run=api.run, lookup=book)
    require(post("", lookup, bob)["result"] is None, "Receipt crossed employees")
    another = post("", dict(body, command=dict(book, court=2)), bob)["result"]
    require(original != another and post("", lookup, alice)["result"] == original, "Conflicting receipts")

    by_id = dict(run=api.run, number=original["number"])
    by_time = dict(run=api.run, date=book["date"], start=book["start"], court=book["court"])
    receipt = dict(id=original["id"], number=original["number"], date=book["date"], start=book["start"],
                   court=book["court"], kind="book", currentVersion=1,
                   price=dict(currency="RUB", total=book["price"], court=book["price"], coach=None))
    for query in (by_id, by_time):
        require(post(receipt_path, query, alice) == dict(run=api.run, receipt=receipt), "Lost original quote")
        require(post(receipt_path, query, bob) == dict(run=api.run, receipt=None), "Peer saw another receipt")
    require(post(receipt_path, dict(by_time, court=2), bob)["receipt"]["id"] == another["id"],
            "Same time on another court returned the wrong booking")
    for invalid in (dict(by_id, court=1), dict(by_id, actor="admin"), dict(by_time, command=book),
                    dict(by_id, tenant=2), dict(by_id, venue=2), dict(by_id, staffId=4)):
        post(receipt_path, invalid, alice, 400)
    post(receipt_path, dict(by_id, run=str(uuid4())), alice, 409)
    post(receipt_path, by_id, first, 403)

    device = login(2)
    require(post(receipt_path, by_time, device)["receipt"] == receipt, "New session lost original receipt")
    require(device != alice, "Shared session")
    require(post("/staff", dict(action="current"), device)["calendarPartition"] == partitions[alice]
            and post("", lookup, device)["result"] == original, "New page lost the same employee's receipt")
    post("", dict(lookup, calendarPartition=partitions[alice]), bob, 400)
    post("/staff", dict(action="logout"), (device[0], alice[1]), 403)
    post("/staff", dict(action="logout"), device)
    post("/tariffs", add, device, 403)
    require(post("/tariffs", add, alice)["saved"] == 4, "Logout invalidated another device")
    extra = login(2)
    change = dict(action="access", person=3, role="admin", revision=1, enabled=False)
    post("/staff", change, bob, 403)
    post("/staff", change, first)
    post("/staff", change, second, 409)
    login(2, 403)
    for former in (alice, extra):
        post(receipt_path, by_id, former, 403)
        post("/staff", dict(action="current"), former, 403)
        post("", lookup, former, 403)
        post("/tariffs", add, former, 403)
    require(post("/tariffs", other, bob)["saved"] == 5, "Peer lost access")
    post("/staff", dict(change, enabled=True, revision=2), second)
    post("/tariffs", add, alice, 403)
    fresh = login(2)
    require(post("/staff", dict(action="current"), fresh)["calendarPartition"] == partitions[alice]
            and post("", lookup, fresh)["result"] == original, "Restored employee lost the pending receipt")
    require(post("/tariffs", add, fresh)["history"] == changes, "Changed audit after restoration")
    require(post(receipt_path, by_id, fresh)["receipt"] == receipt, "Reinstatement lost original receipt")
    rotated = login(3, previous=fresh)
    require(post("/staff", dict(action="current"), rotated)["calendarPartition"] == partitions[bob],
            "The active employee must select a different calendar partition")
    post("", lookup, fresh, 403)
    require(post("", dict(lookup, lookup=dict(book, court=2)), rotated)["result"] == another,
            "Same operation key in a different partition lost its own receipt")
    post(receipt_path, by_id, fresh, 403)
    require(post(receipt_path, by_id, rotated)["receipt"] is None, "A new administrator inherited a receipt")
    print("D2 original receipt: number and court time, new device, reinstatement, peer and revoked isolation OK.")
    print("D2 calendar: same profile recovered after new login and reinstatement, peer isolated, revoked denied.")
    post("/tariffs", add, fresh, 403)
    post("/tariffs", other, (rotated[0], fresh[1]), 403)
    require(post("/tariffs", other, rotated)["saved"] == 5, "Rotated login failed")
    # Move the second administrator's own booking, then refill its original court and hour.
    # The first number still identifies one historical price. The hour alone is now ambiguous.
    selected = choice(post("", dict(actor="admin"), rotated)["calendar"], days[1], "14:00", 2)
    move = dict(action="move", key=str(uuid4()), id=another["id"], version=1, **selected)
    updated = post("", dict(body, command=move), rotated)
    original_slot = dict(by_time, court=2)
    before = post(receipt_path, original_slot, rotated)["receipt"]
    require(before["number"] == another["number"] and before["currentVersion"] == 2
            and before["price"] == receipt["price"] and selected["price"] != book["price"]
            and updated["receiptPrice"]["total"] == selected["price"], "Move replaced the initial price")
    replacement = post("", dict(body, command=dict(book, key=str(uuid4()), court=2)), rotated)["result"]
    require(replacement["id"] != another["id"] and post(receipt_path, original_slot, rotated)["receipt"] is None
            and post(receipt_path, dict(by_id, number=another["number"]), rotated)["receipt"] == before,
            "Ambiguous court hour selected one original or lost the exact reference")
    print("D2 original receipt: after a move the old price held, rebooked time ambiguous, exact number retained.")
    print("Staff: eight identities, four roles, all routes, stale tabs, two devices, suspension, audit and replay OK.")
    from check_coach_pay import check_coach_pay
    customer_login(clients[0][1], clients[0][2], "player")
    check_coach_pay(post, first, second, clients[0][1], days, roster, change_access)
