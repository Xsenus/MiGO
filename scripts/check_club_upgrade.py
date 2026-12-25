"""PG18 round trip from a separate trusted Release build of LocalClub 2, 3, 4 or 5."""
import argparse
from datetime import date
import hashlib
import json
from pathlib import Path
import re
import shutil
import subprocess
from tempfile import TemporaryDirectory
from time import monotonic
from types import SimpleNamespace
from unittest.mock import patch
from uuid import UUID, uuid4

import run_local_club as launcher
from check_club_staff import staff_client
from check_club_state import check_roster
from check_local_club import Club, choice, command, find, require
from club_state import installation, reopen
from upgrade_local_club import StaffAlreadyCurrent, upgrade

STATUS = dict(actor="coach", action="status")
LINKS = "/staff/links"


def snapshot(folder):
    result = {}
    for path in folder.rglob("*"):
        if path.is_file():
            with path.open("rb") as stream:
                result[path.relative_to(folder)] = hashlib.file_digest(stream, "sha256").digest()
    return result


def check_repeat_refused(root, **options):
    before = snapshot(root)
    destination = root.with_suffix(".again")
    try:
        upgrade(root, destination, **options)
    except ValueError as error:
        if options.get("staff_format"):
            require(isinstance(error, StaffAlreadyCurrent), "Unexpected reason for refusing a complete club")
        require(not destination.exists(), "Repeat published another copy")
        require(not list(root.parent.glob(".migo-copy-*")), "Repeat left a staging directory")
        require(snapshot(root) == before, "Repeat changed the upgraded club")
    else:
        raise AssertionError("Repeated upgrade accepted")


def confirmation_time(root, clean, intent, *, removed=False):
    """Read one timestamp only, in a stopped, temporary format-4 test's upgraded copy."""
    table = "club.channel_removal" if removed else "migo_channel.binding"
    removal = "AND isfinite(b.removed_at) AND b.removed_at >= coalesce(b.linked_at,i.starts_at)" if removed else ""
    sql = f"""
        SELECT coalesce((extract(epoch FROM b.linked_at)*1000000)::bigint::text,'unknown') AS migo_confirmation
        FROM {table} b JOIN migo_channel.intent i USING(tenant_id,account_id,intent_id)
        WHERE b.intent_id='{UUID(intent)}' AND i.provider='Max'
          AND (b.linked_at IS NULL OR (b.linked_at >= i.starts_at AND b.linked_at < i.expires_at))
          {removal};
    """
    with installation(root, None, launcher.ROOT) as state:
        db = root / "data"
        require(state["format"] == "local-club/5" and not (db / "postmaster.pid").exists(),
                "Expected a stopped test copy")
        result = subprocess.run(
            ["postgres", "--single", "-D", db, "-j", "-c", "default_transaction_read_only=on", "postgres"],
            input=(sql.strip()+"\n\n").encode("ascii"), cwd=root, env=clean,
            capture_output=True, timeout=30, check=True)
    values = re.findall(rb'migo_confirmation = "(unknown|[0-9]+)"', result.stdout)
    require(len(values) == 1, "Missing, duplicate or invalid confirmation time")
    return values[0]


def credentials(file):
    return re.findall(r"^[0-9a-f]{24}$", file.read_text(encoding="utf-8"), re.MULTILINE)


def profile(post, code):
    return post("/staff", dict(action="login", assignment="coach", code=code))


def legacy_rows(roster, codes):
    # The v2 initializer assigned staff numbers from the launcher, including
    # for people who happen to have the same display name across two roles.
    return [dict(id=i, actor=role, label=name, digest=hashlib.sha256(code.encode("ascii")).hexdigest())
            for i, ((role, _, name), code) in enumerate(zip(roster, codes, strict=True), 1)]


def change_group(root, clean, access, *, unlink=False):
    args = SimpleNamespace(append_staff=None, staff_codes=None, link_staff=not unlink, unlink_staff=unlink)
    with installation(root, None, launcher.ROOT) as state, \
            patch.object(launcher, "link_inputs", return_value=[access[i] for i in (0, 4, 6)]), \
            patch.object(launcher, "confirm_links", return_value=True):
        launcher.run(args, clean, root, state=state)


