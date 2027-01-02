"""One physical court or court + coach, independently of event seat offers."""
from concurrent.futures import ThreadPoolExecutor
from http.client import HTTPConnection
import json
from threading import Barrier
from uuid import uuid4


def check_wait(api):
    from check_local_club import choice, command, require, slot

    def send(actor, cmd=None, status=200, *, path="lines", gate=None, lookup=None):
        client = HTTPConnection("127.0.0.1", api.port, timeout=10)
        try:
            client.connect()
            if gate:
                gate.wait(timeout=8)
            payload = dict(actor=actor, run=api.run, command=cmd)
            if lookup is not None:
                payload["lookup"] = lookup
            body = json.dumps(payload)
            client.request("POST", "/local/club/" + path, body, api.headers)
            result = client.getresponse()
            reply = json.loads(result.read())
            require(result.status == status, f"Queue {actor} {cmd and cmd['action']}: {result.status}, want {status}")
            if status != 200:
                require(set(reply) == {"error"}, "Failure leaked the queue")
                return None
            require(reply["run"] == api.run and reply["key"] == (cmd and cmd["key"]), "Unbound queue reply")
            if actor != "admin":
                require(all(r["nominees"] is None for r in reply["board"]), "Player could see waitlist")
            return reply["board"]
        finally:
            client.close()

    def action(name, row, **fields):
        return command(name, id=row["id"], revision=row["revision"], **fields)

    free = api.read("player")
    day = free["days"][6]
    moment = dict(date=day, start="12:00")
    court = dict(**moment, court=1)
    policy = dict(order="fifo", minutes=10, rejoin=False)
    create = command("create", **court, coach=True, policy=policy)
    bundle = choice(free, day, "12:00", 1, True)
    trainer = choice(free, day, "12:00", 2, True)
    plain = choice(free, day, "12:00", 1)
    send("coach", status=403)
    send("owner", status=403)
    send("guest", create, 403)
    send("admin", {**create, "tenant": 2}, 400)
    send("admin", {**create, "policy": None}, 400)
    send("admin", {**create, "policy": {**policy, "minutes": 0}}, 400)
    send("admin", create, 409)
    repair = api.write("admin", command("repair", **court))
    lesson = api.write("player", command("book", **trainer))
    line, = send("admin", create)
    require(send("admin", create) == [line], "Repeated queue creation changed the target")
    send("admin", {**create, "court": 2}, 400)
    send("admin", {**create, "key": str(uuid4())}, 409)
    first = action("wait", line)
    queued, = send("guest", first)
    require(send("guest", first) == [queued] and queued["waiting"], "Repeated join changed the queue")
    send("admin", action("wait", queued), 403)
    second, = send("player", action("wait", queued))
    require(second["waitingCount"] == 2, "Lost the second participant")
    api.write("admin", command("cancel", repair))
    require(send("guest")[0]["offer"] is None, "A court by itself cannot fulfil the bundle")
    require(slot(api.read("player"), day, "12:00", 1)["available"], "Incomplete bundle locked the court")
    separate = api.write("player", command("book", **plain))
    mixed, = send("player")
    require(mixed["waiting"] and not mixed["booked"] and not mixed["offer"],
            "A lesson on another court made this queue look booked")
    api.write("player", command("cancel", separate))
    api.write("player", command("cancel", lesson))
    # A direct booking in the interval before the next refresh must not bypass FIFO.
    api.post("player", command("book", **plain), statuses=(409,))
    gate = Barrier(4)
    with ThreadPoolExecutor(max_workers=4) as pool:
        boards = list(pool.map(lambda _: send("guest", gate=gate), range(4)))
    offered, = boards[0]
    require(offered["offer"] and all(board == boards[0] for board in boards), "Refresh duplicated an offer")
    token = offered["offer"]["id"]
    for actor in ("player", "admin"):
        require(token not in json.dumps(send(actor)), "Invitation was disclosed to another profile")
    for details in (bundle, plain, trainer):
        api.post("player", command("book", **details), statuses=(409,))
    api.post("admin", command("repair", **court), statuses=(409,))
    send("admin", command("create", **court, coach=False, terms=dict(minimum=1, capacity=2,
         cutoffMinutes=60, fee=45000, seats=policy)), 409, path="play")
    for actor, details in (("player", bundle), ("guest", plain), ("guest", trainer), ("guest", {**bundle, "price": 0})):
        api.post(actor, command("book", **details, invitation=token), statuses=(409,))
    send("player", action("decline", offered, offer=token), 409)
    require(send("guest")[0] == offered, "Invalid command consumed a hold")
    refused, = send("guest", action("decline", offered, offer=token))
    require(not refused["canRejoin"], "No-rejoin policy was lost")
    send("guest", action("wait", refused), 409)
    api.post("guest", command("book", **bundle, invitation=token), statuses=(409,))
    next_offer = send("player")[0]["offer"]["id"]
    require(token != next_offer, "Reused an invitation")
    accept = command("book", **bundle, invitation=next_offer)
    gate = Barrier(2)
    with ThreadPoolExecutor(max_workers=2) as pool:
        replies = list(pool.map(lambda _: api.post("player", {**accept, "key": str(uuid4())},
                                                  statuses=(200, 409), gate=gate), range(2)))
    winners = [r for r in replies if r.get("result")]
    require(len(winners) == 1, "Parallel answers did not produce exactly one receipt")
    accept["key"] = winners[0]["key"]
    booking = api.write("player", accept)
    require(booking["payment"] == "unpaid" and booking["coach"] and booking["price"] == bundle["price"],
            "A queue changed the ordinary booking or payment rules")
    receipt = api.post("player", accept, lookup=True)
    require(receipt["result"] == winners[0]["result"], "Missing acceptance receipt")
    require(receipt.get("receiptPrice") == winners[0].get("receiptPrice") ==
            dict(currency="RUB", court=120000, coach=80000, total=200000), "Invitation price differs from booking")
    owned = send("player")[0]
    require(owned["booked"] and not send("guest")[0]["booked"], "Own reservation projection escaped its profile")
    send("player", action("wait", owned), 409)
    api.post("player", {**accept, "invitation": token}, statuses=(400,))
    api.write("player", command("cancel", booking))
    api.post("player", command("book", **bundle, invitation=next_offer), statuses=(409,))
    require(slot(api.read("guest"), day, "12:00", 1)["withCoach"], "A late answer created a booking")
    # Manual selection can intentionally skip the first applicant. It does not create a payment.
    other = dict(**moment, court=3)
    closed = api.write("admin", command("repair", **other))
    manual = command("create", **other, coach=False, policy=dict(order="manual", minutes=1, rejoin=True))
    row = send("admin", manual)[1]
    send("admin", status=403, lookup=manual)
    row = send("guest", action("wait", row))[1]
    row = send("player", action("wait", row))[1]
    invite = action("invite", row, nominee="player")
    send("admin", invite, 409)
    api.write("admin", command("cancel", closed))
    require(send("admin")[1]["free"], "Manual queue self-assigned the slot")
    send("admin", invite)
    send("admin", status=403, lookup=invite)
    require(send("guest")[1]["offer"] is None and send("player")[1]["offer"], "Wrong manual recipient")
    print("Court wait: bundled availability, FIFO, manual, privacy, expiry guard, single receipt and replay OK.")
