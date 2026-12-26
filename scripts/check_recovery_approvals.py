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

    def configure(self, profiles, *, clients=True):
        registrations = []
        for provider, key in self.keys.items():
            items = [p for p in profiles if p["provider"] == provider]
            tenant, = {p["tenant"] for p in items}
            installation, = {p["installation"] for p in items}
            require({p["person"] for p in items if p["actor"] == "coach"} in ({2, 4}, {5, 6, 9}),
                    "Unexpected coach directory")
            self.users[provider] = {p["person"]: p["user"] for p in items}
            registrations.append(dict(Provider=provider, Tenant=tenant, Installation=installation,
                                      Key=key.hex(), Subjects={p["user"]: p["subject"] for p in items},
                                      Accounts={p["subject"]: dict(Actor=p["actor"], Person=p["person"],
                                                                  Account=p["account"]) for p in items}))
            if not clients:
                del registrations[-1]["Accounts"]
        return json.dumps(registrations)

    def link(self, provider, intent, person, *, purpose="", issued=None):
        if issued is None:
            # Await the first full second after the caller received the consent.
            tick = int(time.time()) + 1
            time.sleep(max(0, tick - time.time()))
            issued = int(time.time())
        return self.launch(provider, dict(request=intent), person, purpose, issued)

    def launch(self, provider, review, person=4, purpose="recover_", issued=None):
        # Sign a test application launch in the other process, not in the issuing API.
        if issued is None:
            # First representable auth_date on or after the preview, using the
            # database's advertised one-minute window. Never send a future tick.
            tick = int(datetime.fromisoformat(review["expires"]).timestamp()) - 59
            if "notBefore" in review:
                tick = int(datetime.fromisoformat(review["notBefore"]).timestamp()) + 1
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


