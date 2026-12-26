"""Independent synthetic approval in two disposable clubs. No external traffic or live credentials."""
from concurrent.futures import ThreadPoolExecutor
from copy import copy
from datetime import datetime
import hashlib
import hmac
import json
from pathlib import Path
import re
import secrets
from tempfile import TemporaryDirectory
from threading import Barrier
import time
from urllib.parse import urlencode
from uuid import UUID, uuid4

from check_club_staff import staff_client
from check_local_club import Club, choice, command, find, require


class TestChannels:
    """Stand-in for the two channel installations, outside the API process."""

    def __init__(self):
        self.keys = {name: secrets.token_bytes(32) for name in ("Max", "Telegram")}
        self.users = {}

    def configure(self, profiles):
        registrations = []
        for provider, key in self.keys.items():
            items = [p for p in profiles if p["provider"] == provider]
            tenant, = {p["tenant"] for p in items}
            installation, = {p["installation"] for p in items}
            require({p["person"] for p in items} in ({2, 4}, {5, 6, 9}), "Unexpected coach directory")
            self.users[provider] = {p["person"]: p["user"] for p in items}
            registrations.append(dict(Provider=provider, Tenant=tenant, Installation=installation,
                                      Key=key.hex(), Subjects={p["user"]: p["subject"] for p in items}))
        return json.dumps(registrations)

    def launch(self, provider, review, person=4, purpose="recover_", issued=None):
        # Sign a test application launch in the other process, not in the issuing API.
        if issued is None:
            # First representable auth_date on or after the preview, using the
            # database's advertised one-minute window. Never send a future tick.
            tick = int(datetime.fromisoformat(review["expires"]).timestamp()) - 59
            delay = tick - time.time()
            require(delay <= 1.1, "Unexpected preview lifetime")
            if delay > 0:
                time.sleep(delay)
            issued = int(time.time())
        fields = dict(auth_date=str(issued), start_param=purpose + UUID(review["request"]).hex,
                      user=json.dumps(dict(id=self.users[provider][person])))
        raw = "\n".join(f"{k}={v}" for k, v in sorted(fields.items())).encode()
        key = hmac.digest(b"WebAppData", self.keys[provider], hashlib.sha256)
        fields["hash"] = hmac.digest(key, raw, hashlib.sha256).hex()
        return dict(request=review["request"], initData=urlencode(fields))


def compete(call):
    ready = Barrier(2, timeout=5)

    def attempt(_):
        ready.wait()
        return call()

    with ThreadPoolExecutor(2) as pool:
        return list(pool.map(attempt, (0, 1)))


