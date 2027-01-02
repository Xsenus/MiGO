"""Exercise staff history on two disposable LocalClub installations, never a saved user club."""
from concurrent.futures import ThreadPoolExecutor
from datetime import datetime
from pathlib import Path
from tempfile import TemporaryDirectory
from types import SimpleNamespace
from unittest.mock import patch
from uuid import uuid4

from check_club_staff import staff_client
from check_club_upgrade import credentials
from check_coach_upgrade import run
from check_local_club import Club, require
from club_state import installation
import run_local_club as launcher

PATH = "/staff/history"


def linked_assignments(folder, clean):
    # A single identity now owns three different assignment numbers. Each must
    # retain its own access events while the browser switches its current role.
    codes = credentials(folder.with_suffix(".txt"))
    args = SimpleNamespace(append_staff=None, staff_codes=None, link_staff=True, unlink_staff=False)
    for index in (6, 2):
        with installation(folder, None, launcher.ROOT) as state, \
                patch.object(launcher, "link_inputs", return_value=[codes[0], codes[4], codes[index]]), \
                patch.object(launcher, "confirm_links", return_value=True):
            launcher.run(args, clean, folder, state=state)

    saved = {}

    def inspect(port, key):
        post, login = staff_client(Club(port, key), codes)
        owner, peer = login(0), login(1)
        options = dict(action="options", actor="owner")
        policy = post(PATH, options, owner)
        run_id = policy["run"]
        members = {"admin":3, "coach":5, "finance":7}
        require(login(4) == dict(signedIn=False, roles=list(members)), "Unexpected linked roles")
        if not saved:
            require(policy["revision"] == 0 and not policy["personal"] and not policy["adminShifts"],
                    "Linking granted history access")
            for count, (role, person) in enumerate(members.items(), 1):
                for revision in range(1, count*2+1):
                    post("/staff", dict(action="access", person=person, role=role, revision=revision,
                                        enabled=revision%2 == 0), owner if revision%2 else peer)
            grant = dict(options, action="save", run=run_id, revision=0, personal=True, adminShifts=False)
            require(post(PATH, grant, owner)["revision"] == 1, "Could not enable personal history")
        else:
            require(policy["revision"] == 1 and policy["personal"] and not policy["adminShifts"],
                    "Personal history policy changed on restart")
        access = dict(actor="owner", action="access", run=run_id, revision=1)
        coach_hours = dict(access, actor="coach", action="hours")
        current = post("/staff", dict(action="login", assignment="coach", code=codes[4]))
        history = {}
        prior = None
        for role in ("coach", "finance", "admin", "coach"):
            if prior is not None:
                old = current
                current = post("/staff", dict(action="switch", assignment=role, code=codes[4]), old)
                post(PATH, dict(access, actor=prior), old, 403)
                post(PATH, dict(access, actor=prior), current, 403)
            request = dict(access, actor=role)
            theirs = post(PATH, dict(access, role=role, person=members[role]), owner)["history"]
            count = 2*(list(members).index(role)+1)
            require(not theirs["more"] and
                    [(e["revision"],e["enabled"],e["author"]) for e in theirs["entries"]] ==
                    [(v+1,v%2 == 0,1 if v%2 else 2) for v in range(count,0,-1)], "Wrong owner events")
            own = post(PATH, request, current)["history"]
            require(own == dict(entries=[dict(e, author=None) for e in theirs["entries"]], more=False),
                    "Linked history included another role or author")
            if role in history:
                require(history[role] == own, "Round trip changed coach history")
            history[role] = own
            if role == "coach":
                shifts = post(PATH, coach_hours, current)["history"]
                target = dict(access, action="hours", role="coach", person=members["coach"])
                original = post(PATH, target, owner)["history"]
                row, = original["entries"]
                require(not original["more"] and row["author"] == 1 and row["revision"] == 2 and
                        row["previous"] == [9,21]*7 and row["hours"] == [12,19]*7 and
                        datetime.fromisoformat(row["at"]).utcoffset().total_seconds() == 7*3600,
                        "Wrong source shift for the linked coach")
                require(shifts == dict(entries=[dict(row, author=None)], more=False), "Wrong linked coach hours")
                if "hours" in history:
                    require(history["hours"] == shifts, "Role switch changed the linked coach shift")
                history["hours"] = shifts
            else:
                post(PATH, dict(coach_hours, actor=role, person=5, role="coach"), current, 403)
            prior = role
        if saved:
            require(history == saved, "Linked history changed after restart")
        saved.update(history)

    run(folder, clean, inspect)
    run(folder, clean, inspect)
    print("Staff history: one D2 identity, three distinct event streams, round trip and restart OK.")


