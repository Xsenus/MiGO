"""Opt-in synthetic messenger consent. Staff API, real D2, no external traffic."""
from concurrent.futures import ThreadPoolExecutor
from copy import copy
import json
from pathlib import Path
import re
from tempfile import TemporaryDirectory
from uuid import uuid4

from check_club_staff import staff_client
from check_local_club import Club, require
from club_state import installation


def check_links(run, options, clean, repo):
    args = copy(options)
    path = "/staff/links"
    status = dict(actor="coach", action="status")
    start = dict(actor="coach", action="start", provider="Max", request=str(uuid4()))
    first = []

    def max_row(reply):
        rows = reply["channels"]
        require([r["provider"] for r in rows] == ["Max", "Telegram"] and
                all(set(r) == {"provider", "confirmed", "intent", "expires"} for r in rows), "Unexpected projection")
        return rows[0]

    def fresh(reply):
        max_row(reply)
        require(not any(r["confirmed"] or r["intent"] or r["expires"] for r in reply["channels"]),
                "Unexpected pending or inherited binding")

    def verify(port, key):
        codes = re.findall(r"^[0-9a-f]{24}$", file.read_text(encoding="utf-8"), re.MULTILINE)
        post, login = staff_client(Club(port, key), codes)
        coach = post("/staff", dict(action="login", code=codes[-1], assignment="coach"))
        other = login(1)
        single = post("/staff", dict(action="current"), other)
        multiple = post("/staff", dict(action="current"), coach)
        require(single.get("simulatedChannels") is True and "roles" not in single
                and multiple.get("simulatedChannels") is True and multiple["roles"] == ["coach", "finance"],
                "Messenger support changed the role selection contract")
        fresh(post(path, status, other))
        if first:
            old, proof, pending = first
            post(path, status, old, 403)
            post(path, proof, coach, 409)
            post(path, pending, coach, 409)
            row, second = post(path, status, coach)["channels"]
            require(row["confirmed"] == same_club and not row["intent"] and not second["intent"]
                    and not second["confirmed"], "Wrong restored profile")
            if same_club:
                another = dict(start, provider="Telegram", request=str(uuid4()))
                intent = post(path, another, coach)["channels"][1]["intent"]
                approved = post(path, dict(pending, intent=intent), coach)
                require(all(r["confirmed"] and not r["intent"] for r in approved["channels"]),
                        "Second provider changed the first")
                post("/staff", dict(action="logout"), coach)
                post(path, status, coach, 403)
                fresh(post(path, status, other))
            return

        fresh(post(path, status, coach))
        post(path, status, None, 403)
        post(path, status, (coach[0], other[1]), 403)
        post(path, dict(status, actor="finance"), coach, 403)
        for extra in ("tenant", "user", "installation", "account", "initData", "session"):
            post(path, dict(start, **{extra: "x"}), coach, 400)
        post(path, dict(start, provider="Other"), coach, 400)
        post(path, dict(start, request=None), coach, 400)
        with ThreadPoolExecutor(2) as pool:
            attempts = list(pool.map(lambda _: post(path, start, coach), range(2)))
        require(attempts[0] == attempts[1] == post(path, status, coach), "Retry changed intent or expiry")
        req = max_row(attempts[0])
        require(req["intent"] and req["expires"] and not req["confirmed"], "Unconfirmed link")
        post(path, dict(start, request=str(uuid4())), coach, 409)
        confirm = dict(actor="coach", action="simulate", provider="Max", intent=req["intent"])
        post(path, confirm, other, 409)
        post(path, dict(confirm, provider="Telegram"), coach, 409)
        fresh(post(path, dict(confirm, action="withdraw"), coach))
        post(path, confirm, coach, 409)
        post(path, start, coach, 409)
        before = max_row(post(path, dict(start, request=str(uuid4())), coach))
        proof = dict(confirm, intent=before["intent"])
        second_device = post("/staff", dict(action="login", code=codes[-1], assignment="coach"))
        fresh(post(path, status, second_device))
        post(path, proof, second_device, 409)
        switched = post("/staff", dict(action="switch", code=codes[-1], assignment="finance"), coach)
        post(path, proof, coach, 403)
        post(path, dict(proof, actor="finance"), switched, 409)
        fresh(post(path, dict(status, actor="finance"), switched))
        current = max_row(post(path, dict(start, request=str(uuid4())), second_device))
        proof = dict(confirm, intent=current["intent"])
        with ThreadPoolExecutor(2) as pool:
            replies = list(pool.map(lambda _: post(path, proof, second_device, (200, 409)), range(2)))
        require(sum("channels" in r for r in replies) == 1 and
                max_row(post(path, status, second_device))["confirmed"], "Expected one confirmed link")
        post(path, dict(proof, action="withdraw"), second_device, 409)
        fresh(post(path, status, other))
        fresh(post(path, dict(status, actor="finance"), switched))
        telegram = dict(start, provider="Telegram", request=str(uuid4()))
        pending = post(path, telegram, second_device)["channels"][1]
        first.extend([second_device, proof, dict(confirm, provider="Telegram", intent=pending["intent"])])
        require(pending["intent"] and not pending["confirmed"], "Missing second channel")
        owner = login(0)
        edit = dict(action="access", role="coach", person=2, revision=1, enabled=False)
        old = max_row(post(path, start, other))
        post("/staff", edit, owner)
        post(path, dict(confirm, intent=old["intent"]), other, 403)
        post("/staff", dict(edit, revision=2, enabled=True), owner)
        restored = login(1)
        post(path, dict(confirm, intent=old["intent"]), restored, 409)
        fresh(post(path, status, restored))

    with TemporaryDirectory(prefix="migo-messengers-") as directory:
        base = Path(directory).resolve()
        args.staff_roster = base / "team.json"
        args.staff_roster.write_text(json.dumps({"owner": ["A"], "coach": ["B"],
            "people": [{"name": "C", "roles": ["coach", "finance"]}]}), encoding="utf-8")
        for club, restart in (("one", False), ("one", True), ("two", False)):
            same_club = club == "one"
            file = base / (club+".txt")
            args.staff_codes = None if restart else file
            with installation(base / club, args.staff_codes, repo, channels=True) as state:
                run(args, clean, base / club, state=state, verify=verify)
    print("Synthetic staff messengers: consent, duplicates, withdrawal, switch, suspension, two devices, restart and two clubs OK.")