def create(old, clean, root, linked, version, *, paid_lessons=False):
    file = root.with_suffix(".txt")
    roster = launcher.ROOT / "tests/club-web/linked-roster.json" if version == 3 else None
    if version == 2:
        roster = root.with_suffix(".json")
        roster.write_text(json.dumps(dict(owner=["One", "Two"], admin=["Three", "Four"],
                                          coach=["Same", "Six"], finance=["Same", "Eight"])))
    args = SimpleNamespace(staff_roster=roster, staff_codes=file, append_staff=None, port=3137, database_only=False)
    expected = {"version": version, "payments": []}

    def prepare(port, key):
        api = Club(port, key)
        post, login = staff_client(api, credentials(file))
        owner, admin = login(0), login(2)
        shift = dict(action="hours", role="coach", person=5, revision=1, hours=[10, 17 if linked else 18]*7)
        expected["team"] = post("/staff", shift, owner)["members"]
        if version == 2:
            pause = dict(action="access", person=8, role="finance", enabled=False, revision=1)
            expected["team"] = post("/staff", pause, owner)["members"]
            login(7, 403)
        board = post("", dict(actor="admin"), admin)
        if version == 2 or paid_lessons:
            day = board["calendar"]["days"][4]
            band = {"from": day, "through": day, "days": [date.fromisoformat(day).isoweekday()],
                    "court": 1, "start": 15, "end": 16, "price": 157500 if linked else 141000, "coach": 62500}
            request = dict(actor="owner", run=board["run"], revision=1, **command("add", band=band))
            saved = post("/tariffs", request, owner)
            require(saved["saved"] == 2 and saved["history"][0]["band"] == band, "Missing initial tariff")
            expected["tariff"] = {k: saved[k] for k in ("revision", "rules", "history")}
            board = post("", dict(actor="admin"), admin)
        cal = board["calendar"]
        expected["lessons"] = []
        for coach, court, customer in ((5, 1, "player"), (6, 2, "guest")):
            lesson = command("book", coachId=coach, customer=customer, **choice(cal, cal["days"][4], "15:00", court, True))
            receipt = post("", dict(actor="admin", run=board["run"], command=lesson), admin)["result"]
            if version == 2 or paid_lessons:
                payment = command("pay", find(api.read(customer), receipt))
                paid = api.post(customer, payment)
                receipt = paid["result"]
                row = find(paid["calendar"], receipt)
                require(row["payment"] == "paid" and row["price"] == lesson["price"], "Wrong test payment")
                if court == 1:
                    require(row["price"] == band["price"] + band["coach"], "Wrong coached price")
                expected["payments"].append((customer, payment, receipt, row))
            personal = post("", dict(actor="coach"), login(coach-1))["calendar"]
            require(find(personal, receipt)["coachId"] == coach, "Missing initial lesson")
            expected["lessons"].append(personal["bookings"])

    def confirm(port, key):
        post, login = staff_client(Club(port, key), access)
        who = login(4) if version == 2 and not linked else profile(post, access[4])
        expected["old"] = who
        if version == 2:
            login(7, 403)
            if linked:
                require(login(4)["roles"] == ["coach", "finance"], "Missing original group")
                login(6, 403)
            else:
                login(6)
            return
        if version == 3:
            expected["native"] = post("/staff", dict(action="login", code=access[8]))
            require(expected["native"] == dict(signedIn=False, roles=["coach", "finance"]), "Missing native roles")
            require(not post("/staff", dict(action="current"), who).get("simulatedChannels"), "Unexpected channels")
            return
        cancelled = dict(actor="coach", action="start", provider="Telegram", request=str(uuid4()))
        idle = post(LINKS, cancelled, who)["channels"][1]["intent"]
        expected["cancelled"] = dict(actor="coach", action="simulate", provider="Telegram", intent=idle)
        post(LINKS, dict(expected["cancelled"], action="withdraw"), who)
        for position, provider in enumerate(("Max", "Telegram")):
            start = dict(actor="coach", action="start", provider=provider, request=str(uuid4()))
            pending = post(LINKS, start, who)["channels"][position]["intent"]
            require(pending, "No synthetic request")
            proof = dict(actor="coach", action="simulate", provider=provider, intent=pending)
            if position:
                expected["pending"] = proof
            else:
                require(post(LINKS, proof, who)["channels"][0]["confirmed"], "Initial link unavailable")
                expected["imported_intent"] = pending
                if version == 5:
                    expected["imported_row"] = post(LINKS, STATUS, who)["channels"][0]

    # Always initialize the old schema with its original Release build.
    enroll = legacy_rows if version == 2 else launcher.enrollment
    with patch.object(launcher, "ROOT", old), patch.object(launcher, "enrollment", enroll):
        with installation(root, file, old, channels=version >= 4) as state:
            state["format"] = f"local-club/{version}"
            launcher.run(args, clean, root, state=state, verify=prepare)
    access = credentials(file)
    args.staff_codes = None
    # Grouping was added later and supports stopped v2 installations.
    with patch.object(launcher, "ROOT", launcher.ROOT if version == 2 and linked else old):
        if linked:
            change_group(root, clean, access)
        with installation(root, None, launcher.ROOT) as state:
            launcher.run(args, clean, root, state=state, verify=confirm)
    return expected, access


