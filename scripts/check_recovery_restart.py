"""One private channel controller per temporary LocalClub, across actual service restarts."""
from copy import copy
from functools import partial
from pathlib import Path
import re
from tempfile import TemporaryDirectory
from uuid import uuid4

from check_channel_client import CHANNEL, CLIENT as LOGIN_CLIENT, approval
from check_club_staff import staff_client
from check_club_state import check_roster
from check_club_upgrade import change_group, credentials
from check_local_club import Club, choice, command, find, require
from check_recovery_approvals import TestChannels
from club_state import installation

CLIENT = "/staff/recovery/client"
POLICY = "/staff/recovery"
CURRENT = dict(action="current")


def signin(code, role):
    return dict(action="login", assignment=role, code=code)


def access(post, owner, person, role, enabled):
    members = post("/staff", dict(action="team"), owner)["members"]
    row, = [r for r in members if (r["person"], r["role"]) == (person, role)]
    require(row["enabled"] is not enabled, "Unexpected initial access")
    cmd = dict(action="access", person=person, role=role, revision=row["revision"], enabled=enabled)
    return post("/staff", cmd, owner)["members"]


class TemporaryClub(TestChannels):
    def __init__(self, root, provider):
        super().__init__()
        self.root = root
        self.provider = provider
        self.installation = None
        self.registration = None
        self.paid = {}
        self.profiles = {}
        self.closed = []

    def check(self, root, installation_id, resume):
        # Only the controller which created the installation can reopen its client.
        if (root != self.root or resume != (self.registration is not None)
                or (resume and self.installation != installation_id)):
            raise ValueError("Unrelated test installation")
        self.installation = installation_id

    def configure(self, profiles):
        self.registration = super().configure(profiles)
        return self.registration

    def review(self, post, person, *, source=None):
        first = post(CLIENT, dict(action="start", provider=self.provider))
        require(set(first) == {"request", "expires"}, "Unexpected directory before confirmation")
        proof = (source or self).launch(self.provider, first, person, "recover_view_")
        return dict(action="review", **proof)

    def consent(self, post, person, expected):
        details, ticket = post(CLIENT, self.review(post, person))
        require(details["members"] == [dict(role=role, enabled=active) for role, active in expected],
                "Incorrect assignments in confirmation")
        proof = self.launch(self.provider, details, person, "recover_new_")
        return dict(action="replace", confirmed=True, **proof), ticket

    def replace(self, post, person, expected):
        cmd, ticket = self.consent(post, person, expected)
        result = post(CLIENT, cmd, recovery=ticket)
        require(set(result) == {"code"} and re.fullmatch(r"[a-f0-9]{24}", result["code"]), "Expected one new code")
        post(CLIENT, cmd, recovery=ticket, expected=403)
        return result["code"]

    def prepare(self, port, key):
        self.codes = credentials(self.root.with_suffix(".txt"))
        api = Club(port, key)
        post, login = staff_client(api, self.codes)
        owner = login(0)
        coach = post("/staff", signin(self.codes[8], "coach"))
        finance = login(6)
        slot = ("Max", "Telegram").index(self.provider)
        for role, who in (("coach", coach), ("finance", finance)):
            link = dict(actor=role, provider=self.provider)
            request = post("/staff/links", dict(link, action="start", request=str(uuid4())), who)
            signed = self.link(self.provider, request["channels"][slot]["intent"], 9 if role == "coach" else 7)
            require(post("/staff/links/approve", signed) == {"accepted": True}, "Expected signed binding")
            self.profiles[role] = post("/staff/links", dict(actor=role, action="status"), who)
            require(self.profiles[role]["channels"][slot]["confirmed"], "Expected prior confirmation")
        peer = login(5)
        start = dict(actor="coach", action="start", provider=self.provider, request=str(uuid4()))
        pending = post("/staff/links", start, peer)["channels"][slot]["intent"]
        access(post, owner, 6, "coach", False)
        signed = self.link(self.provider, pending, 6)
        post("/staff/links/approve", signed, expected=403)
        access(post, owner, 6, "coach", True)
        post("/staff/links/approve", signed, expected=403)
        self.abandoned = signed
        post(CLIENT, self.review(post, 7), expected=403)
        post(POLICY, dict(action="save", actor="owner", revision=1, allowed=True, code=self.codes[0]), owner)
        self.initial = post("/staff", dict(action="team"), owner)["members"]
        for person, actor, court, who in ((5, "guest", 1, login(4)), (9, "player", 2, coach)):
            shift = [10 if person == 5 else 11, 17 if self.provider == "Max" else 18] * 7
            original, = [r for r in self.initial if (r["person"], r["role"]) == (person, "coach")]
            require(original["scheduleVersion"] == 1 and original["hours"] != shift, "Expected original hours")
            original.update(hours=shift, scheduleVersion=2)
            result = post("/staff", dict(action="hours", role="coach", person=person, revision=1, hours=shift), owner)
            check_roster(self.initial, result["members"])
            cal = api.read(actor)
            offer = choice(cal, cal["days"][4], "15:00", court, True)
            book = api.write(actor, command("book", coachId=person, **offer))
            pay = command("pay", book)
            receipt = api.post(actor, pay)["result"]
            row = find(api.read(actor), receipt)
            personal = post("", dict(actor="coach"), who)["calendar"]["bookings"]
            require(row["price"] == offer["price"] and row["payment"] == "paid" and len(personal) == 1
                    and find({"bookings": personal}, receipt)["coachId"] == person, "Invalid paid lesson")
            self.paid[person] = actor, pay, receipt, row, personal
        self.pending = self.consent(post, 7, [("finance", True)])
        self.closed = [coach, finance]

    def check_team(self, post, owner, changes):
        # Only the specified pauses and resumptions advance access revisions.
        expected = []
        for member in self.initial:
            toggles = changes.get(member["person"], 0)
            if toggles:
                require(member["enabled"], "Expected active initial assignment")
                member = dict(member, revision=member["revision"] + toggles, enabled=toggles % 2 == 0)
            expected.append(member)
        check_roster(expected, post("/staff", dict(action="team"), owner)["members"])

    def lessons(self, api, post, sessions, other):
        for person, who in sessions.items():
            actor, pay, receipt, row, personal = self.paid[person]
            calendar = post("", dict(actor="coach"), who)["calendar"]
            require(calendar["bookings"] == personal and [c["id"] for c in calendar["coaches"]] == [person],
                    "Personal calendar changed")
            api.read(actor)
            found = api.post(actor, pay, lookup=True)
            require(found["result"] == receipt and find(found["calendar"], receipt) == row,
                    "Paid booking or receipt changed")
            require(api.post(actor, other.paid[person][1], lookup=True)["result"] is None, "Foreign receipt visible")

    def recover(self, port, key, other):
        api = Club(port, key)
        post, login = staff_client(api, self.codes)
        for old in self.closed:
            post("/staff", CURRENT, old, 403)
        post("/staff/links/approve", self.abandoned, expected=403)
        cmd, ticket = self.pending
        post(CLIENT, cmd, recovery=ticket, expected=403)
        post(CLIENT, self.review(post, 7, source=other), expected=403)
        owner, peer = login(0), login(5)
        self.check_team(post, owner, {})
        # One original identity with two roles. Both are paused, then only the coach returns.
        previous = self.codes[8]
        devices = [post("/staff", signin(previous, role)) for role in ("coach", "finance")]
        access(post, owner, 9, "coach", False)
        access(post, owner, 10, "finance", False)
        for role, device in zip(("coach", "finance"), devices, strict=True):
            post("/staff", CURRENT, device, 403)
            post("/staff", signin(previous, role), expected=403)
        denied = self.review(post, 9)
        for _ in range(2):
            post(CLIENT, denied, expected=403)
        post("/staff", CURRENT, peer)
        access(post, owner, 9, "coach", True)
        before = post("/staff", signin(previous, "coach"))
        post("/staff", signin(previous, "finance"), expected=403)
        self.native = self.replace(post, 9, [("coach", True), ("finance", False)])
        post("/staff", CURRENT, before, 403)
        login(8, 403)
        post("/staff", signin(self.native, "finance"), expected=403)
        coach = post("/staff", signin(self.native, "coach"))
        self.check_team(post, owner, {9: 2, 10: 1})

        # Two separate identities joined offline. The confirmed profile belongs to
        # finance, while the primary code belongs to a temporarily suspended coach.
        login(6, 403)
        money = post("/staff", signin(self.codes[4], "finance"))
        access(post, owner, 5, "coach", False)
        settings = CHANNEL + "/settings"
        def finance_approval(required):
            ticket, number = post(CHANNEL+"/request", dict(actor="finance", provider=self.provider),
                                  require_code=required)
            proof = approval(post, self, number, self.provider, "finance", 7)
            require(post(LOGIN_CLIENT, proof) == {"accepted": True}, "Expected linked secondary approval")
            return dict(channel=ticket, pair=number)

        post(settings, dict(action="save", revision=1, rules=[self.provider+"/finance/linked"]), owner)
        before_change = finance_approval(False)
        self.primary = self.replace(post, 7, [("coach", False), ("finance", True)])
        post(CHANNEL, dict(action="login", assignment="finance"), expected=403, **before_change)
        post("/staff", CURRENT, money, 403)
        post("/staff", signin(self.codes[4], "finance"), expected=403)
        post("/staff", signin(self.primary, "coach"), expected=403)
        reporting = post("/staff", signin(self.primary, "finance"))
        post("/report", dict(actor="finance"), reporting)
        post("/staff", dict(action="logout"), reporting)
        post(settings, dict(action="save", revision=2, rules=[self.provider+"/finance/code"]), owner)
        reporting = post(CHANNEL, signin(self.primary, "finance"), **finance_approval(True))
        post("/report", dict(actor="finance"), reporting)
        post(settings, dict(action="save", revision=3, rules=[]), owner)
        self.check_team(post, owner, {5: 1, 9: 2, 10: 1})
        self.closed = [coach, reporting]
        self.lessons(api, post, {9: coach}, other)
        post("/staff", CURRENT, peer)

    def verify(self, port, key, other):
        api = Club(port, key)
        post, login = staff_client(api, self.codes)
        post(CLIENT, dict(action="start", provider=self.provider), expected=404)
        post(LOGIN_CLIENT, {}, expected=404)
        post("/staff/links/approve", self.abandoned, expected=404)
        for old in self.closed:
            post("/staff", CURRENT, old, 403)
        owner = login(0)
        self.check_team(post, owner, {5: 1, 9: 2, 10: 1})
        for index in (4, 6, 8):
            login(index, 403)
        post("/staff", signin(other.primary, "finance"), expected=403)
        post("/staff", signin(other.native, "coach"), expected=403)
        for code, role, paused in ((self.primary, "finance", "coach"), (self.native, "coach", "finance")):
            post("/staff", signin(code, paused), expected=403)
            who = post("/staff", signin(code, role))
            require(post("/staff/links", dict(action="status", actor=role), who) == self.profiles[role],
                    "Trusted profile changed")
            require(post(POLICY, dict(action="policy", actor=role), who) == dict(revision=2, allowed=True),
                    "Recovery policy changed")
        access(post, owner, 5, "coach", True)
        access(post, owner, 10, "finance", True)
        sessions = {}
        for person, code in ((5, self.primary), (9, self.native)):
            sessions[person] = post("/staff", signin(code, "coach"))
            money = post("/staff", signin(code, "finance"))
            post("/report", dict(actor="finance"), money)
        self.lessons(api, post, sessions, other)
        for index in (4, 6, 8):
            login(index, 403)
        self.check_team(post, owner, {5: 2, 9: 2, 10: 2})
        self.closed = list(sessions.values())
        print(f"{self.provider}: restart, paused roles, recovery via secondary role and two paid schedules OK.")

    def separate(self, port, key, other):
        api = Club(port, key)
        post, login = staff_client(api, self.codes)
        for old in self.closed:
            post("/staff", CURRENT, old, 403)
        login(4, 403)
        login(8, 403)
        post("/staff", signin(self.primary, "finance"), expected=403)
        post("/staff", signin(self.codes[6], "coach"), expected=403)
        finance = login(6)
        post("/report", dict(actor="finance"), finance)
        require(post("/staff/links", dict(action="status", actor="finance"), finance) == self.profiles["finance"],
                "Finance lost its original binding")
        coach = post("/staff", signin(self.primary, "coach"))
        require(not any(row["confirmed"] for row in post("/staff/links", dict(action="status", actor="coach"),
                                                         coach)["channels"]), "Secondary binding changed owner")
        self.lessons(api, post, {5: coach, 9: post("/staff", signin(self.native, "coach"))}, other)
        self.check_team(post, login(0), {5: 2, 9: 2, 10: 2})
        print(f"{self.provider}: separation preserved codes, distinct bindings, full roster and original shifts.")


