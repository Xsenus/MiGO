"""PG18 round trip from a separate trusted Release build of LocalClub 3 (#95) or 4 (#103)."""
import argparse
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
from uuid import uuid4

import run_local_club as launcher
from check_club_staff import staff_client
from check_club_state import check_roster
from check_local_club import Club, choice, command, find, require
from club_state import installation, reopen
from upgrade_local_club import upgrade

STATUS = dict(actor="coach", action="status")
LINKS = "/staff/links"


def snapshot(folder):
    result = {}
    for path in folder.rglob("*"):
        if path.is_file():
            with path.open("rb") as stream:
                result[path.relative_to(folder)] = hashlib.file_digest(stream, "sha256").digest()
    return result


def credentials(file):
    return re.findall(r"^[0-9a-f]{24}$", file.read_text(encoding="utf-8"), re.MULTILINE)


def profile(post, code):
    return post("/staff", dict(action="login", assignment="coach", code=code))


def create(old, clean, root, linked, from_three):
    file = root.with_suffix(".txt")
    roster = launcher.ROOT / "tests/club-web/linked-roster.json" if from_three else None
    args = SimpleNamespace(staff_roster=roster, staff_codes=file, append_staff=None, port=3137, database_only=False)
    expected = {}

    def prepare(port, key):
        post, login = staff_client(Club(port, key), credentials(file))
        owner, admin = login(0), login(2)
        shift = dict(action="hours", role="coach", person=5, revision=1, hours=[10, 17 if linked else 18]*7)
        expected["team"] = post("/staff", shift, owner)["members"]
        board = post("", dict(actor="admin"), admin)
        cal = board["calendar"]
        expected["lessons"] = []
        for coach, court, customer in ((5, 1, "player"), (6, 2, "guest")):
            lesson = command("book", coachId=coach, customer=customer, **choice(cal, cal["days"][4], "15:00", court, True))
            receipt = post("", dict(actor="admin", run=board["run"], command=lesson), admin)["result"]
            personal = post("", dict(actor="coach"), login(coach-1))["calendar"]
            require(find(personal, receipt)["coachId"] == coach, "Missing initial lesson")
            expected["lessons"].append(personal["bookings"])

    def confirm(port, key):
        post, _ = staff_client(Club(port, key), access)
        who = profile(post, access[4])
        expected["old"] = who
        if from_three:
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

    # Use the older initializer and API for both clubs. Never downgrade a v5 database.
    with patch.object(launcher, "ROOT", old):
        with installation(root, file, old, channels=not from_three) as state:
            state["format"] = "local-club/3" if from_three else "local-club/4"
            launcher.run(args, clean, root, state=state, verify=prepare)
        access = credentials(file)
        args.staff_codes = None
        if linked:
            with installation(root, None, old) as state, \
                    patch.object(launcher, "link_inputs", return_value=[access[i] for i in (0, 4, 6)]), \
                    patch.object(launcher, "confirm_links", return_value=True):
                args.link_staff, args.unlink_staff = True, False
                launcher.run(args, clean, root, state=state)
                args.link_staff = False
        with installation(root, None, old) as state:
            launcher.run(args, clean, root, state=state, verify=confirm)
    return expected, access