def check_paid_lessons(api, post, owner, expected, other, *, replay=False):
    for customer, payment, receipt, row in expected["payments"]:
        api.read(customer)
        # Verify the original receipt before any replay could create a new one.
        found = api.post(customer, payment, lookup=True)
        require(found["result"] == receipt and find(found["calendar"], receipt) == row,
                "Lost original receipt or paid lesson")
        if replay:
            require(api.write(customer, payment) == row, "Payment replay changed a paid lesson")
    for customer, payment, _, _ in other["payments"]:
        require(api.post(customer, payment, lookup=True)["result"] is None, "Other club's receipt was visible")
    actual = post("/tariffs", dict(actor="owner", action="read", run=api.run), owner)
    require({k: actual[k] for k in expected["tariff"]} == expected["tariff"], "Tariff history changed")


def verify_copy(root, clean, original, foreign, linked, *, rollback=False, devices=False, reissue=False, complete=False):
    expected, codes = original
    channels = reopen(root)["format"] in ("local-club/4", "local-club/5")
    legacy = expected["version"] == 2
    settings = "/staff/channel/settings"
    rules = ["Max/coach/code"] if linked else ["Telegram/coach/linked"]

    def replay(api, post, owner):
        check_paid_lessons(api, post, owner, expected, foreign[0], replay=True)

    def verify(port, key):
        api = Club(port, key)
        post, login = staff_client(api, codes)
        post("/staff", dict(action="current"), expected["old"], 403)
        post("/staff", dict(action="current"), foreign[0]["old"], 403)
        if not rollback and channels:
            require(post(settings, dict(action="options")) == dict(revision=1, rules=[], temporary=False),
                    "Upgrade enabled messenger login without owner approval")
            post(LINKS, STATUS, expected["old"], 403)
            post(LINKS, STATUS, foreign[0]["old"], 403)
        post("/staff", dict(action="login", code=foreign[1][4]), expected=403)
        owner = login(0)
        check_roster(expected["team"], post("/staff", dict(action="team"), owner)["members"])
        if linked:
            require(login(4)["roles"] == ["coach", "finance"], "Assignments lost")
            login(6, 403)
        else:
            login(6)
        if "native" in expected:
            require(login(8) == expected["native"], "Native assignments changed")
            native = profile(post, codes[8])
            require(not post("", dict(actor="coach"), native)["calendar"]["bookings"], "Unrelated coach got lessons")
            if not rollback and channels:
                require(not any(row["confirmed"] or row["intent"] for row in post(LINKS, STATUS, native)["channels"]),
                        "Unrelated coach inherited a channel")
        if expected["payments"]:
            replay(api, post, owner)
        if legacy:
            login(7, 403)
            if not linked and not rollback:
                post("/staff", dict(action="login", assignment="finance", code=codes[4]), expected=403)
                post("/staff", dict(action="login", assignment="coach", code=codes[6]), expected=403)
        who = profile(post, codes[4]) if linked or not rollback else login(4)
        peer = login(5)

        def lessons():
            return [post("", dict(actor="coach"), user)["calendar"]["bookings"] for user in (who, peer)]

        require(lessons() == expected["lessons"], "Personal schedule changed")
        if complete:
            current = post("/staff", dict(action="current"), who)
            require(bool(current.get("staffRecovery")) == channels, "Unexpected channel recovery state")
            if channels:
                policy = post("/staff/recovery", dict(action="policy", actor="coach"), who)
                require(policy == dict(revision=1, allowed=False), "Automatic opt-in during upgrade")
        if devices or complete:
            listing = dict(actor="coach", action="list")
            endpoint = "/staff/devices"
            require(post("/staff", dict(action="current"), who).get("personalDevices"), "Feature unavailable")
            second = profile(post, codes[4])
            target = post(endpoint, listing, second)["current"]
            require(post(endpoint, listing, who)["others"] == [target], "Changed inventory after copy")
            command = dict(listing, action="end", device=target["reference"])
            if linked:
                post(endpoint, dict(command, code=codes[6]), who, 400)
            post(endpoint, dict(command, code=codes[4]), who)
            post("/staff", dict(action="current"), second, 403)
            require(lessons() == expected["lessons"], "Closing another session changed a lesson")
        if "pending" in expected:
            post(LINKS, expected["cancelled"], who, 409)
            post(LINKS, expected["pending"], who, 409)
            current = post(LINKS, STATUS, who)
        elif not channels:
            require(not post("/staff", dict(action="current"), who).get("simulatedChannels"), "Changed source")
            return
        else:
            for device in (who, peer):
                fresh = post(LINKS, STATUS, device)
                require([r["provider"] for r in fresh["channels"]] == ["Max", "Telegram"] and
                        not any(r["confirmed"] or r["version"] or r["intent"] for r in fresh["channels"]),
                        "Enabling test providers must not link any account")
            start = dict(actor="coach", action="start", provider="Max", request=str(uuid4()))
            pending = post(LINKS, start, who)["channels"][0]["intent"]
            current = post(LINKS, dict(actor="coach", action="simulate", provider="Max", intent=pending), who)
        row, other = current["channels"]
        require(row["confirmed"] and not other["confirmed"] and not other["intent"], "Wrong restored links")
        if "imported_row" in expected:
            require(row == expected["imported_row"], "Original version 5 link changed")
        if rollback:
            if "imported_row" in expected:
                require(current["policy"] == dict(allowed=True, revision=1), "Source policy changed")
            else:
                require(not row.get("version") and not current.get("policy"), "Source changed format")
            return
        require(post(settings, dict(action="save", revision=1, rules=rules), owner) ==
                dict(revision=2, rules=rules, temporary=False), "Missing login settings after upgrade")
        require(current["policy"] == dict(allowed=True, revision=1) and row["version"], "Missing club rule")
        remove = dict(actor="coach", action="remove", provider="Max", revision=1, version=row["version"])
        post(LINKS, dict(remove, code=codes[4], version=None), who, 400)
        post(LINKS, dict(remove, code=codes[6]), who, 400)
        require(post(LINKS, STATUS, who) == current, "Refusal changed the profile")
        require(not post(LINKS, dict(remove, code=codes[4]), who)["channels"][0]["confirmed"],
                "Cannot remove imported link")
        start = dict(actor="coach", action="start", provider="Max", request=str(uuid4()))
        pending = post(LINKS, start, who)["channels"][0]["intent"]
        proof = dict(actor="coach", action="simulate", provider="Max", intent=pending)
        replacement = post(LINKS, proof, who)["channels"][0]
        require(replacement["confirmed"] and replacement["version"] != row["version"], "Reused imported version")
        post(LINKS, dict(remove, code=codes[4]), who, 409)
        if linked:
            post(LINKS, dict(actor="owner", action="policy", revision=1, allowed=False), owner)
        expected["replacement"] = replacement
        expected["new_intent"] = pending
        require(lessons() == expected["lessons"], "Removal changed lessons")

    def after_restart(port, key):
        api = Club(port, key)
        post, login = staff_client(api, codes)
        who, peer = profile(post, codes[4]), login(5)
        if expected["payments"]:
            replay(api, post, login(0))
        if legacy:
            login(7, 403)
            extra, = credentials(args.staff_codes)
            picked = post("/staff", dict(action="login", code=extra))
            require(picked == dict(signedIn=False, roles=["coach", "finance"]), "Cannot append linked roles")
            new_coach = profile(post, extra)
            require(not post("", dict(actor="coach"), new_coach)["calendar"]["bookings"], "Lessons leaked to new coach")
            finance = post("/staff", dict(action="login", assignment="finance", code=extra))
            post("/report", dict(actor="finance"), finance)
        require([post("", dict(actor="coach"), user)["calendar"]["bookings"] for user in (who, peer)]
                == expected["lessons"], "Lost lesson on second restart")
        if reissue or complete:
            owner = login(0)
            require(post("/staff", dict(action="current"), owner).get("staffReissue"), "Missing reissue on copy")
            preview = dict(action="preview", person=7 if linked else 5, role="finance" if linked else "coach", revision=1)
            endpoint = "/staff/reissue"
            before = post(endpoint, preview, owner)
            require([m["person"] for m in before["members"]] == ([5, 7] if linked else [5]), "Wrong primary scope")
            issue = dict(preview, action="issue", code=codes[0], verified=True, version=before["version"])
            new = post(endpoint, issue, owner)["code"]
            post("/staff", dict(action="current"), who, 403)
            login(4, 403)
            if linked:
                login(6, 403)
                money = post("/staff", dict(action="login", assignment="finance", code=new))
                post("/report", dict(actor="finance"), money)
            else:
                login(6)
            who = profile(post, new)
            require([post("", dict(actor="coach"), user)["calendar"]["bookings"] for user in (who, peer)]
                    == expected["lessons"], "Reissue changed schedules")
            if complete:
                replay(api, post, owner)
            require(post("/staff/devices", dict(actor="coach", action="list"), who)["others"] == [],
                    "Copy lost session management or kept a prior session")
        if not channels:
            require(not post("/staff", dict(action="current"), who).get("simulatedChannels"), "Unexpected channels")
            return
        current = post(LINKS, STATUS, who)
        require(post(settings, dict(action="options")) == dict(revision=2, rules=rules, temporary=False),
                "Login settings changed on restart")
        target = dict(allowed=False, revision=2) if linked else dict(allowed=True, revision=1)
        if "native" in expected:
            require(login(8) == expected["native"], "Native assignments changed after restart")
            other = profile(post, codes[8])
            require(not any(row["confirmed"] or row["intent"] for row in post(LINKS, STATUS, other)["channels"]),
                    "Link crossed assignments after restart")
        require(current["policy"] == target and current["channels"][0] == expected["replacement"],
                "Rule or link changed on second restart")
        if expected["version"] == 4 and not linked:
            remove = dict(actor="coach", action="remove", provider="Max", revision=1,
                          version=expected["replacement"]["version"], code=codes[4])
            require(not post(LINKS, remove, who)["channels"][0]["confirmed"], "Cannot archive new link")

    def separate(port, key):
        api = Club(port, key)
        post, login = staff_client(api, codes)
        replay(api, post, login(0))
        post("/report", dict(actor="finance"), login(6))
        require(post("", dict(actor="coach"), login(4))["calendar"]["bookings"] == expected["lessons"][0],
                "Splitting old assignments changed schedule")

    history = expected["version"] == 4 and not rollback
    if history:
        require(confirmation_time(root, clean, expected["imported_intent"]) == b"unknown",
                "Import invented a confirmation time")
    args = SimpleNamespace(append_staff=None, staff_codes=None, database_only=False, port=3137)
    with installation(root, None, launcher.ROOT) as state:
        launcher.run(args, clean, root, state=state, verify=verify)
    if history:
        require(confirmation_time(root, clean, expected["imported_intent"], removed=True) == b"unknown",
                "Removal backdated an imported link")
        actual_time = confirmation_time(root, clean, expected["new_intent"])
        require(actual_time != b"unknown", "Fresh confirmation has no timestamp")
    if not rollback:
        check_repeat_refused(root, login_settings=channels and not (devices or reissue or complete),
                             staff_format=expected["version"] if complete else None,
                             device_format=expected["version"] if devices else None,
                             reissue_format=expected["version"] if reissue else None)
        if legacy:
            args.append_staff = root.with_suffix(".add")
            args.staff_codes = root.with_suffix(".codes")
            args.append_staff.write_text(json.dumps({"people": [{"name": "New", "roles": ["coach", "finance"]}]}))
        with installation(root, None, launcher.ROOT) as state:
            launcher.run(args, clean, root, state=state, verify=after_restart)
        if history:
            require(confirmation_time(root, clean, expected["imported_intent"], removed=True) == b"unknown",
                    "Historical confirmation time changed")
            require(confirmation_time(root, clean, expected["new_intent"], removed=not linked) == actual_time,
                    "Fresh confirmation time changed during restart or removal")
            print("Format 4: unknown historical time and exact new timestamp preserved.")
        if legacy and linked:
            change_group(root, clean, codes, unlink=True)
            args.append_staff = args.staff_codes = None
            with installation(root, None, launcher.ROOT) as state:
                launcher.run(args, clean, root, state=state, verify=separate)


