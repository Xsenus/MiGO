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
        print("Open Play: named coach, conflict with ordinary booking, restart, other club and same key OK.")
        return
    board = post("/play", dict(actor="admin"), admin)["board"]
    require(assigned(board, game) == 6 and post("/play", request, admin)["changed"] == game,
            "Restart or suspension changed assignment or replay")
    # Coach 6 is suspended. Even after enrollment a new trainer cannot replace this choice.
    post("/play", dict(request, command=dict(create, key=str(uuid4()), start="12:00")), admin, 409)
