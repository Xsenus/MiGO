"""Opt-in synthetic messenger consent. Staff API, real D2, no external traffic."""
from concurrent.futures import ThreadPoolExecutor
from copy import copy
import json
from pathlib import Path
import re
import sys
from unittest.mock import patch
from tempfile import TemporaryDirectory
from threading import Barrier
from uuid import uuid4

from check_club_staff import staff_client
from check_local_club import Club, choice, command, find, require
from club_state import installation


def check_coach_pairs(run, options, clean, repo, root):
    """Two active MAX profiles, two simultaneous lessons and two outstanding browser requests."""
    args = copy(options)
    file = root.parent / "coaches.txt"
    path, channel = "/staff/links", "/staff/channel"
    status = dict(actor="coach", action="status")
    method = dict(actor="coach", provider="Max")
    signin = dict(action="login", assignment="coach")
    people = (2, 4)
    previous, profiles, lessons, receipts = {}, {}, {}, {}
    foreign_reference = []
    locked = dict(allowed=False, revision=2)

    def verify(port, key):
        codes = re.findall(r"^[0-9a-f]{24}$", file.read_text(encoding="utf-8"), re.MULTILINE)
        post, login = staff_client(Club(port, key), codes)
        for old in previous.values():
            post(path, status, old, 403)
        sessions = {2: login(1), 4: post("/staff", dict(signin, code=codes[-1]))}
        inventory = "/staff/devices"
        listing = dict(actor="coach", action="list")
        require(post(inventory, listing, sessions[2])["others"] == [], "Expected one active device at startup")
        personal = {2: codes[1], 4: codes[-1]}
        admin = login(2)

        def remove(person, version, revision):
            cmd = dict(method, action="remove", code=personal[person], version=version, revision=revision)
            post(path, cmd, sessions[person], 409)

        def check_records(devices):
            board = post("", dict(actor="admin"), admin)["calendar"]
            for person, who in devices.items():
                profile = post(path, status, who)
                require(profile["policy"] == locked and profile["channels"] == profiles[person],
                        "Coach binding or club policy changed")
                calendar = post("", dict(actor="coach"), who)["calendar"]
                require([coach["id"] for coach in calendar["coaches"]] == [person] and
                        calendar["bookings"] == lessons[person], "Personal calendar changed")
                for view in (calendar, board):
                    row = find(view, receipts[person])
                    require(row["coachId"] == person and row["court"] == people.index(person) + 1 and
                            row["start"] == "15:00" and row["date"] == lessons[person][0]["date"],
                            "Journal and trainer assignment disagree")

        if not previous:
            post(channel + "/request", method, None, 404)
            for person, who in sessions.items():
                initial = post(path, status, who)
                require(initial["policy"] == dict(allowed=True, revision=1) and
                        initial["channels"] == [dict(provider=p, confirmed=False, version=None, intent=None,
                                                     expires=None) for p in ("Max", "Telegram")],
                        "Expected unlinked coach")
                pending = post(path, dict(method, action="start", request=str(uuid4())), who)["channels"][0]
                confirm = dict(method, action="simulate", intent=pending["intent"])
                rows = post(path, confirm, who)["channels"]
                require(len(rows) == 2 and rows[1] == initial["channels"][1] and rows[0]["version"] and
                        rows[0] == dict(provider="Max", confirmed=True, version=rows[0]["version"],
                                        intent=None, expires=None), "Incomplete coach confirmation")
                profiles[person] = rows
            require(profiles[2][0]["version"] != profiles[4][0]["version"], "Expected distinct bindings")
            for person, other in ((2, 4), (4, 2)):
                remove(person, profiles[other][0]["version"], 1)
                require(post(path, status, sessions[person])["channels"] == profiles[person],
                        "Mismatched version changed binding")

            board = post("", dict(actor="admin"), admin)
            day = board["calendar"]["days"][4]
            for court, person in enumerate(people, 1):
                slot = choice(board["calendar"], day, "15:00", court, True)
                book = command("book", coachId=person, customer="player" if court == 1 else "guest", **slot)
                receipts[person] = post("", dict(actor="admin", run=board["run"], command=book), admin)["result"]
            require(receipts[2]["id"] != receipts[4]["id"], "Expected distinct lessons")
            for person, who in sessions.items():
                calendar = post("", dict(actor="coach"), who)["calendar"]
                require(len(calendar["bookings"]) == 1 and find(calendar, receipts[person])["date"] == day,
                        "Coach must see only their own lesson")
                lessons[person] = calendar["bookings"]
            post(path, dict(actor="owner", action="policy", revision=1, allowed=False), login(0))

        check_records(sessions)
        for person in people:
            remove(person, profiles[person][0]["version"], 2)
        check_records(sessions)
        settings = channel + "/settings"
        read = dict(action="options")
        enabled = ["Max/coach/linked", "Telegram/coach/code"]
        expected = dict(revision=2, rules=enabled, temporary=False)
        if not previous:
            owner = login(0)
            initial = dict(revision=1, rules=[], temporary=False)
            require(post(settings, read) == initial, "Login must start with code only")
            save = dict(action="save", revision=1, rules=enabled)
            for device in (None, admin, sessions[2], sessions[4]):
                post(settings, save, device, 403)
            for rules in (None, ["Other/coach/code"], ["Max/unknown/code"], ["Max/coach/other"],
                          ["Max/coach/code", "Max/coach/linked"], ["Max/coach/linked"] * 9):
                post(settings, dict(save, rules=rules), owner, 400)
            post(settings, dict(save, tenant=1), owner, 400)
            require(post(settings, read) == initial, "Refusal changed rules")
            require(post(settings, save, owner) == expected, "Failed to activate login")
            post(settings, save, owner, 409)
            require(post(settings, dict(save, revision=2, rules=list(reversed(enabled))), owner) == expected,
                    "Reordering changed the policy")
            previous.update(sessions)
            return
        require(post(settings, read) == expected, "Restart lost saved login settings")

        # On restart, approve two open requests in reverse order. Finish them
        # in their original order and check both the new and original devices.
        requests = {person: post(channel + "/request", method) for person in people}
        require(requests[2][0] != requests[4][0] and requests[2][1] != requests[4][1],
                "Expected two independent requests")
        for person in reversed(people):
            approval = dict(method, version=profiles[person][0]["version"])
            reply = post(channel + "/start", approval, sessions[person], pair=requests[person][1])
            require(reply == {"signedIn": False}, "Expected approval only")
        signed = {p: post(channel, signin, channel=requests[p][0], pair=requests[p][1]) for p in people}
        check_records(signed)
        check_records(sessions)
        # Outstanding approvals cannot survive an edit, even if a subsequent
        # save restores exactly the previous modes. Active sessions are unchanged.
        ticket, number = post(channel + "/request", method)
        approval = dict(method, version=profiles[2][0]["version"])
        post(channel + "/start", approval, sessions[2], pair=number)
        other = post(channel + "/start", approval, sessions[2])
        owners = (login(0), login(0))
        ready = Barrier(2, timeout=5)

        def save(index):
            ready.wait()
            rules = ["Max/coach/code"] if index else ["Telegram/coach/code"]
            return post(settings, dict(action="save", revision=2, rules=rules), owners[index], (200, 409))

        with ThreadPoolExecutor(2) as pool:
            outcomes = list(pool.map(save, (0, 1)))
        current = post(settings, read)
        require(current["revision"] == 3 and current in outcomes and outcomes.count({"error": "stale"}) == 1,
                "Two owners overwrote each other")
        require(post(settings, dict(action="save", revision=3, rules=enabled), owners[0]) ==
                dict(expected, revision=4), "Could not restore former modes")
        post(channel, signin, None, 409, channel=ticket, pair=number)
        post(channel, signin, None, 403, channel=other)
        require(post(settings, dict(action="save", revision=4, rules=[]), owners[0]) ==
                dict(revision=5, rules=[], temporary=False), "Failed to disable messenger login")
        post(channel + "/request", method, None, 404)
        check_records(sessions)
        check_records(signed)
        # The same code opens two assignments. Only the exact same role of
        # the same employee may see and close a different active device.
        current = post(inventory, listing, sessions[4])
        second = post(inventory, listing, signed[4])
        require(set(current) == {"current", "others", "more"} and not current["more"]
                and current["others"] == [second["current"]] and second["others"] == [current["current"]],
                "Expected two personal devices")
        for entry, source in ((current["current"], "code"), (second["current"], "Max")):
            require(set(entry) == {"reference", "started", "expires", "method"}
                    and entry["method"] == source and entry["started"] < entry["expires"]
                    and entry["reference"].replace("-", "") not in (*sessions[4], *signed[4]),
                    "Unexpected session summary")
        reference = second["current"]["reference"]
        foreign_reference.append(current["current"]["reference"])
        end = dict(listing, action="end", device=reference, code=codes[-1])
        check = dict(listing, action="check", device=reference)
        finance = post("/staff", dict(action="login", assignment="finance", code=codes[-1]))
        require(not post(inventory, dict(listing, actor="finance"), finance)["others"], "Roles shared devices")
        post(inventory, dict(end, actor="finance"), finance, 409)
        post(inventory, dict(end, code=codes[1]), sessions[2], 409)
        post(inventory, end, signed[4], 409)
        post(inventory, dict(end, code=codes[1]), sessions[4], 400)
        post(inventory, dict(end, tenant=1), sessions[4], 400)
        post(inventory, end, admin, 403)
        require(post(inventory, check, sessions[4]) == {"active": True}, "Unexpected device closure")
        ready = Barrier(2, timeout=5)

        def finish(_):
            ready.wait()
            return post(inventory, end, sessions[4], (200, 409))

        with ThreadPoolExecutor(2) as pool:
            outcomes = list(pool.map(finish, (0, 1)))
        require(outcomes.count({"ended": True}) == 1 and outcomes.count({"error": "stale"}) == 1,
                "Expected a single device closure")
        require(post(inventory, check, sessions[4]) == {"active": False}, "Device still active")
        post("/staff", dict(action="current"), signed[4], 403)
        post("", dict(actor="coach"), signed[4], 403)
        post(inventory, listing, signed[4], 403)
        post("/report", dict(actor="finance"), finance)
        check_records(sessions)
        check_records({2: signed[2]})
        extras = [login(1) for _ in range(9)]
        page = post(inventory, listing, sessions[2])
        tail = post(inventory, dict(listing, before=page["others"][-1]["reference"]), sessions[2])
        combined = page["others"] + tail["others"]
        require(page["more"] and not tail["more"] and len(page["others"]) == 8 and len(tail["others"]) == 2
                and len({d["reference"] for d in combined}) == len(extras)+1 and page["current"] == tail["current"],
                "Unexpected device pagination")
        print("Personal devices: two coaches, linked finance, method, pagination, parallel close and D2 OK.")
        print("Owner login settings: retained on restart, concurrent updates, old approvals and code-only reset OK.")
        print("D2 coach devices: both MAX profiles, removal policy, restart, journal and parallel lessons OK.")

    for restart in (False, True):
        args.staff_codes = None if restart else file
        args.staff_channel_login = None
        with installation(root, args.staff_codes, repo, channels=True) as state:
            run(args, clean, root, state=state, verify=verify)

    # A saved choice of "code only" must survive even when the operator
    # supplies a temporary policy at the next startup. Check every slot using
    # the real local session issuer, including two roles of the same person.
    def verify_roles(port, key):
        codes = re.findall(r"^[0-9a-f]{24}$", file.read_text(encoding="utf-8"), re.MULTILINE)
        post, _ = staff_client(Club(port, key), codes)
        settings = channel + "/settings"
        read = dict(action="options")
        require(post(settings, read) == dict(revision=5, rules=[], temporary=False),
                "Launch parameters overrode the saved code-only choice")
        post(channel + "/request", method, None, 404)
        roles = {"owner": (0, "A"), "admin": (2, "D"), "coach": (3, "C"), "finance": (3, "C")}
        channels = ("Max", "Telegram")
        sources, approved = {}, {}
        for role, (index, _) in roles.items():
            who = post("/staff", dict(action="login", assignment=role, code=codes[index]))
            sources[role] = who
            state = post(path, dict(status, actor=role), who)
            require(state["policy"] == locked, "Login mode changed the withdrawal rule")
            if role == "coach":
                require(state["channels"] == profiles[4], "Restart changed the coach profiles")
            for n, provider in enumerate(channels):
                row = state["channels"][n]
                pair = dict(actor=role, provider=provider)
                if not row["confirmed"]:
                    request = dict(pair, action="start", request=str(uuid4()))
                    intent = post(path, request, who)["channels"][n]["intent"]
                    state = post(path, dict(pair, action="simulate", intent=intent), who)
                    row = state["channels"][n]
                require(row["confirmed"] and row["provider"] == provider and row["version"],
                        "Incomplete test profile")
                approved[role, provider] = dict(pair, version=row["version"])

        for turn in (0, 1):
            rules = sorted(f"{provider}/{role}/{'code' if (i + j + turn) % 2 else 'linked'}"
                           for i, role in enumerate(roles) for j, provider in enumerate(channels))
            save = dict(action="save", revision=5+turn, rules=rules)
            expected = dict(revision=6+turn, rules=rules, temporary=False)
            require(post(settings, save, sources["owner"]) == post(settings, read) == expected,
                    "Expected eight distinct login rules")
            for rule in rules:
                provider, role, mode = rule.split("/")
                who = sources[role]
                confirmed = approved[role, provider]
                payload = dict(action="login", assignment=role)
                if mode == "code":
                    ticket = post(channel + "/start", confirmed, who)
                    post(channel, payload, None, 403, channel=ticket)
                    payload["code"] = codes[roles[role][0]]
                ticket = post(channel + "/start", confirmed, who)
                device = post(channel, payload, channel=ticket)
                account = post("/staff", dict(action="current"), device)
                require(account["actor"] == role and account["name"] == roles[role][1],
                        "Wrong role or name after channel login")
                if role == "coach":
                    require(post("", dict(actor=role), device)["calendar"]["bookings"] == lessons[4],
                            "Wrong coach schedule after policy change")
                post("/staff", dict(action="logout"), device)
        print("Saved code-only policy beat launch options. Both modes for all eight channel/role pairs OK.")

    args.staff_channel_login = ["Max/coach/linked", "Telegram/owner/code"]
    with installation(root, None, repo, channels=True) as state:
        run(args, clean, root, state=state, verify=verify_roles)
    return foreign_reference[0]


