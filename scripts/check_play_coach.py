"""Named Open Play assignments on the two synthetic saved LocalClub installations."""
from concurrent.futures import ThreadPoolExecutor
from threading import Barrier
from uuid import uuid4

from check_local_club import choice, command, require, slot


def assigned(board, game):
    row, = [r for r in board if r["id"] == game]
    return row["coachId"]


def check_game(api, post, admin, one, two, automatic):
    def play(cmd, status=200):
        return post("/play", dict(actor="admin", run=api.run, command=cmd), admin, status)

    calendar = api.read("player")
    day = calendar["days"][3]
    create = dict(automatic, key=str(uuid4()), date=day, start="10:00", coachId=6)
    require(slot(calendar, day, "10:00", 2)["availableCoaches"] == [5, 6], "Need two eligible coaches")
    first = play(create)
    game = first["changed"]
    require(assigned(first["board"], game) == 6 and play(create)["changed"] == game, "Named game not stable")
    play(dict(create, coachId=5), 400)
    play(dict(create, key=str(uuid4()), coach=False), 400)
    play(dict(create, key=str(uuid4()), coachId=0), 400)
    play(dict(automatic, key=str(uuid4()), coachId=5), 409)  # day off
    play(dict(create, key=str(uuid4()), start="14:00", coachId=5), 409)  # shift end
    play(dict(create, key=str(uuid4()), court=1), 409)  # no fallback to coach 5
    play(dict(create, key=str(uuid4()), court=3, coachId=3), 409)  # not a trainer
    play(command("cancel", id=game, revision=1, coachId=6), 400)
    post("/play", dict(actor="player", run=api.run, command=create), expected=403)
    post("/play", dict(actor="admin", run=api.run, command=create), one, 403)
    public = post("/play", dict(actor="player"))["board"]
    require(all(g.get("coachId") is None for g in public), "Private staff number in player response")
    require(slot(api.read("player"), day, "10:00", 1)["availableCoaches"] == [5], "Wrong remaining coach")
    for device, expected in ((one, []), (two, [(day, "10:00", 2, 6)])):
        own = post("", dict(actor="coach"), device)["calendar"]["bookings"]
        require([(b["date"], b["start"], b["court"], b["coachId"]) for b in own
                 if b["game"] and b["id"] == game] == expected, "Wrong personal schedule")

    gate = Barrier(2, timeout=8)
    def attempt(kind):
        gate.wait()
        if kind == "game":
            return play(dict(create, key=str(uuid4()), start="11:00"), (200, 409)).get("changed")
        cmd = command("book", coachId=6, **choice(calendar, day, "11:00", 1, True))
        return api.post("player", cmd, statuses=(200, 409)).get("result", None)

    with ThreadPoolExecutor(2) as pool:
        results = list(pool.map(attempt, ("game", "booking")))
    require(sum(bool(r) for r in results) == 1, "Game and booking must not share the coach")
    board = post("", dict(actor="admin"), admin)["calendar"]
    rows = [b for b in board["bookings"] if (b["date"], b["start"]) == (day, "11:00")]
    winner = results[0] or results[1]["id"]
    require(len(rows) == 1 and rows[0]["id"] == winner and rows[0]["coachId"] == 6 and
            slot(board, day, "11:00", 3)["availableCoaches"] == [5], "Lost winner or changed the other coach")
    return create, game


def verify_game(api, post, admin, saved, *, other=False):
    create, game = saved
    request = dict(actor="admin", run=api.run, command=create)
    if other:
        require(not post("/play", dict(actor="admin"), admin)["board"], "Foreign games in new club")
        post("/play", dict(request, command=command("cancel", id=game, revision=1)), admin, 403)
        local = post("/play", request, admin)
        require(local["changed"] != game and len(local["board"]) == 1 and
                assigned(local["board"], local["changed"]) == 6, "Shared game key crossed clubs")
        check_pages(api, post, admin, game, local["changed"])
        print("Open Play: named coach, conflict with ordinary booking, restart, other club and same key OK.")
        return
    board = post("/play", dict(actor="admin"), admin)["board"]
    require(assigned(board, game) == 6 and post("/play", request, admin)["changed"] == game,
            "Restart or suspension changed assignment or replay")
    # Coach 6 is suspended. Even after enrollment a new trainer cannot replace this choice.
    post("/play", dict(request, command=dict(create, key=str(uuid4()), start="12:00")), admin, 409)