def compete(call, other=None):
    ready = Barrier(2, timeout=5)

    def attempt(operation):
        ready.wait()
        return operation()

    with ThreadPoolExecutor(2) as pool:
        return list(pool.map(attempt, (call, other if other is not None else call)))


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

        links = "/staff/links"
        confirm = links + "/approve"

        def request(who):
            start = dict(link, action="start", request=str(uuid4()))
            pending = post(links, start, who)["channels"][slot]
            require(pending == post(links, start, who)["channels"][slot], "Changed intent on retry")
            return pending["intent"]

        cancelled = request(other)
        post(links, dict(link, action="withdraw", intent=cancelled), other)
        post(confirm, client.link(provider, cancelled, 2), expected=403)
        abandoned = request(second)
        post("/staff", dict(action="logout"), second)
        post(confirm, client.link(provider, abandoned, 4), expected=403)
        second = post("/staff", dict(signin, code=codes[3]))

        def bind(*, both=False):
            if both:
                intent, parallel = compete(lambda: request(coach), lambda: request(second))
            else:
                intent, parallel = request(coach), request(second)
            require(parallel != intent, "Two devices shared a link intent")
            status = dict(action="status", actor="coach")
            require([post(links, status, who)["channels"][slot]["intent"] for who in (coach, second)]
                    == [intent, parallel], "Concurrent starts changed the pending requests")
            if not both:
                post(links, dict(link, action="withdraw", intent=parallel), second)
                post(confirm, client.link(provider, parallel, 4), expected=403)
            post(links, dict(link, action="simulate", intent=intent), coach, 403)
            signed = client.link(provider, intent, 4)
            post(confirm, dict(signed, actor="coach"), expected=400)
            post(confirm, signed, coach, 403)
            post(confirm, signed, recovery=uuid4().hex, expected=403)
            now = int(time.time())
            for source, channel, person, purpose, issued in (
                    (client, provider, 2, "", now), (client, alternate, 4, "", now),
                    (client, provider, 4, "recover_", now), (client, provider, 4, "", now-360),
                    (client, provider, 4, "", now+360)):
                post(confirm, source.link(channel, intent, person, purpose=purpose, issued=issued), expected=403)
            if index:
                post(confirm, channels[0].link(provider, intent, 4, issued=now), expected=403)
            require(post(links, status, coach)["channels"][slot]["intent"] == intent, "Lost original intent")
            # Exercise both duplicate delivery and two separate confirmations for one profile.
            peer = client.link(provider, parallel, 4) if both else signed
            outcomes = compete(lambda: post(confirm, signed, expected=(200, 403)),
                               lambda: post(confirm, peer, expected=(200, 403)))
            require(outcomes.count({"accepted": True}) == 1, "Expected exactly one accepted binding")
            post(confirm, signed, expected=403)
            if both:
                post(confirm, peer, expected=403)
            bound = post(links, status, coach)
            require(bound["channels"][slot]["confirmed"] and bound["channels"][slot]["intent"] is None
                    and post(links, status, second) == bound, "The devices disagree about the confirmed profile")
            return bound["channels"][slot]["version"]

        preview = dict(link, action="preview", version=bind())
        update = dict(actor="owner", action="save", allowed=True, revision=1, code=codes[0])
        post(path, preview, coach, 403)
        local = path + "/client"

        def begin():
            first = post(local, dict(action="start", provider=provider))
            require(set(first) == {"request", "expires"}, "Unexpected information before proof")
            return first

        def client_review(first, person=4, source=client, purpose="recover_view_"):
            return dict(action="review", **source.launch(provider, first, person=person, purpose=purpose))

        post(local, client_review(begin()), expected=403)
        post(path, update, owner)
        post(local, client_review(begin(), person=1), expected=403)
        post(local, client_review(begin(), person=2), expected=403)
        post(local, client_review(begin(), purpose="recover_"), expected=403)
        if index:
            post(local, client_review(begin(), source=channels[0]), expected=403)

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
        preview["version"] = bind(both=True)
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
        reader = post("/staff", dict(signin, assignment="finance", code=issued[0]["code"]))
        post("/report", dict(actor="finance"), reader)
        post("/staff", dict(action="logout"), reader)
        require(post("", dict(actor="coach"), fresh)["calendar"]["bookings"] == original, "Lesson changed")
        print(f"{provider}: separate channel, approval and issuance races, D2 roles, other coach and lesson OK.")

        # Restore from a separate client after closing *every* device of this person.
        # Channel login is still disabled and no role is selected by the caller.
        post("/staff", dict(action="logout"), fresh)

        def inspect(finance_enabled=True):
            cmd = client_review(begin())
            post(local, dict(cmd, actor="coach"), expected=400)
            post(local, cmd, other, 403)
            details, ticket = post(local, cmd)
            post(local, cmd, expected=403)
            require(set(details) == {"members", "expires", "notBefore", "request"}
                    and details["members"] == [dict(role="coach", enabled=True), dict(role="finance", enabled=finance_enabled)]
                    and details["request"] != cmd["request"], "Unexpected review")
            return details, ticket

        def consent(details, person=4, purpose="recover_new_"):
            return dict(action="replace", confirmed=True, **client.launch(provider, details, person, purpose))

        details, ticket = inspect()
        post(local, dict(action="cancel", request=details["request"]), recovery=ticket)
        post(local, consent(details), recovery=ticket, expected=403)
        details, ticket = inspect()
        post(local, consent(details, purpose="recover_"), recovery=ticket, expected=403)
        details, ticket = inspect()
        post(local, consent(details, person=2), recovery=ticket, expected=403)
        details, ticket = inspect()
        post(path, dict(update, revision=4, allowed=False), owner)
        post(path, dict(update, revision=5), owner)
        post(local, consent(details), recovery=ticket, expected=409)

        details, ticket = inspect()
        final = consent(details)
        post(local, dict(final, confirmed=False), recovery=ticket, expected=400)
        post(local, final, expected=400)
        post(local, final, recovery=uuid4().hex, expected=403)
        outcomes = compete(lambda: post(local, final, recovery=ticket, expected=(200, 403)))
        replacements = [r for r in outcomes if "code" in r]
        require(len(replacements) == 1 and set(replacements[0]) == {"code"}
                and re.fullmatch(r"[a-f0-9]{24}", replacements[0]["code"]), "Expected one client replacement")
        post(local, final, recovery=ticket, expected=403)
        post("/staff", dict(signin, code=issued[0]["code"]), expected=403)
        new_code = replacements[0]["code"]
        restored = post("/staff", dict(signin, code=new_code))
        reporting = post("/staff", dict(signin, assignment="finance", code=new_code))
        require(post("", dict(actor="coach"), restored)["calendar"]["bookings"] == original, "Restored lesson changed")
        post("/report", dict(actor="finance"), reporting)
        for actor, device in (("coach", restored), ("finance", reporting)):
            require(post("/staff/devices", dict(actor=actor, action="list"), device)["others"] == [],
                    "Unexpected extra device after client recovery")
        post("/staff", dict(action="current"), other)
        print(f"{provider}: signed channel recovery with no previous device, consent, two roles and lesson OK.")

        details, ticket = inspect()
        post("/staff", dict(pause, revision=3), owner)
        post(local, consent(details), recovery=ticket, expected=409)
        post("/staff", dict(action="current"), reporting, 403)
        post("/staff", dict(action="current"), restored)
        details, ticket = inspect(finance_enabled=False)
        final = consent(details)
        replacement = post(local, final, recovery=ticket)
        require(set(replacement) == {"code"} and replacement["code"] != new_code, "Missing replacement")
        post("/staff", dict(action="current"), restored, 403)
        latest = dict(signin, code=replacement["code"])
        post("/staff", dict(latest, assignment="finance"), expected=403)
        resumed = post("/staff", latest)
        require(post("", dict(actor="coach"), resumed)["calendar"]["bookings"] == original, "Lesson changed")
        post("/staff", dict(pause, revision=4, enabled=True), owner)
        post("/report", dict(actor="finance"), post("/staff", dict(latest, assignment="finance")))
        print(f"{provider}: changed role rejected, paused role remained paused until owner reinstatement.")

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