def check():
    clean = launcher.clean_environment()
    with TemporaryDirectory(prefix="migo-staff-history-") as root:
        first, second = (Path(root)/name for name in ("first", "second"))
        saved = {}
        rule_key = str(uuid4())

        def receipt(post, session, run_id, expected_partition, saved_version):
            query = dict(actor="owner", action="lookup", lookup="set", run=run_id, key=rule_key, revision=0)
            if expected_partition is None:
                post("/coach-pay", query, session, 403)
                return
            require(post("/coach-pay", query, session) == dict(run=run_id, key=rule_key, lookup="set",
                    coachPayPartition=expected_partition, saved=saved_version), "Owner receipt crossed a D2 boundary")

        def exercise(port, key):
            codes = credentials(first.with_suffix(".txt"))
            post, login = staff_client(Club(port, key), codes)
            owner, peer, admin, coach, other, finance = (login(i) for i in (0, 1, 2, 4, 5, 6))
            options = dict(action="options", actor="owner")
            policy = post(PATH, options, owner)
            run_id = policy["run"]
            require(policy == dict(run=run_id, revision=0, personal=False, adminShifts=False, coaches=[]),
                    "Expected owner-only history")
            post(PATH, options, coach, 403)
            post(PATH, options, None, 403)
            post(PATH, dict(options, tenant=1), owner, 400)
            change = dict(action="save", actor="owner", run=run_id, revision=0, personal=True, adminShifts=False)
            post(PATH, dict(change, actor="admin"), admin, 403)
            post(PATH, dict(change, adminShifts=None), owner, 400)
            shifts = dict(actor="owner", action="hours", role="coach", person=5, run=run_id, revision=0)
            mine = dict(actor="coach", action="hours", run=run_id, revision=0)
            for request, who in ((mine, coach), (dict(shifts, actor="admin"), admin),
                                 (dict(mine, actor="finance", action="access"), finance)):
                post(PATH, request, who, 403)
            require(post(PATH, shifts, owner)["history"] == dict(entries=[], more=False), "Initial history not empty")
            for version in range(1, 14):
                post("/staff", dict(action="hours", person=5, role="coach", revision=version,
                                    hours=[10 if version % 2 else 11, 18]*7), owner if version % 2 else peer)
            access = dict(action="access", person=5, role="coach", revision=1, enabled=False)
            post("/staff", access, owner)
            post("/staff", dict(access, revision=2, enabled=True), peer)
            post(PATH, mine, coach, 403)
            coach = login(4)
            page = post(PATH, shifts, owner)["history"]
            require(page["more"] and [e["revision"] for e in page["entries"]] == list(range(14, 2, -1)),
                    "Missing recent shifts")
            last = post(PATH, dict(shifts, before=3), owner)["history"]
            row, = last["entries"]
            require(not last["more"] and row["revision"] == 2 and row["author"] == 1
                    and row["previous"] == [9, 21]*7 and row["hours"] == [10, 18]*7,
                    "Missing original hours")
            history = post(PATH, dict(shifts, action="access"), peer)["history"]["entries"]
            require([(e["enabled"],e["revision"],e["author"]) for e in history] == [(True,3,2),(False,2,1)]
                    and all(datetime.fromisoformat(e["at"]).utcoffset().total_seconds() == 7*3600 for e in history), "Lost access events")
            # A second owner can read their own events even when both optional grants are off.
            pay_day = post("/coach-pay", dict(actor="owner", action="read"), peer)
            partition = pay_day["coachPayPartition"]
            rule = {"actor": "owner", "action": "set", "from": pay_day["today"], "run": run_id,
                    "revision": 0, "key": rule_key, "terms": dict(lesson=dict(kind="percent", value=3750))}
            require(post("/coach-pay", rule, peer)["saved"] == 1, "Missing training rule")
            receipt(post, peer, run_id, partition, 1)
            saved.update(pay_slot=partition, pay_owner=peer)
            self_access = dict(action="access", actor="owner", run=run_id, revision=0)
            pause = dict(action="access", person=2, role="owner", revision=1, enabled=False)
            post("/staff", pause, owner)
            receipt(post, peer, run_id, None, None)
            post(PATH, self_access, peer, 403)
            post("/staff", dict(pause, revision=2, enabled=True), owner)
            receipt(post, peer, run_id, None, None)
            post(PATH, self_access, peer, 403)
            peer = login(1)
            receipt(post, peer, run_id, partition, 1)
            owner_events = post(PATH, self_access, peer)["history"]
            require(not owner_events["more"] and
                    [(e["revision"], e["enabled"], e["author"]) for e in owner_events["entries"]]
                    == [(3, True, 1), (2, False, 1)], "Wrong personal owner events")
            require(owner_events == post(PATH, dict(self_access, person=2, role="owner"), owner)["history"],
                    "Owner's personal and explicit access histories differ")
            require(post(PATH, self_access, owner)["history"] == dict(entries=[], more=False),
                    "Events leaked to the author’s personal history")
            saved["owner_events"] = owner_events
            # Two independent owners see version 0. Only one save may advance it.
            with ThreadPoolExecutor(max_workers=2) as pool:
                results = list(pool.map(lambda who: post(PATH, change, who, (200, 409)), (owner, peer)))
            require(sum(r.get("revision") == 1 for r in results) == 1 and results.count({"error":"stale"}) == 1,
                    "Concurrent change not serialized")
            require(post(PATH, dict(change, revision=1), peer)["revision"] == 1, "Duplicate settings")
            post(PATH, mine, coach, 409)
            current = dict(mine, revision=1)
            own = post(PATH, current, coach)["history"]
            require(own == dict(page, entries=[dict(e, author=None) for e in page["entries"]]), "Self scope")
            tail = dict(entries=[dict(row, author=None)], more=False)
            require(post(PATH, dict(current, before=3), coach)["history"] == tail, "Coach lost first shift")
            events = post(PATH, dict(current, action="access"), coach)["history"]["entries"]
            require(events == [dict(e, author=None) for e in history], "Author visible outside owner")
            require(not post(PATH, current, other)["history"]["entries"], "Other coach history")
            post(PATH, dict(current, person=5, role="coach"), other, 403)
            post(PATH, dict(current, actor="admin", person=5, role="coach"), admin, 403)
            post(PATH, dict(current, actor="finance", action="access", person=5, role="coach"), finance, 403)
            update = dict(change, revision=1, personal=False, adminShifts=True)
            require(post(PATH, update, owner)["revision"] == 2, "Admin policy not saved")
            post(PATH, dict(current, before=3), coach, 403)
            roster = post(PATH, dict(options, actor="admin"), admin)
            require([m["person"] for m in roster["coaches"]] == [5,6] and
                    all(set(m) == {"person","name"} for m in roster["coaches"]), "Unexpected admin roster")
            allowed = dict(shifts, actor="admin", revision=2)
            require(post(PATH, allowed, admin)["history"] == own, "Admin shift projection")
            require(post(PATH, dict(allowed, before=3), admin)["history"] == tail, "Admin lost first shift")
            post(PATH, dict(allowed, action="access"), admin, 403)
            post(PATH, dict(allowed, role="finance"), admin, 400)
            post(PATH, dict(allowed, actor="finance"), finance, 403)
            post(PATH, dict(allowed, before=1), admin, 400)
            require(post(PATH, dict(change, revision=2, adminShifts=True), peer)["revision"] == 3,
                    "Independent grants")
            require(post(PATH, dict(current, revision=3, actor="admin", action="access"), admin)["history"]
                    == dict(entries=[], more=False), "Combined grants changed admin access scope")
            post(PATH, dict(allowed, action="access", revision=3), admin, 403)
            post(PATH, dict(allowed, before=3), admin, 409)
            saved.update(owner=owner, shifts=shifts, page=page, tail=tail)

        run(first, clean, exercise, version=3)
        print("Staff history: owner, self, admin shifts, competing saves, redaction and pagination OK.")

        def isolated(port, key):
            post, login = staff_client(Club(port, key), credentials(second.with_suffix(".txt")))
            owner = login(0)
            options = dict(actor="owner", action="options")
            post(PATH, options, saved["owner"], 403)
            policy = post(PATH, options, owner)
            require(policy["revision"] == 0 and not policy["personal"] and not policy["adminShifts"], "Foreign policy")
            peer = login(1)
            pay = post("/coach-pay", dict(actor="owner", action="read"), peer)
            require(pay["coachPayPartition"] != saved["pay_slot"], "Different clubs shared a recovery slot")
            receipt(post, peer, policy["run"], pay["coachPayPartition"], None)
            receipt(post, saved["pay_owner"], policy["run"], None, None)
            post(PATH, saved["shifts"], owner, 409)
            request = dict(saved["shifts"], run=policy["run"])
            require(not post(PATH, request, owner)["history"]["entries"], "Foreign shifts")
            same_number = dict(action="access", actor="owner", run=policy["run"], revision=0)
            require(post(PATH, same_number, peer)["history"] == dict(entries=[], more=False),
                    "Owner history from the other club")
            post("/staff", dict(action="hours", person=5, role="coach", revision=1, hours=[12, 19]*7), owner)
            event, = post(PATH, request, owner)["history"]["entries"]
            require(event["hours"] == [12, 19]*7, "Wrong club hours")

        run(second, clean, isolated, version=5)

        def reopened(port, key):
            post, login = staff_client(Club(port, key), credentials(first.with_suffix(".txt")))
            owner, admin = login(0), login(2)
            policy = post(PATH, dict(actor="owner", action="options"), owner)
            require(policy["revision"] == 3 and policy["personal"] and policy["adminShifts"], "Lost policy")
            peer = login(1)
            receipt(post, peer, policy["run"], saved["pay_slot"], 1)
            query = dict(saved["shifts"], run=policy["run"], revision=3)
            require(post(PATH, query, owner)["history"] == saved["page"], "History changed across restart")
            admin_tail = dict(query, actor="admin", before=3)
            coach_tail = dict(query, actor="coach", person=None, role=None, before=3)
            coach = login(4)
            post(PATH, dict(query, actor="admin"), admin)
            require(post(PATH, admin_tail, admin)["history"] == saved["tail"], "Admin tail changed on restart")
            require(post(PATH, coach_tail, coach)["history"] == saved["tail"], "Coach tail changed on restart")
            post(PATH, dict(actor="owner", action="save", run=policy["run"], revision=3,
                            personal=False, adminShifts=False), owner)
            post(PATH, admin_tail, admin, 403)
            post(PATH, coach_tail, coach, 403)
            post(PATH, dict(query, revision=4, actor="coach", person=None, role=None), login(4), 403)
            own = dict(action="access", actor="owner", run=policy["run"], revision=4)
            require(post(PATH, own, peer)["history"] == saved["owner_events"],
                    "Owner history changed across restart or revocation")

        run(first, clean, reopened)
        print("Coach receipts: matching owner numbers across clubs, suspension, reinstatement and restart OK.")
        print("Staff history: two clubs with matching staff numbers, restart and revocation OK.")
        linked_assignments(second, clean)


if __name__ == "__main__":
    check()
