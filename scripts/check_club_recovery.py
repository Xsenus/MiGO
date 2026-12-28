"""Private synthetic LocalClub. Recovery cannot be inferred from login settings."""
from concurrent.futures import ThreadPoolExecutor
from copy import copy
import json
from pathlib import Path
import re
from tempfile import TemporaryDirectory
from threading import Barrier
from uuid import uuid4

from check_club_staff import staff_client
from check_local_club import Club, choice, command, find, require
from club_state import installation


def check_recovery(run, options, clean, repo):
    args = copy(options)
    args.staff_channel_login = None
    path = "/staff/recovery"
    status = dict(action="policy", actor="coach")
    pair = dict(actor="coach", provider="Max")
    preview = dict(pair, action="preview")
    signin = dict(action="login", assignment="coach")
    links = "/staff/links"
    saved = {}

    def prepare(port, key):
        codes = re.findall(r"^[0-9a-f]{24}$", file.read_text(encoding="utf-8"), re.MULTILINE)
        post, login = staff_client(Club(port, key), codes)
        post(path + "/approve", {}, expected=404)
        post(path + "/client", {}, expected=404)
        owner, other, admin = login(0), login(1), login(2)
        coach = post("/staff", dict(signin, code=codes[3]))
        require(post(path, status, coach) == dict(revision=1, allowed=False), "Recovery on by default")
        post(path, status, expected=403)
        update = dict(actor="owner", action="save", allowed=True, revision=1, code=codes[0])
        post(path, update, admin, 403)
        post(path, dict(update, code=codes[1]), owner, 400)
        post(path, dict(update, person=4), owner, 400)
        finance = post("/staff", dict(signin, assignment="finance", code=codes[3]))
        second = post("/staff", dict(signin, code=codes[3]))
        board = post("", dict(actor="admin"), admin)
        cal = board["calendar"]
        lesson = command("book", coachId=4, customer="player", **choice(cal, cal["days"][4], "15:00", 1, True))
        receipt = post("", dict(actor="admin", run=board["run"], command=lesson), admin)["result"]
        saved["calendar"] = post("", dict(actor="coach"), coach)["calendar"]["bookings"]
        require(find({"bookings": saved["calendar"]}, receipt)["coachId"] == 4, "Missing booked lesson")
        pending = post(links, dict(pair, action="start", request=str(uuid4())), coach)["channels"][0]
        saved["binding"] = post(links, dict(pair, action="simulate", intent=pending["intent"]), coach)
        details = dict(preview, version=saved["binding"]["channels"][0]["version"])
        post(path, details, coach, 403)
        require(post(path, update, owner) == dict(revision=2, allowed=True), "Owner opt-in failed")
        post(path, update, owner, 409)
        post(path, dict(details, actor="owner"), owner, 403)
        post(path, dict(details, provider="Telegram"), coach, 409)
        post(path, dict(details, version=str(uuid4())), coach, 409)
        post(path, dict(details, actor="finance"), finance, 409)
        require(post("/staff/channel/settings", dict(action="options"))["rules"] == [], "Changed login methods")

        def start():
            response = post(path, details, coach)
            require(set(response) == {"request", "members", "expires"} and response["members"] ==
                    [dict(role=role, name="C", enabled=True) for role in ("coach", "finance")], "Wrong recovery scope")
            return dict(details, action="simulate", request=response["request"], confirmed=True)

        attempt = start()
        post(path, dict(attempt, action="confirm"), coach, 403)
        post(path, dict(update, revision=2, allowed=False), owner)
        post(path, dict(update, revision=3), owner)
        post(path, attempt, coach, 409)
        attempt = start()
        post(path, dict(attempt, confirmed=False), coach, 400)
        post(path, dict(attempt, role="owner"), coach, 400)
        post(path, attempt, second, 409)
        cancelled = start()
        post(path, dict(cancelled, action="cancel", confirmed=None), coach)
        post(path, cancelled, coach, 409)
        # Reconfirming even the same simulated user is a new binding.
        detached = start()
        remove = dict(pair, action="remove", code=codes[3], version=details["version"], revision=1)
        post(links, remove, coach)
        pending = post(links, dict(pair, action="start", request=str(uuid4())), coach)["channels"][0]
        saved["binding"] = post(links, dict(pair, action="simulate", intent=pending["intent"]), coach)
        details["version"] = saved["binding"]["channels"][0]["version"]
        require(detached["version"] != details["version"], "Reused old binding")
        post(path, dict(detached, version=details["version"]), coach, 409)
        # Recheck the second assignment too. Restoring it cannot revive a prior review.
        stale = start()
        pause = dict(action="access", role="finance", person=5, enabled=False, revision=1)
        post("/staff", pause, owner)
        post("/staff", dict(pause, enabled=True, revision=2), owner)
        post(path, stale, coach, 409)
        finance = post("/staff", dict(signin, assignment="finance", code=codes[3]))
        attempt = start()
        ready = Barrier(2, timeout=5)

        def finish(_):
            ready.wait()
            return post(path, attempt, coach, (200, 409, 403))

        with ThreadPoolExecutor(2) as pool:
            outcomes = list(pool.map(finish, (0, 1)))
        successes = [r for r in outcomes if "code" in r]
        require(len(successes) == 1 and set(successes[0]) == {"code"} and
                re.fullmatch(r"[a-f0-9]{24}", successes[0]["code"]) and successes[0]["code"] not in codes,
                "Expected one new code")
        saved["code"] = successes[0]["code"]
        for old in (coach, second, finance):
            post("/staff", dict(action="current"), old, 403)
        post("/staff", dict(signin, code=codes[3]), expected=403)
        post("/staff", dict(action="current"), other)
        post(path, attempt, coach, 403)
        verify(post, codes)

    def verify(post, codes):
        post("/staff", dict(signin, code=codes[3]), expected=403)
        fresh = post("/staff", dict(signin, code=saved["code"]))
        post("/report", dict(actor="finance"), post("/staff", dict(signin, assignment="finance", code=saved["code"])))
        require(post(path, status, fresh) == dict(revision=4, allowed=True), "Policy lost")
        require(post(links, dict(action="status", actor="coach"), fresh) == saved["binding"], "Binding changed")
        require(post("", dict(actor="coach"), fresh)["calendar"]["bookings"] == saved["calendar"], "Lesson lost")

    def restart(port, key):
        codes = re.findall(r"^[0-9a-f]{24}$", file.read_text(encoding="utf-8"), re.MULTILINE)
        post, _ = staff_client(Club(port, key), codes)
        verify(post, codes)

    with TemporaryDirectory(prefix="migo-recovery-") as directory:
        base = Path(directory).resolve()
        file = base / "team.txt"
        args.staff_roster = base / "team.json"
        args.staff_roster.write_text(json.dumps({"owner": ["A"], "coach": ["B"],
            "people": [{"name": "D", "roles": ["admin"]},
                       {"name": "C", "roles": ["coach", "finance"]}]}), encoding="utf-8")
        for probe in (prepare, restart):
            args.staff_codes = file if probe is prepare else None
            with installation(base / "club", args.staff_codes, repo, channels=True) as state:
                run(args, clean, base / "club", state=state, verify=probe)
    print("Recovery: opt-in, bound profile, two roles, three sessions, one result, schedule and restart OK.")