def verify_paused_reissue(source, old, clean, original):
    """Start from an extra copy. Pause the primary coach before upgrading, keep finance usable."""
    expected, codes = original
    paused = source.with_name("paused")
    target = source.with_name("paused-copy")
    shutil.copytree(source, paused)
    args = SimpleNamespace(append_staff=None, staff_codes=None, database_only=False, port=3137)
    access = dict(action="access", person=5, role="coach", revision=1, enabled=False)
    team = [dict(m, revision=2, enabled=False) if m["person"] == 5 else m for m in expected["team"]]
    replacement = []

    def finance_only(post, code):
        select = dict(action="login", code=code)
        require(post("/staff", select) == dict(signedIn=False, roles=["finance"]), "Unexpected enabled role")
        post("/staff", dict(select, assignment="coach"), expected=403)
        money = post("/staff", dict(select, assignment="finance"))
        post("/report", dict(actor="finance"), money)
        return money

    def suspend(port, key):
        post, login = staff_client(Club(port, key), codes)
        check_roster(team, post("/staff", access, login(0))["members"])
        finance_only(post, codes[4])

    def issue(port, key):
        post, login = staff_client(Club(port, key), codes)
        owner = login(0)
        check_roster(team, post("/staff", dict(action="team"), owner)["members"])
        money = finance_only(post, codes[4])
        endpoint = "/staff/reissue"
        preview = dict(action="preview", role="finance", person=7, revision=1)
        review = post(endpoint, preview, owner)
        require([(m["person"], m["role"], m["enabled"]) for m in review["members"]]
                == [(5, "coach", False), (7, "finance", True)], "Suspended role missing from review")
        request = dict(preview, action="issue", version=review["version"], verified=True, code=codes[0])
        replacement.append(post(endpoint, request, owner)["code"])
        post("/report", dict(actor="finance"), money, 403)
        login(4, 403)
        login(6, 403)
        finance_only(post, replacement[0])

    def resume(port, key):
        post, login = staff_client(Club(port, key), codes)
        owner = login(0)
        check_roster(team, post("/staff", dict(action="team"), owner)["members"])
        finance_only(post, replacement[0])
        restored = post("/staff", dict(access, revision=2, enabled=True), owner)["members"]
        check_roster([dict(m, revision=3) if m["person"] == 5 else m for m in expected["team"]], restored)
        who = profile(post, replacement[0])
        require([post("", dict(actor="coach"), user)["calendar"]["bookings"] for user in (who, login(5))]
                == expected["lessons"], "Changed personal schedules after reactivation")
        if "imported_row" in expected:
            require(post(LINKS, STATUS, who)["channels"][0] == expected["imported_row"], "Changed link after pause")

    with patch.object(launcher, "ROOT", old), installation(paused, None, old) as state:
        launcher.run(args, clean, paused, state=state, verify=suspend)
    before = snapshot(paused)
    upgrade(paused, target, reissue_format=expected["version"])
    for probe in (issue, resume):
        with installation(target, None, launcher.ROOT) as state:
            launcher.run(args, clean, target, state=state, verify=probe)
    require(before == snapshot(paused), "Source with suspended coach changed")
    print("Suspended coach, active finance, reissue, restart, explicit resume and personal lessons OK.")