def check_pages(api, post, admin, foreign, first):
    """Keep the original reservation visible across a tie at the old 100-game boundary."""
    days = api.read("player")["days"]

    def page(cursor=None, cmd=None, *, public=False, expected=200):
        body = dict(actor="player" if public else "admin", run=api.run, command=cmd)
        if cursor:
            body["from"] = cursor
        return post("/play", body, None if public else admin, expected)

    def create(day, hour, court, coach=None):
        return command("create", date=day, start=f"{hour:02}:00", court=court, coach=coach is not None,
                       coachId=coach, terms=dict(minimum=2, capacity=4, cutoffMinutes=60, fee=45000,
                                                seats=dict(order="fifo", minutes=15, rejoin=True)))
    require(page(foreign) == page(), "A different installation supplied the cursor")
    page("00000000-0000-0000-0000-000000000000", expected=400)
    post("/play", {"actor": "admin", "run": str(uuid4()), "from": first}, admin, 409)
    free = [(day,h,c) for day in days[1:4] for h in range(9,21) for c in range(1,4)
            if (day,h,c) != (days[3],10,2)]
    ids = {first}
    created = {}
    for fields in free[:98]:
        item = create(*fields)
        game = page(cmd=item)["changed"]
        ids.add(game)
        created[game] = item
    gate = Barrier(2, timeout=8)

    def publish(court):
        cmd = create(days[6], 17, court, court+4)
        gate.wait()
        reply = page(cmd=cmd)
        require(assigned(reply["board"], reply["changed"]) == court+4, "Missing game confirmation")
        return reply["changed"], cmd

    with ThreadPoolExecutor(2) as pool:
        commands = dict(pool.map(publish, [1,2]))
    ids.update(commands)
    start = page()
    require(len(start["board"]) == 100 and not start["previous"] and len(ids) == 101, "Wrong first page")
    tail = page(start["next"])
    last, = tail["board"]
    require(last["id"] == start["next"] and tail["next"] is None and last["id"] in commands,
            "Missing tail or wrong cursor")
    require([start["board"][-1]["id"], last["id"]] == sorted(commands), "Wrong tie order across pages")
    require(page(tail["previous"]) == start, "Back navigation changed the first page")
    require(ids == {r["id"] for r in start["board"] + tail["board"]}, "Missing or duplicate game")
    require(page(cmd=commands[last["id"]])["board"] == tail["board"], "Command replay lost its page")
    middle = start["board"][49]["id"]
    replay = page(start["next"], created[middle])
    require(replay["changed"] == middle and replay["board"] == start["board"]
            and replay["from"] is None and replay["previous"] is None and replay["next"] == start["next"],
            "Replay opened a sliding window instead of the original page")
    require(page(replay["next"]) == tail, "Next after replay skipped the original boundary")
    public = page(start["next"], public=True)["board"]
    require(len(public) == 1 and public[0]["id"] == last["id"] and public[0]["coachId"] is None
            and public[0]["participants"] is None, "Invalid player page")
    join = command("join", id=last["id"], revision=last["revision"], fee=45000)
    purchase = page(last["id"], join, public=True)
    require(purchase["board"][0]["registered"] and page(cmd=join, public=True) == purchase,
            "Paid seat replay changed with cursor")
    require(page()["board"] == start["board"] and page(last["id"])["board"][0]["count"] == 1,
            "Other games or seat count changed")
    guest = post("/play", {"actor": "guest", "run": api.run, "from": last["id"]})["board"]
    require(len(guest) == 1 and guest[0]["id"] == last["id"] and guest[0]["count"] == 1
            and not guest[0]["registered"] and guest[0]["coachId"] is None
            and guest[0]["participants"] is None, "Guest saw the player's place or staff assignment")
    print("Open Play pages: 101 games, concurrent boundary tie, replay, payment, guest and isolated cursors OK.")
