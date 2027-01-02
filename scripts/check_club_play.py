"""Shared synthetic court, two independent clients and one available seat."""
from concurrent.futures import ThreadPoolExecutor
from http.client import HTTPConnection
import json
import time
from threading import Barrier
from uuid import uuid4


def check_play(api):
    from check_local_club import choice, command, require, slot

    def send(actor, cmd=None, *, status=(200,), gate=None, run=None, lookup=None):
        client = HTTPConnection("127.0.0.1", api.port, timeout=10)
        try:
            client.connect()
            if gate:
                gate.wait(timeout=8)
            payload = dict(actor=actor, run=run or api.run, command=cmd)
            if lookup is not None:
                payload["lookup"] = lookup
            body = json.dumps(payload)
            client.request("POST", "/local/club/play", body, api.headers)
            result = client.getresponse()
            raw = result.read()
            require(result.status in status, f"Play {actor} {cmd and cmd['action']}: {result.status}")
            reply = json.loads(raw)
            if result.status == 200:
                require(reply["run"] == api.run and reply["key"] == (cmd and cmd["key"]), "Unbound game reply")
                if actor != "admin":
                    require(all(row["participants"] is None and row["nominees"] is None for row in reply["board"]),
                            "Game revealed a private roster")
            else:
                require(set(reply) == {"error"}, "Play error exposed private data")
            return reply
        finally:
            client.close()

    def action(name, row, **fields):
        return command(name, id=row["id"], revision=row["revision"], **fields)

    free = api.read("player")
    day = free["days"][6]
    create = command("create", date=day, start="18:00", court=2, coach=True, terms=dict(
        minimum=1, capacity=1, cutoffMinutes=60, fee=45000, seats=dict(order="fifo", minutes=15, rejoin=True)))
    send("coach", status=(403,))
    send("player", create, status=(403,))
    send("admin", {**create, "tenant": 2}, status=(400,))
    send("admin", {**create, "coachId": 5}, status=(400,))  # no personal accounts in this demo
    send("admin", create, run=str(uuid4()), status=(409,))
    first = send("admin", create)
    game = first["board"][0]
    require(send("admin", lookup=create, status=(403,)) == {"error": "denied"},
            "The shared demo role gained access to game creation receipts")
    require(send("admin", lookup=action("invite", game, nominee="guest"), status=(403,)) == {"error": "denied"},
            "The shared demo role gained access to seat invitations")
    for decision in ("cancel", "hold"):
        require(send("admin", lookup=action(decision, game), status=(403,)) == {"error": "denied"},
                "The shared demo role gained access to an administrator journal")
    require(len(first["board"]) == 1 and game["count"] == 0 and game["id"] == first["changed"], "Invalid event")
    require(send("admin", create)["changed"] == game["id"], "Game retry duplicated the reservation")
    send("admin", {**create, "court": 3}, status=(400,))
    send("admin", {**create, "key": str(uuid4())}, status=(409,))
    calendar = api.read("admin")
    reservation = next(b for b in calendar["bookings"] if b["id"] == game["id"])
    require(reservation["game"] and not reservation["canChange"] and not reservation["canAttend"],
            "An ordinary calendar command can alter the event")
    api.post("admin", command("cancel", reservation), statuses=(409,))
    require(not slot(calendar, day, "18:00", 2)["available"] and not slot(calendar, day, "18:00", 1)["withCoach"],
            "Event failed to reserve both resources")
    for court, coach in ((2, False), (1, True)):
        api.post("guest", command("book", **choice(free, day, "18:00", court, coach)), statuses=(409,))
    send("player", action("join", game, fee=1), status=(409,))
    gate = Barrier(2)
    actors = ("player", "guest")
    claims = [action("join", game, fee=45000) for _ in actors]
    with ThreadPoolExecutor(max_workers=2) as pool:
        replies = list(pool.map(lambda i: send(actors[i], claims[i], status=(200, 409), gate=gate), range(2)))
    winners = [i for i, reply in enumerate(replies) if reply.get("changed")]
    require(len(winners) == 1, "Seat count escaped the capacity bound")
    i = winners[0]
    first, other = actors[i], actors[1-i]
    full = send(first, claims[i])["board"][0]
    require(full["count"] == 1 and full["registered"], "Duplicate join changed the roster")
    queued = send(other, action("wait", full))["board"][0]
    leave = action("leave", queued)
    left = send(first, leave)["board"][0]
    require(left["refunds"] == 45000 and left.get("refunded") == 0 and left["offer"] is None,
            "A withdrawal must request, not confirm, a private refund")
    require(send(first, leave)["board"][0] == left, "Repeated withdrawal changed its effect")
    offered = send(other)["board"][0]
    accept = action("accept", offered, offer=offered["offer"]["id"], fee=45000)
    send(first, accept, status=(409,))
    send(first, action("join", offered, fee=45000), status=(409,))
    require(send(other, accept)["board"][0]["registered"], "Recipient could not accept")
    require(send(other, accept)["board"][0]["count"] == 1, "Offer retry exceeded capacity")
    require(not slot(api.read("player"), day, "18:00", 2)["available"], "Leaving a seat freed the court")
    client = HTTPConnection("127.0.0.1", api.port, timeout=10)
    try:
        client.request("POST", "/local/club/report", json.dumps(dict(actor="finance", date=day)), api.headers)
        result = client.getresponse()
        require(result.status == 200, "Missing game report")
        raw = result.read().decode()
        report = json.loads(raw)
        require(report["total"] == dict(collected=90000, refunded=0, review=0, requested=45000,
                                        net=90000, discrepancies=0), "Pending refund counted as completed")
        tickets = report["rows"]
        require(len(tickets) == 2 and [r["payment"] for r in tickets] == ["requested", "paid"]
                and len({r["number"] for r in tickets}) == 2
                and all(r["seat"] and r["matched"] and r["number"].startswith("OP-")
                        and report["csv"].count(r["number"]) == 1 for r in tickets), "Seat records duplicated")
        require("Запрошен возврат" in report["csv"] and "Возвращено" not in report["csv"]
                and not any(x in raw for x in ("player", "guest", "Саша", "Женя", game["id"], accept["offer"])),
                "Seat report exposed personal data or falsely confirmed refund")
    finally:
        client.close()
    # Calendar reads do not process jobs. Wait only for this dedicated local inbox.
    deadline = time.monotonic() + 8
    while True:
        def notices(actor):
            return [n["kind"] for n in api.read(actor)["notices"]
                    if n["date"] == day and n["start"] == "18:00" and n["court"] == 2]
        recipient, withdrawn = notices(other), notices(first)
        if "seat_offer" in recipient and "refund_requested" in withdrawn:
            break
        require(time.monotonic() < deadline, "No local delivery after roster commit")
        time.sleep(0.15)
    require(recipient == ["seat_offer"] and withdrawn == ["refund_requested"] and not notices("admin"),
            "Private local notice missing, duplicated or sent to the wrong role")
    deadline = time.monotonic() + 26
    while True:
        updated = send(first)["board"][0]
        if updated["refunded"] == 45000:
            break
        require(time.monotonic() < deadline, "Missing mock seat confirmation")
        time.sleep(0.5)
    require(updated["refunds"] == 0 and updated["count"] == 1 and not updated["registered"]
            and updated["revision"] == send(other)["board"][0]["revision"], "Unexpected game change on refund")
    require(send(other)["board"][0]["refunded"] == 0 and send("admin")["board"][0]["refunded"] == 45000,
            "A new occupant inherited the previous seat refund")
    require(send(first, leave)["board"][0] == updated, "Replayed exit reissued a refund")
    print("Open Play: atomic calendar claims, last seat, queue, private invitation, replay and refund ACK OK.")