def check_links(run, options, clean, repo):
    args = copy(options)
    path = "/staff/links"
    status = dict(actor="coach", action="status")
    start = dict(actor="coach", action="start", provider="Max", request=str(uuid4()))
    first = []
    lessons = []
    channel = "/staff/channel"
    begin = channel + "/start"
    device = dict(action="login", assignment="coach")
    previous_run = []

    def authorize(row, actor="coach"):
        return dict(actor=actor, provider=row["provider"], version=row["version"])

    def check_sign_in(post, codes, coach, observer, finance, financial, row):
        start_login = authorize(row)
        login = dict(device, code=codes[-1])
        for extra in ("tenant", "user", "installation", "subject", "account", "initData", "session", "mode"):
            post(begin, dict(start_login, **{extra: "x"}), coach, 400)
        post(begin, start_login, None, 403)
        post(begin, start_login, (coach[0], observer[1]), 403)
        post(begin, dict(start_login, provider="Telegram"), coach, 403)
        post(begin, authorize(financial, "finance"), finance, 403)
        post(begin, dict(start_login, version=str(uuid4())), coach, 403)
        post(channel, login, None, 403)
        post(channel, login, None, 403, channel=row["version"].replace("-", ""))
        for attempt in (device, dict(login, code=codes[1]), dict(login, assignment="finance")):
            ticket = post(begin, start_login, coach)
            post(channel, attempt, None, 403, channel=ticket)
            post(channel, login, None, 403, channel=ticket)
        ticket = post(begin, start_login, coach)
        post("/staff", login, None, 400, channel=ticket)
        post(channel, login, coach, 400, channel=ticket)
        post(channel, dict(login, action="switch"), None, 400, channel=ticket)
        post(channel, dict(login, assignment=None), None, 400, channel=ticket)
        ready = Barrier(2, timeout=5)

        def redeem(_):
            ready.wait()
            return post(channel, login, None, (200, 403), channel=ticket)

        with ThreadPoolExecutor(2) as pool:
            outcomes = list(pool.map(redeem, range(2)))
        require(outcomes.count({"error": "denied"}) == 1, "Expected exactly one login")
        signed = next(r for r in outcomes if isinstance(r, tuple))
        require(signed[0] not in {coach[0], observer[0]}, "Channel login reused an existing device")
        require(post("/staff", dict(action="current"), signed)["actor"] == "coach" and
                post("", dict(actor="coach"), signed)["calendar"]["bookings"] == lessons[0],
                "Wrong trainer or calendar")
        post("", dict(actor="finance"), signed, 403)
        closing = post(begin, start_login, signed)
        post("/staff", dict(action="logout"), signed)
        post(channel, login, None, 403, channel=closing)
        return post(begin, start_login, observer)

    def concurrent(post, *operations):
        ready = Barrier(len(operations), timeout=5)

        def invoke(operation):
            ready.wait()
            return post(path, *operation)

        with ThreadPoolExecutor(len(operations)) as pool:
            return list(pool.map(invoke, operations))

    def max_row(reply):
        rows = reply["channels"]
        require([r["provider"] for r in rows] == ["Max", "Telegram"] and
                all(set(r) == {"provider", "confirmed", "intent", "expires", "version"} and
                    bool(r["version"]) == r["confirmed"] for r in rows), "Unexpected projection")
        return rows[0]

    def fresh(reply):
        max_row(reply)
        require(not any(r["confirmed"] or r["intent"] or r["expires"] for r in reply["channels"]),
                "Unexpected pending or inherited binding")

    def disconnect(post, login, codes, coach, observer, pending, finance, financial, telegram):
        owner = login(0)
        admin = login(2)
        board = post("", dict(actor="admin"), admin)
        day = board["calendar"]["days"][4]
        for person, court, who in [(4, 1, coach), (2, 2, login(1))]:
            book = command("book", coachId=person, customer="player" if court == 1 else "guest",
                           **choice(board["calendar"], day, "15:00", court, True))
            receipt = post("", dict(actor="admin", run=board["run"], command=book), admin)["result"]
            personal = post("", dict(actor="coach"), who)["calendar"]
            require(find(personal, receipt)["coachId"] == person, "Missing lesson before removal")
            lessons.append(personal["bookings"])
        current = post(path, status, coach)
        require(current["policy"] == dict(allowed=True, revision=1), "Wrong default club rule")
        version = max_row(current)["version"]
        require(version and version == max_row(post(path, status, observer))["version"], "Different versions")
        prior = check_sign_in(post, codes, coach, observer, finance, financial, max_row(current))
        # No change of identity, version, provider, policy, or view is accepted.
        remove = dict(actor="coach", action="remove", provider="Max", version=version, code=codes[-1], revision=1)
        policy = dict(actor="owner", action="policy", revision=1, allowed=False)
        post(path, dict(policy, actor="coach"), coach, 403)
        post(path, dict(policy, actor="finance"), finance, 403)
        post(path, dict(remove, code=None), coach, 400)
        post(path, dict(remove, version=None), coach, 400)
        post(path, dict(remove, intent=pending["intent"]), coach, 400)
        post(path, dict(remove, actor="finance"), finance, 409)
        post(path, dict(remove, provider="Telegram"), coach, 409)
        post(path, remove, (coach[0], observer[1]), 403)
        for code in (codes[0], codes[1], "wrong"):
            require(post(path, dict(remove, code=code), coach, 400)["error"] == "wrong", "Recheck failed")
        require(post(path, status, coach) == current, "Refusal mutated a binding")
        require(post(path, policy, owner)["policy"] == dict(allowed=False, revision=2), "Owner policy")
        post(path, policy, owner, 409)
        post(path, remove, coach, 409)
        post(path, dict(remove, revision=2), observer, 409)
        require(max_row(post(path, status, coach))["version"] == version, "Policy detached a profile")
        require(post(path, dict(policy, allowed=True, revision=2), owner)["policy"] ==
                dict(allowed=True, revision=3), "Restore policy")
        post(path, remove, coach, 409)
        remove["revision"] = 3
        with ThreadPoolExecutor(2) as pool:
            outcomes = list(pool.map(lambda device: post(path, remove, device, (200, 409)), (coach, observer)))
        require(sum("channels" in r for r in outcomes) == 1, "Two concurrent removals succeeded")
        fresh(post(path, status, observer))
        require(post("", dict(actor="coach"), observer)["calendar"]["bookings"] == lessons[0],
                "Removal changed lessons")
        post(path, pending, observer, 409)
        require(post(path, status, coach)["channels"][1] == telegram, "Lost other provider")
        require(max_row(post(path, dict(status, actor="finance"), finance)) == financial, "Lost other role")
        again = max_row(post(path, dict(start, request=str(uuid4())), coach))
        relink = dict(actor="coach", action="simulate", provider="Max", intent=again["intent"])
        result = max_row(post(path, relink, coach))
        require(result["confirmed"] and result["version"] != version, "Reused old binding")
        post(channel, dict(device, code=codes[-1]), None, 403, channel=prior)
        post(begin, authorize(max_row(current)), observer, 403)
        post(path, remove, coach, 409)
        require(max_row(post(path, status, coach)) == result, "Stale request removed replacement")
        # A concurrent prohibition cannot undo an already committed removal,
        # and a refused removal must preserve the exact previous link.
        latest = dict(remove, version=result["version"])
        decision, change = concurrent(post, (latest, coach, (200, 409)), (dict(policy, revision=3), owner))
        closed = post(path, status, coach)
        require(closed["policy"] == change["policy"] == dict(allowed=False, revision=4), "Lost owner decision")
        if "channels" in decision:
            require(decision["policy"] == dict(allowed=True, revision=3) and
                    max_row(decision) == max_row(closed) == dict(provider="Max", confirmed=False,
                                                                 intent=None, expires=None, version=None),
                    "Committed disconnection did not survive the rule change")
        else:
            require(decision == {"error": "stale"} and max_row(closed) == result, "Refusal changed link")
        require(closed["channels"][1] == telegram and
                max_row(post(path, dict(status, actor="finance"), finance)) == financial and
                post("", dict(actor="coach"), coach)["calendar"]["bookings"] == lessons[0],
                "Concurrent decision changed another profile or lesson")
        require(post(path, dict(policy, allowed=True, revision=4), owner)["policy"] ==
                dict(allowed=True, revision=5), "Failed to reopen after concurrent decisions")
        post(path, latest, coach, 409)
        if "channels" in decision:
            new = max_row(post(path, dict(start, request=str(uuid4())), coach))
            replacement = max_row(post(path, dict(relink, intent=new["intent"]), coach))
            require(replacement["confirmed"] and replacement["version"] not in (version, result["version"]),
                    "A retired link version was reused")
            post(path, dict(latest, revision=5), coach, 409)
            require(max_row(post(path, status, coach)) == replacement, "Old version removed fresh profile")
        require(post(path, dict(policy, revision=5), owner)["policy"] == dict(allowed=False, revision=6),
                "Final prohibition missing")
        previous_run.append(post(begin, authorize(max_row(post(path, status, coach))), coach))
        print("D2 simultaneous policy and disconnect:", "removal first" if "channels" in decision else "rule first")
        print("D2 disconnect: code, owner rule, stale policy, competing devices, prior intent, roles and relink OK.")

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
        if not same_club:
            local = post("/staff", dict(action="login", code=codes[-1], assignment="coach"))
            listing = dict(actor="coach", action="list")
            before = post("/staff/devices", listing, coach)
            require(len(before["others"]) == 1, "Expected two devices in second club")
            post("/staff/devices", dict(listing, action="end", device=foreign_device, code=codes[-1]), coach, 409)
            require(post("/staff/devices", listing, coach) == before, "Other club changed local inventory")
            post("/staff", dict(action="logout"), local)
        require(post(channel + "/settings", dict(action="options")) ==
                dict(revision=1, rules=args.staff_channel_login or [], temporary=bool(args.staff_channel_login)),
                "Another installation inherited saved login options")
        if first:
            expected = dict(allowed=False, revision=6) if same_club else dict(allowed=True, revision=1)
            require(post(path, status, coach)["policy"] == expected, "Policy not isolated after restart")
            old, proof, pending = first
            post(path, status, old, 403)
            post(path, proof, coach, 409)
            post(path, pending, coach, 409)
            row, second = post(path, status, coach)["channels"]
            require(row["confirmed"] == same_club and not row["intent"] and not second["intent"]
                    and not second["confirmed"], "Wrong restored profile")
            if same_club:
                require([post("", dict(actor="coach"), who)["calendar"]["bookings"] for who in (coach, other)]
                        == lessons, "Trainer schedules changed after relinking and restart")
                post(channel, device, None, 403, channel=previous_run[0])
                # This private launch changed Max to linked and Telegram to code.
                ticket = post(begin, authorize(row), coach)
                new = post(channel, device, channel=ticket)
                post(channel, device, None, 403, channel=ticket)
                require(post("", dict(actor="coach"), new)["calendar"]["bookings"] == lessons[0],
                        "Linked login lost personal lessons")
                post("", dict(actor="finance"), new, 403)
                post("/staff", dict(action="switch", assignment="finance"), new, 403)
                post(channel, dict(device, assignment="finance"), None, 403,
                     channel=post(begin, authorize(row), new))
                another = dict(start, provider="Telegram", request=str(uuid4()))
                intent = post(path, another, coach)["channels"][1]["intent"]
                approved = post(path, dict(pending, intent=intent), coach)
                require(all(r["confirmed"] and not r["intent"] for r in approved["channels"]),
                        "Second provider changed the first")
                telegram = authorize(approved["channels"][1])
                post(channel, device, None, 403, channel=post(begin, telegram, coach))
                second = post(channel, dict(device, code=codes[-1]), channel=post(begin, telegram, coach))
                require(post("/staff", dict(action="current"), second)["actor"] == "coach", "Telegram login")
                post("/staff", dict(action="logout"), coach)
                post(path, status, coach, 403)
                fresh(post(path, status, other))
                require(max_row(post(path, status, new)) == row, "Other device lost access")
                before_pause = post(begin, authorize(row), new)
                before_return = post(begin, authorize(row), new)
                staff_owner = login(0)
                pause = dict(action="access", role="coach", person=4, revision=1, enabled=False)
                post("/staff", pause, staff_owner)
                post(channel, device, None, 403, channel=before_pause)
                post("/staff", dict(action="current"), new, 403)
                post("/staff", dict(pause, enabled=True, revision=2), staff_owner)
                post(channel, device, None, 403, channel=before_return)
                resumed = post("/staff", dict(device, code=codes[-1]))
                active = post(channel, device, channel=post(begin, authorize(row), resumed))
                require(post("", dict(actor="coach"), active)["calendar"]["bookings"] == lessons[0],
                        "New admission lost lessons")
                print("Staff channel login: role, provider, one use, version, source, restart, pause and code modes OK.")
            else:
                post(begin, dict(actor="coach", provider="Max", version=str(uuid4())), coach, 404)
                post(channel, device, None, 404, channel=previous_run[0])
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
        observer = post("/staff", dict(action="login", code=codes[-1], assignment="coach"))
        previous = max_row(post(path, dict(start, request=str(uuid4())), observer))
        before_approval = post(path, dict(start, request=str(uuid4())), second_device)
        proof = dict(confirm, intent=max_row(before_approval)["intent"])
        attempt = proof, second_device, (200, 409)
        left, right, observed = concurrent(post, attempt, attempt, (status, second_device))
        final = post(path, status, second_device)
        confirmed = max_row(final)
        require([r for r in (left, right) if "channels" in r] == [final] and confirmed["confirmed"]
                and not confirmed["intent"] and not confirmed["expires"], "Expected one confirmed link")
        require(observed in (before_approval, final) and final["channels"][1] == before_approval["channels"][1],
                "Concurrent read showed a partial confirmation")
        post(path, dict(proof, action="withdraw"), second_device, 409)
        fresh(post(path, status, other))
        fresh(post(path, dict(status, actor="finance"), switched))
        telegram = dict(start, provider="Telegram", request=str(uuid4()))
        pending = post(path, telegram, second_device)["channels"][1]
        first.extend([second_device, proof, dict(confirm, provider="Telegram", intent=pending["intent"])])
        require(pending["intent"] and not pending["confirmed"], "Missing second channel")
        alternate = max_row(post(path, dict(start, actor="finance", request=str(uuid4())), switched))
        financial = max_row(post(path, dict(proof, actor="finance", intent=alternate["intent"]), switched))
        disconnect(post, login, codes, second_device, observer, dict(proof, intent=previous["intent"]),
                   switched, financial, pending)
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
            "people": [{"name": "D", "roles": ["admin"]},
                       {"name": "C", "roles": ["coach", "finance"]}]}), encoding="utf-8")
        foreign_device = check_coach_pairs(run, args, clean, repo, base / "coaches")
        for club, restart in (("one", False), ("one", True), ("two", False)):
            same_club = club == "one"
            args.staff_channel_login = (["Max/coach/linked", "Telegram/coach/code"] if restart else
                                        ["Max/coach/code", "Telegram/coach/linked"] if same_club else None)
            file = base / (club+".txt")
            args.staff_codes = None if restart else file
            with installation(base / club, args.staff_codes, repo, channels=True) as state:
                run(args, clean, base / club, state=state, verify=verify)
        # Reuse the second club with the former coach code retired. A fresh
        # credential check must follow the same primary as sign-in.
        access = re.findall(r"^[0-9a-f]{24}$", file.read_text(encoding="utf-8"), re.MULTILINE)
        launcher = sys.modules[run.__module__]
        args.staff_codes = None
        maintenance = copy(args)
        maintenance.link_staff, maintenance.unlink_staff = True, False
        with installation(base / "two", None, repo) as state, \
                patch.object(launcher, "link_inputs", return_value=[access[0], access[0], access[1]]), \
                patch.object(launcher, "confirm_links", return_value=True):
            run(maintenance, clean, base / "two", state=state)

        def joined(port, key):
            post, _ = staff_client(Club(port, key), access)
            coach = post("/staff", dict(action="login", code=access[0], assignment="coach"))
            new = max_row(post(path, dict(start, request=str(uuid4())), coach))
            proof = dict(actor="coach", action="simulate", provider="Max", intent=new["intent"])
            row = max_row(post(path, proof, coach))
            post(channel, dict(device, code=access[-1]), None, 403, channel=previous_run[0])
            post(channel, dict(device, code=access[1]), None, 403, channel=post(begin, authorize(row), coach))
            via_owner = post(channel, dict(device, code=access[0]), channel=post(begin, authorize(row), coach))
            require(post("/staff", dict(action="current"), via_owner)["actor"] == "coach", "Wrong linked role")
            post("", dict(actor="owner"), via_owner, 403)
            remove = dict(actor="coach", action="remove", provider="Max", revision=1, version=row["version"])
            require(post(path, dict(remove, code=access[1]), coach, 400)["error"] == "wrong", "Retired code")
            fresh(post(path, dict(remove, code=access[0]), coach))
            print("Linked staff: retired personal code refused, primary accepted for the selected role OK.")

        args.staff_channel_login = ["Max/coach/code"]
        with installation(base / "two", None, repo) as state:
            run(args, clean, base / "two", state=state, verify=joined)
    print("Synthetic staff messengers: consent, duplicates, withdrawal, switch, suspension, multiple devices, restart and three clubs OK.")
