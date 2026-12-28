"""Two simultaneous lessons and two approvals from independent staff clients."""
import csv
from io import StringIO
from uuid import uuid4

from check_club_state import check_roster
from check_local_club import choice, command, find, require


def check_coaches(api, post, login, owner, client, provider, channel, approve, personal, paid):
    # Reuse the paid lesson and the employee whose primary code just changed.
    people = (5, 9)
    original = {9: paid}
    method = dict(actor="coach", provider=provider)
    status = dict(actor="coach", action="status")
    signin = dict(action="login", assignment="coach")
    team = dict(action="team")
    sessions = {p: post("/staff", dict(signin, code=personal[p])) for p in people}
    pending = post("/staff/links", dict(method, action="start", request=str(uuid4())), sessions[5])
    intent, = [c["intent"] for c in pending["channels"] if c["provider"] == provider]
    require(post("/staff/links/approve", client.link(provider, intent, 5)) == {"accepted": True},
            "Missing approval for the other coach")
    hours = {5: [10, 17] * 7, 9: [11, 18] * 7}
    for person in people:
        post("/staff", dict(action="hours", role="coach", person=person, revision=1, hours=hours[person]), owner)
    roster = post("/staff", team, owner)["members"]
    day = paid[3]["date"]
    offer = choice(api.read("guest"), day, "13:00", 2, True)
    lesson = api.write("guest", command("book", coachId=5, **offer))
    payment = command("pay", lesson)
    result = api.post("guest", payment)["result"]
    original[5] = ("guest", payment, result, find(api.read("guest"), result))
    require(original[5][3]["price"] == lesson["price"] == offer["price"] and original[5][3]["payment"] == "paid"
            and original[5][3]["court"] == 2
            and original[5][2]["id"] != original[9][2]["id"], "Expected separate paid bookings")
    snapshots = {}
    admin = login(2)

    def snapshot(person, who):
        profile = post("/staff/links", status, who)
        binding, = [row for row in profile["channels"] if row["provider"] == provider]
        require(binding["confirmed"] and binding["version"], "Missing confirmed profile")
        calendar = post("", dict(actor="coach"), who)["calendar"]
        rows = (calendar["coaches"], calendar["bookings"])
        require(len(rows[0]) == len(rows[1]) == 1
                and rows[0][0]["id"] == person and rows[0][0]["hours"] == hours[person],
                "Wrong personal schedule or roster")
        actor, pay, receipt, record = original[person]
        board = post("", dict(actor="admin"), admin)["calendar"]
        for view in (calendar, board):
            row = find(view, receipt)
            require(row["date"] == day and row["start"] == "13:00" and row["coachId"] == person
                    and row["court"] == record["court"], "Journal and trainer assignment disagree")
        replay = api.post(actor, pay, lookup=True)
        require(replay["result"] == receipt and find(replay["calendar"], receipt) == record,
                "Original payment or receipt changed")
        other = 9 if person == 5 else 5
        require(api.post(actor, original[other][1], lookup=True)["result"] is None, "Foreign payment visible")

        return binding["version"], profile, rows

    for person, who in sessions.items():
        snapshots[person] = snapshot(person, who)
        post("/staff", dict(action="logout"), who)
        post("/staff", dict(action="current"), who, 403)
    require(snapshots[5][0] != snapshots[9][0], "Expected two separate bindings")
    code = provider == "Telegram"
    pairs = {p: post(channel+"/request", method, require_code=code) for p in people}
    require(all(a != b for a, b in zip(*pairs.values(), strict=True)), "Expected independent requests")
    for person in reversed(people):
        proof = approve(post, client, pairs[person][1], provider, "coach", person)
        require(post(channel+"/client", proof) == {"accepted": True}, "Expected independent consent")
    bodies = {p: dict(signin, code=personal[p]) if code else signin for p in people}
    for person, other in ((5, 9), (9, 5)):
        post(channel, bodies[person], expected=409, channel=pairs[other][0], pair=pairs[person][1])
    fresh = {}
    for person in people:
        body = bodies[person]
        ticket, number = pairs[person]
        fresh[person] = post(channel, body, channel=ticket, pair=number)
        post(channel, body, expected=409, channel=ticket, pair=number)
    for person, who in fresh.items():
        require(snapshot(person, who) == snapshots[person], "Binding or personal calendar changed")
        devices = post("/staff/devices", dict(actor="coach", action="list"), who)
        require(not devices["others"] and not devices["more"] and devices["current"]["method"] == provider,
                "Unexpected active device")
    # A shared personal code permits an explicit switch. It must not move
    # either lesson, change its price or leave the previous view active.
    finance = dict(actor="finance", date=day)
    switch = dict(action="switch", code=personal[9])
    coach = fresh[9]
    post("/report", finance, coach, 403)
    money = post("/staff", dict(switch, assignment="finance"), coach)
    post("", dict(actor="coach"), coach, 403)
    post("", dict(actor="coach"), money, 403)
    require(snapshot(5, fresh[5]) == snapshots[5], "Second coach changed during switch")
    report = post("/report", finance, money)
    expected = {v[2]["number"]: v[3]["price"] for v in original.values()}
    require(len(expected) == len(report["rows"]) == 2 and all(r["matched"] for r in report["rows"])
            and {r["number"]: r["price"] for r in report["rows"]} == expected,
            "Switched finance view lost a payment")
    lines = list(csv.reader(StringIO(report["csv"]), delimiter=";"))[1:]
    require(len(lines) == 2 and {r[0]: int(r[3]) for r in lines} == expected
            and report["total"]["net"] == sum(expected.values()) and not report["total"]["discrepancies"],
            "CSV or reconciled total changed")
    fresh[9] = post("/staff", dict(switch, assignment="coach"), money)
    post("/report", finance, money, 403)
    for person in people:
        require(snapshot(person, fresh[person]) == snapshots[person], "Schedule changed after return")
        post("/report", finance, fresh[person], 403)
    check_roster(roster, post("/staff", team, owner)["members"])
    for who in (*fresh.values(), admin):
        post("/staff", dict(action="logout"), who)
    print(provider, "reverse approvals, two personal shifts, journal, paid lessons, role switch, CSV and roster OK.")
