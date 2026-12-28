"""Owner-assisted reissue with a private PG18 club and synthetic employees."""
from concurrent.futures import ThreadPoolExecutor
from copy import copy
from pathlib import Path
import json
import re
from tempfile import TemporaryDirectory
from threading import Barrier
from uuid import uuid4

from check_club_staff import staff_client
from check_local_club import Club, choice, command, find, require
from club_state import installation


def check_reissue(run, options, clean, repo):
    args = copy(options)
    args.staff_channel_login = ["Max/coach/linked"]
    replacement, lesson, binding = [], [], []
    path = "/staff/reissue"
    preview = dict(action="preview", person=4, role="coach", revision=1)
    signin = dict(action="login", assignment="coach")
    current = dict(action="current")
    links = "/staff/links"
    status = dict(action="status", actor="coach")
    pair = dict(actor="coach", provider="Max")
    channel = "/staff/channel"

    def verify(port, key):
        codes = re.findall(r"^[0-9a-f]{24}$", file.read_text(encoding="utf-8"), re.MULTILINE)
        post, login = staff_client(Club(port, key), codes)
        owner, peer, admin = login(0), login(1), login(2)
        details = post(path, preview, owner)
        require(set(details) == {"members", "version"} and
                details["members"] == [dict(role=role, person=i, name="C", enabled=True)
                                       for i, role in enumerate(("coach", "finance"), 4)], "Wrong reissue scope")
        require(post(path, dict(preview, role="finance", person=5), owner) == details, "Different primary code")
        if replacement:
            post("/staff", dict(signin, code=codes[3]), None, 403)
            coach = post("/staff", dict(signin, code=replacement[0]))
            require(post("", dict(actor="coach"), coach)["calendar"]["bookings"] == lesson,
                    "Lost lesson on restart")
            require(post(links, status, coach) == binding[0], "Lost confirmed channel on restart")
            return
        coach = post("/staff", dict(signin, code=codes[3]))
        finance = post("/staff", dict(signin, assignment="finance", code=codes[3]))
        post(path, preview, admin, 403)
        post(path, preview, coach, 403)
        post(path, dict(preview, person=1, role="owner"), owner, 409)
        post(path, dict(preview, revision=2), owner, 409)
        post(path, dict(preview, tenant=1), owner, 400)
        post(path, dict(preview, person=99), owner, 409)
        issue = dict(preview, action="issue", version=details["version"], verified=True, code=codes[0])
        post(path, dict(issue, verified=False), owner, 400)
        post(path, dict(issue, code=codes[3]), owner, 400)
        post(path, dict(issue, person=2), owner, 409)
        post(path, dict(issue, code=codes[0]), finance, 403)
        board = post("", dict(actor="admin"), admin)
        cal = board["calendar"]
        lesson_request = command("book", coachId=4, customer="player",
                                 **choice(cal, cal["days"][4], "15:00", 1, True))
        receipt = post("", dict(actor="admin", run=board["run"], command=lesson_request), admin)["result"]
        lesson.extend(post("", dict(actor="coach"), coach)["calendar"]["bookings"])
        require(len(lesson) == 1 and find({"bookings": lesson}, receipt)["coachId"] == 4, "Missing lesson")
        pending = post(links, dict(pair, action="start", request=str(uuid4())), coach)["channels"][0]
        binding.append(post(links, dict(pair, action="simulate", intent=pending["intent"]), coach))
        proof = dict(pair, version=binding[0]["channels"][0]["version"])
        first = post(channel + "/start", proof, coach)
        second = post(channel, signin, channel=first)
        waiting = post(channel + "/start", proof, coach)
        roster = post("/staff", dict(action="team"), owner)
        ready = Barrier(2, timeout=5)

        def finish(_):
            ready.wait()
            return post(path, issue, owner, (200, 409))

        with ThreadPoolExecutor(2) as pool:
            outcomes = list(pool.map(finish, (0, 1)))
        require(outcomes.count({"error": "stale"}) == 1, "Expected exactly one successful replacement")
        result = next(item for item in outcomes if "error" not in item)
        require(set(result) == {"code"} and re.fullmatch(r"[a-f0-9]{24}", result["code"])
                and result["code"] not in codes, "Wrong replacement format")
        replacement.append(result["code"])
        for old in (coach, second, finance):
            post("/staff", current, old, 403)
        post(channel, signin, None, 403, channel=waiting)
        post("/staff", dict(signin, code=codes[3]), None, 403)
        post(path, issue, owner, 409)
        require(post(path, preview, owner)["version"] != details["version"], "Unchanged version")
        require(post("/staff", dict(action="team"), owner) == roster, "Team or schedules changed")
        post("/staff", current, peer)
        post("/staff", current, admin)
        new = post("/staff", dict(signin, code=replacement[0]))
        require(post(links, status, new) == binding[0], "Profile changed")
        require(post("", dict(actor="coach"), new)["calendar"]["bookings"] == lesson, "Lesson changed")
        money = post("/staff", dict(signin, assignment="finance", code=replacement[0]))
        post("/report", dict(actor="finance"), money)

    with TemporaryDirectory(prefix="migo-reissue-") as directory:
        base = Path(directory).resolve()
        file = base / "team.txt"
        args.staff_roster = base / "team.json"
        args.staff_roster.write_text(json.dumps({"owner": ["A"], "coach": ["B"],
            "people": [{"name": "D", "roles": ["admin"]},
                       {"name": "C", "roles": ["coach", "finance"]}]}), encoding="utf-8")
        for restart in (False, True):
            args.staff_codes = None if restart else file
            with installation(base / "club", args.staff_codes, repo, channels=True) as state:
                run(args, clean, base / "club", state=state, verify=verify)
    print("Owner reissue: two roles, three sessions, pending channel, stale command, schedule and restart OK.")