def check(old, version, devices=False, reissue=False, complete=False):
    from_three = version == 3 and not (devices or reissue or complete)
    feature = dict(login_settings=version == 5)
    if devices:
        feature = dict(device_format=version)
    if reissue:
        feature = dict(reissue_format=version)
    if complete:
        feature = dict(staff_format=version)
    clean = launcher.clean_environment()
    with TemporaryDirectory(prefix="migo-upgrade-test-") as tmp:
        base = Path(tmp).resolve()
        one, two = base / "one", base / "two"
        left = create(old, clean, one, True, version, paid_lessons=complete)
        right = create(old, clean, two, False, version, paid_lessons=complete)
        before = [snapshot(one), snapshot(two)]
        mixed = base / "mixed"
        shutil.copytree(two, mixed)
        for key in ("CLUB_INSTALLATION", "CLUB_LOGIN_PASSWORD" if version < 4 else "CLUB_WRITER_PASSWORD"):
            state = reopen(two)
            state[key] = reopen(one)[key]
            (mixed / "state.json").write_text(json.dumps(state), encoding="utf-8")
            try:
                upgrade(mixed, base / "rejected", channels=from_three, accounts=version == 2, **feature)
            except (ValueError, subprocess.CalledProcessError):
                require(not (base / "rejected").exists() and not list(base.glob(".migo-copy-*")),
                        "Partial copy left after refusal")
            else:
                raise AssertionError("Accepted mismatched installation")
        for source, own, other in ((one, left, right), (two, right, left)):
            target = base / (source.name + "-upgraded")
            try:
                if complete:
                    upgrade(source, target, staff_format=5 if version == 3 else 3)
                elif reissue:
                    upgrade(source, target, reissue_format=5 if version == 3 else 3)
                elif devices:
                    upgrade(source, target, device_format=5 if version == 3 else 3)
                else:
                    upgrade(source, target, channels=not from_three)
            except ValueError:
                require(not target.exists(), "Published copy with wrong opt-in")
            else:
                raise AssertionError("Wrong opt-in accepted")
            for channels in ((False, True) if version == 2 else (from_three,)):
                target = base / (source.name + ("-channels" if channels else "-copy"))
                start = monotonic()
                result = upgrade(source, target, channels=channels, accounts=version == 2, **feature)
                wanted = 3 if not channels and version in (2, 3) else 5
                require(result == wanted and reopen(target)["format"] == f"local-club/{wanted}", "Wrong target")
                print(f"Stopped copy {version} to {result} plus verification: {monotonic()-start:.2f}s")
                verify_copy(target, clean, own, other, source == one, devices=devices, reissue=reissue, complete=complete)
        if reissue:
            verify_paused_reissue(one, old, clean, left)
        require(before == [snapshot(one), snapshot(two)], "Source changed")
        backup = base / "rollback"
        shutil.copytree(two if version == 2 else one, backup)
        with patch.object(launcher, "ROOT", old):
            if version == 2:
                verify_copy(backup, clean, right, left, False, rollback=True)
            else:
                verify_copy(backup, clean, left, right, True, rollback=True)
        if version == 2:
            grouped = base / "grouped"
            shutil.copytree(one, grouped)
            verify_copy(grouped, clean, left, right, True, rollback=True)
    print("LocalClub", version, "upgrade: two clubs, accounts, schedules, D2, refusals and rollback OK.")