def check_restart(run, options, clean, repo):
    args = copy(options)
    args.staff_channel_login = None
    args.staff_roster = repo / "tests/club-web/linked-roster.json"
    with TemporaryDirectory(prefix="migo-recovery-restart-") as directory:
        root = Path(directory).resolve()
        one, two = TemporaryClub(root / "one", "Max"), TemporaryClub(root / "two", "Telegram")
        for club in (one, two):
            args.staff_codes = club.root.with_suffix(".txt")
            with installation(club.root, args.staff_codes, repo, channels=True) as state:
                run(args, clean, club.root, state=state, recovery_restart=club, verify=club.prepare)
            change_group(club.root, clean, club.codes)
        args.staff_codes = None
        for club, other in ((one, two), (two, one)):
            with installation(club.root, None, repo) as state:
                run(args, clean, club.root, state=state, recovery_restart=club,
                    verify=partial(club.recover, other=other))
        for club, other in ((one, two), (two, one)):
            with installation(club.root, None, repo) as state:
                run(args, clean, club.root, state=state, verify=partial(club.verify, other=other))
            updated = list(club.codes)
            updated[4] = club.primary
            change_group(club.root, clean, updated, unlink=True)
            with installation(club.root, None, repo) as state:
                run(args, clean, club.root, state=state, verify=partial(club.separate, other=other))