def check_approvals(run, options, clean):
    path = "/staff/recovery"
    approve = path + "/approve"
    signin = dict(action="login", assignment="coach")
    channels = [TestChannels(), TestChannels()]

    def exercise(port, key, index, file):
        codes = re.findall(r"^[0-9a-f]{24}$", file.read_text(encoding="utf-8"), re.MULTILINE)
        post, login = staff_client(Club(port, key), codes)
        owner, other, admin = login(0), login(1), login(2)
        provider = ("Max", "Telegram")[index]
        alternate = ("Telegram", "Max")[index]
        client = channels[index]
        coach = post("/staff", dict(signin, code=codes[3]))
        second = post("/staff", dict(signin, code=codes[3]))
        finance = post("/staff", dict(signin, assignment="finance", code=codes[3]))
        board = post("", dict(actor="admin"), admin)
        cal = board["calendar"]
        lesson = command("book", coachId=4, customer="player", **choice(cal, cal["days"][4], "15:00", 1, True))
        receipt = post("", dict(actor="admin", run=board["run"], command=lesson), admin)["result"]
        original = post("", dict(actor="coach"), coach)["calendar"]["bookings"]
        require(find({"bookings": original}, receipt)["coachId"] == 4, "Missing lesson")
        link = dict(actor="coach", provider=provider)
        slot = ("Max", "Telegram").index(provider)

        def bind():
            pending = post("/staff/links", dict(link, action="start", request=str(uuid4())), coach)["channels"][slot]
            bound = post("/staff/links", dict(link, action="simulate", intent=pending["intent"]), coach)
            require(bound["channels"][slot]["confirmed"], "Expected a preconfirmed profile")
            return bound["channels"][slot]["version"]

        preview = dict(link, action="preview", version=bind())
        update = dict(actor="owner", action="save", allowed=True, revision=1, code=codes[0])
        post(path, preview, coach, 403)
        post(path, update, owner)

        def start():
            result = post(path, preview, coach)
            require(set(result) == {"request", "members", "expires", "independent"} and
                    result["independent"] is True and [m["role"] for m in result["members"]] == ["coach", "finance"],
                    "Missing independent recovery scope")
            return result, dict(preview, action="confirm", request=result["request"], confirmed=True)

        def accepted(body):
            require(post(approve, body) == {"accepted": True}, "Unexpected approval response")

        review, finish = start()
        status = dict(finish, action="check", confirmed=None)
        require(post(path, status, coach) == {"approved": False}, "Unexpected initial approval")
        post(path, dict(finish, action="simulate"), coach, 403)
        post(path, dict(finish, confirmed=False), coach, 400)
        post(path, finish, second, 409)
        require(post(path, finish, coach) == {"pending": True}, "Pending approval was not required")
        proof = client.launch(provider, review)
        post(approve, dict(proof, actor="coach"), expected=400)
        post(approve, proof, coach, 403)
        post(approve, dict(proof, request=str(uuid4())), expected=403)
        post(approve, client.launch(provider, review, person=2), expected=403)
        post(approve, client.launch(alternate, review), expected=403)
        post(approve, client.launch(provider, review, purpose="signin_"), expected=403)
        post(approve, client.launch(provider, review, issued=int(time.time()) - 120), expected=403)
        post(approve, client.launch(provider, review, issued=int(time.time()) + 120), expected=403)
        if index:
            require(client.users == channels[0].users, "Expected identical synthetic numbers across installations")
            post(approve, channels[0].launch(provider, review), expected=403)
        require(post(path, finish, coach) == {"pending": True}, "Wrong channel satisfied the request")
        accepted(proof)
        for _ in range(2):
            require(post(path, status, coach) == {"approved": True}, "Read consumed the approval")
        post(path, dict(finish, action="cancel", confirmed=None), coach)
        post(approve, proof, expected=403)
        post(path, finish, coach, 409)
        old, _ = start()
        review, finish = start()
        post(approve, client.launch(provider, old), expected=403)
        accepted(client.launch(provider, review))
        post(path, dict(update, revision=2, allowed=False), owner)
        post(path, dict(update, revision=3), owner)
        post(path, finish, coach, 409)

        review, finish = start()
        accepted(client.launch(provider, review))
        post("/staff/links", dict(link, action="remove", code=codes[3], version=preview["version"], revision=1), coach)
        preview["version"] = bind()
        post(path, dict(finish, version=preview["version"]), coach, 409)

        review, finish = start()
        accepted(client.launch(provider, review))
        pause = dict(action="access", role="finance", person=5, enabled=False, revision=1)
        post("/staff", pause, owner)
        post("/staff", dict(pause, enabled=True, revision=2), owner)
        post(path, finish, coach, 409)
        finance = post("/staff", dict(signin, assignment="finance", code=codes[3]))
        review, finish = start()
        proof = client.launch(provider, review)
        approvals = compete(lambda: post(approve, proof, expected=(200, 403)))
        require(approvals.count({"accepted": True}) == 1, "Expected one channel approval")
        post(path, finish, second, 409)
        require(post(path, dict(finish, action="check", confirmed=None), coach) == {"approved": True},
                "Approved review changed on a different device")
        for current in (coach, second, finance):
            post("/staff", dict(action="current"), current)
        outcomes = compete(lambda: post(path, finish, coach, (200, 409, 403)))
        issued = [r for r in outcomes if "code" in r]
        require(len(issued) == 1 and set(issued[0]) == {"code"} and re.fullmatch(r"[a-f0-9]{24}", issued[0]["code"]),
                "Expected one replacement")
        post(approve, proof, expected=403)
        for current in (coach, second, finance):
            post("/staff", dict(action="current"), current, 403)
        post("/staff", dict(signin, code=codes[3]), expected=403)
        post("/staff", dict(action="current"), other)
        fresh = post("/staff", dict(signin, code=issued[0]["code"]))
        post("/report", dict(actor="finance"), post("/staff", dict(signin, assignment="finance", code=issued[0]["code"])))
        require(post("", dict(actor="coach"), fresh)["calendar"]["bookings"] == original, "Lesson changed")
        print(f"{provider}: separate channel, approval and issuance races, D2 roles, other coach and lesson OK.")

    for index, client in enumerate(channels):
        with TemporaryDirectory(prefix="migo-independent-recovery-") as directory:
            args = copy(options)
            args.staff_channel_login = None
            args.channel_links = True
            args.staff_codes = Path(directory) / "staff.txt"
            args.staff_roster = Path(directory) / "staff.json"
            args.staff_roster.write_text(json.dumps({"owner": ["A"], "coach": ["B"],
                "people": [{"name": "D", "roles": ["admin"]}, {"name": "C", "roles": ["coach", "finance"]}]}),
                encoding="utf-8")
            run(args, clean, directory, recovery_fixture=client.configure,
                verify=lambda port, key: exercise(port, key, index, args.staff_codes))
    print("Independent recovery: two isolated installations, same names and user numbers, different approvals OK.")