def verify_copy(root, clean, original, foreign, linked, *, rollback=False):
    expected, codes = original

    def verify(port, key):
        post, login = staff_client(Club(port, key), codes)
        post("/staff", dict(action="current"), expected["old"], 403)
        post("/staff", dict(action="current"), foreign[0]["old"], 403)
        if not rollback:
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
            if not rollback:
                require(not any(row["confirmed"] or row["intent"] for row in post(LINKS, STATUS, native)["channels"]),
                        "Unrelated coach inherited a channel")
        who = profile(post, codes[4])
        peer = login(5)

        def lessons():
            return [post("", dict(actor="coach"), user)["calendar"]["bookings"] for user in (who, peer)]

        require(lessons() == expected["lessons"], "Personal schedule changed")
        if "pending" in expected:
            post(LINKS, expected["cancelled"], who, 409)
            post(LINKS, expected["pending"], who, 409)
            current = post(LINKS, STATUS, who)
        elif rollback:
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
        if rollback:
            require(not row.get("version") and not current.get("policy"), "Source changed format")
            return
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
        require(lessons() == expected["lessons"], "Removal changed lessons")

    def after_restart(port, key):
        post, login = staff_client(Club(port, key), codes)
        who, peer = profile(post, codes[4]), login(5)
        current = post(LINKS, STATUS, who)
        target = dict(allowed=False, revision=2) if linked else dict(allowed=True, revision=1)
        if "native" in expected:
            require(login(8) == expected["native"], "Native assignments changed after restart")
            other = profile(post, codes[8])
            require(not any(row["confirmed"] or row["intent"] for row in post(LINKS, STATUS, other)["channels"]),
                    "Link crossed assignments after restart")
        require(current["policy"] == target and current["channels"][0] == expected["replacement"],
                "Rule or link changed on second restart")
        require([post("", dict(actor="coach"), user)["calendar"]["bookings"] for user in (who, peer)]
                == expected["lessons"], "Lost lesson on second restart")

    args = SimpleNamespace(append_staff=None, staff_codes=None, database_only=False, port=3137)
    with installation(root, None, launcher.ROOT) as state:
        launcher.run(args, clean, root, state=state, verify=verify)
    if not rollback:
        snapshot5 = snapshot(root)
        try:
            upgrade(root, root.with_suffix(".again"))
        except ValueError:
            require(not root.with_suffix(".again").exists() and snapshot(root) == snapshot5, "Repeat changed club")
        else:
            raise AssertionError("Repeated upgrade accepted")
        with installation(root, None, launcher.ROOT) as state:
            launcher.run(args, clean, root, state=state, verify=after_restart)


def check(old, from_three):
    clean = launcher.clean_environment()
    with TemporaryDirectory(prefix="migo-upgrade-test-") as tmp:
        base = Path(tmp).resolve()
        one, two = base / "one", base / "two"
        left = create(old, clean, one, True, from_three)
        right = create(old, clean, two, False, from_three)
        before = [snapshot(one), snapshot(two)]
        mixed = base / "mixed"
        shutil.copytree(two, mixed)
        for key in ("CLUB_INSTALLATION", "CLUB_LOGIN_PASSWORD" if from_three else "CLUB_WRITER_PASSWORD"):
            state = reopen(two)
            state[key] = reopen(one)[key]
            (mixed / "state.json").write_text(json.dumps(state), encoding="utf-8")
            try:
                upgrade(mixed, base / "rejected", channels=from_three)
            except (ValueError, subprocess.CalledProcessError):
                require(not (base / "rejected").exists() and not list(base.glob(".migo-copy-*")),
                        "Partial copy left after refusal")
            else:
                raise AssertionError("Accepted mismatched installation")
        for source, own, other in ((one, left, right), (two, right, left)):
            target = base / (source.name + "-upgraded")
            try:
                upgrade(source, target, channels=not from_three)
            except ValueError:
                require(not target.exists(), "Published copy with wrong opt-in")
            else:
                raise AssertionError("Wrong opt-in accepted")
            start = monotonic()
            upgrade(source, target, channels=from_three)
            print(f"Stopped copy plus verification: {monotonic()-start:.2f}s")
            verify_copy(target, clean, own, other, source == one)
        require(before == [snapshot(one), snapshot(two)], "Source changed")
        backup = base / "rollback"
        shutil.copytree(one, backup)
        with patch.object(launcher, "ROOT", old):
            verify_copy(backup, clean, left, right, True, rollback=True)
    print("LocalClub", 3 if from_three else 4, "to 5: two clubs, accounts, schedules, D2, refusals and rollback OK.")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__, allow_abbrev=False)
    builds = parser.add_mutually_exclusive_group(required=True)
    builds.add_argument("--v4-repo", type=Path)
    builds.add_argument("--v3-repo", type=Path)
    args = parser.parse_args()
    check((args.v4_repo or args.v3_repo).resolve(strict=True), args.v3_repo is not None)