def check_channel_recovery(old):
    """Two v5 installations with an existing MAX binding, with and without offline grouping."""
    clean = launcher.clean_environment()
    endpoint = "/staff/recovery"
    policy = dict(action="policy", actor="coach")
    save = dict(action="save", actor="owner", revision=1, allowed=True)
    args = SimpleNamespace(append_staff=None, staff_codes=None, database_only=False, port=3137)
    with TemporaryDirectory(prefix="migo-recovery-upgrade-") as tmp:
        base = Path(tmp).resolve()
        one, two = base / "one", base / "two"
        left = create(old, clean, one, True, 5, paid_lessons=True)
        right = create(old, clean, two, False, 5, paid_lessons=True)
        before = [snapshot(one), snapshot(two)]
        recovered = {}

        def verify(port, key):
            api = Club(port, key)
            post, login = staff_client(api, codes)
            owner = login(0)
            check_paid_lessons(api, post, owner, expected, foreign[0])
            who = profile(post, codes[4])
            require(post(endpoint, policy, who) == dict(revision=1, allowed=False), "Unexpected opt-in on copy")
            post(endpoint, policy, foreign[0]["old"], 403)
            post(endpoint, dict(save, code=foreign[1][0]), owner, 400)
            row = post(LINKS, STATUS, who)["channels"][0]
            require(row == expected["imported_row"], "Changed existing MAX binding")
            preview = dict(action="preview", actor="coach", provider="Max", version=row["version"])
            post(endpoint, preview, who, 403)
            post(endpoint, dict(save, code=codes[0]), owner)
            post(endpoint, dict(preview, version=foreign[0]["imported_row"]["version"]), who, 409)
            if linked:
                # The confirmed channel is on the retired credential's role.
                who = post("/staff", dict(action="login", assignment="finance", code=codes[4]))
                preview = dict(action="preview", actor="finance", provider="Telegram")
                start = dict(preview, action="start", request=str(uuid4()))
                intent = post(LINKS, start, who)["channels"][1]["intent"]
                proof = dict(preview, action="simulate", intent=intent)
                preview["version"] = post(LINKS, proof, who)["channels"][1]["version"]
            review = post(endpoint, preview, who)
            require([r["role"] for r in review["members"]] == (["coach","finance"] if linked else ["coach"]),
                    "Wrong assignments on upgraded copy")
            issue = dict(preview, action="simulate", request=review["request"], confirmed=True)
            recovered["code"] = post(endpoint, issue, who)["code"]
            login(4, 403)
            if linked:
                login(6, 403)
            else:
                login(6)

        def restart(port, key):
            api = Club(port, key)
            post, login = staff_client(api, codes)
            who = profile(post, recovered["code"])
            owner = login(0)
            check_roster(expected["team"], post("/staff", dict(action="team"), owner)["members"])
            check_paid_lessons(api, post, owner, expected, foreign[0])
            require(post(endpoint, policy, who) == dict(revision=2, allowed=True), "Lost opt-in")
            require(post(LINKS, STATUS, who)["channels"][0] == expected["imported_row"], "Lost earlier binding")
            require([post("", dict(actor="coach"), user)["calendar"]["bookings"] for user in (who, login(5))]
                    == expected["lessons"], "Changed lessons")
            if linked:
                money = post("/staff", dict(action="login", assignment="finance", code=recovered["code"]))
                post("/report", dict(actor="finance"), money)

        for source, (expected, codes), foreign, linked in ((one, left, right, True), (two, right, left, False)):
            target = base / (source.name + "-copy")
            require(upgrade(source, target, recovery=True) == 5, "Wrong recovery upgrade")
            for probe in (verify, restart):
                with installation(target, None, launcher.ROOT) as state:
                    launcher.run(args, clean, target, state=state, verify=probe)
            check_repeat_refused(target, recovery=True)
        require(before == [snapshot(one), snapshot(two)], "Source changed after recovery upgrade")
        backup = base / "rollback"
        shutil.copytree(one, backup)
        with patch.object(launcher, "ROOT", old):
            verify_copy(backup, clean, left, right, True, rollback=True)
    print("Recovery upgrade, two clubs, opt-in, MAX and Telegram, secondary role, restart and rollback OK.")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__, allow_abbrev=False)
    builds = parser.add_mutually_exclusive_group(required=True)
    builds.add_argument("--v5-repo", type=Path)
    builds.add_argument("--v4-repo", type=Path)
    builds.add_argument("--v3-repo", type=Path)
    builds.add_argument("--v2-repo", type=Path)
    builds.add_argument("--devices-v3-repo", type=Path)
    builds.add_argument("--devices-v5-repo", type=Path)
    builds.add_argument("--reissue-v3-repo", type=Path)
    builds.add_argument("--reissue-v5-repo", type=Path)
    builds.add_argument("--recovery-v5-repo", type=Path)
    builds.add_argument("--complete-v3-repo", type=Path)
    builds.add_argument("--complete-v5-repo", type=Path)
    args = parser.parse_args()
    for version, repo in ((3, args.complete_v3_repo), (5, args.complete_v5_repo)):
        if repo:
            check(repo.resolve(strict=True), version, complete=True)
    if args.recovery_v5_repo:
        check_channel_recovery(args.recovery_v5_repo.resolve(strict=True))
    for version, repo in ((3, args.reissue_v3_repo), (5, args.reissue_v5_repo)):
        if repo:
            check(repo.resolve(strict=True), version, reissue=True)
    for version, repo in ((3, args.devices_v3_repo), (5, args.devices_v5_repo)):
        if repo:
            check(repo.resolve(strict=True), version, devices=True)
    for version, repo in ((2, args.v2_repo), (3, args.v3_repo), (4, args.v4_repo), (5, args.v5_repo)):
        if repo:
            check(repo.resolve(strict=True), version)
