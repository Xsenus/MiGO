"""Verify old events on disposable PG18 copies from a trusted earlier Release build."""
import argparse
from datetime import datetime
from pathlib import Path
import re
import shutil
import subprocess
from tempfile import TemporaryDirectory

from check_club_staff import staff_client
from check_club_state import check_roster
from check_club_upgrade import profile, snapshot
from check_coach_statement_copy import check_assignment
from check_coach_upgrade import original, run
from check_local_club import Club, require
from check_staff_history import PATH
from club_state import installation, reopen
import run_local_club as launcher
from upgrade_local_club import upgrade


def events(folder, clean):
    # Only ever open a disposable copy. Hash all columns including the original timestamps.
    with installation(folder, None, launcher.ROOT):
        sql = b"""
        SET TIME ZONE 'UTC';
        SELECT encode(sha256(convert_to(jsonb_build_array(
          (SELECT jsonb_agg(e ORDER BY tenant,venue,actor,staff_id,revision) FROM club.staff_event e),
          (SELECT jsonb_agg(h ORDER BY tenant,venue,staff_id,revision) FROM club.shift_event h)
        )::text,'UTF8')),'hex') AS event_hash;
        """
        result = subprocess.run(
            ["postgres", "--single", "-D", folder / "data", "-j", "-c", "default_transaction_read_only=on", "postgres"],
            input=sql.strip()+b"\n\n", cwd=folder, env=clean, capture_output=True, timeout=30, check=True)
    found = re.findall(rb'event_hash = "([0-9a-f]{64})"', result.stdout)
    require(len(found) == 1, "Expected event snapshot")
    return found[0]


def refused(source, destination, version):
    try:
        upgrade(source, destination, history_format=version)
    except (ValueError, OSError):
        require(not destination.exists() and not list(destination.parent.glob(".migo-copy-*")), "Partial publication")
    else:
        raise AssertionError("Unexpected upgrade")


def check(old, folder, version):
    clean = launcher.clean_environment()
    source, target, scratch, extra = (folder/name for name in ("source", "updated", "scratch", "extra"))
    seed = original(old, clean, source, version)
    codes = seed["codes"]
    options = dict(action="options", actor="owner")

    def prepare(port, key):
        post, login = staff_client(Club(port, key), codes)
        owner = login(0)
        require(post(PATH, options, owner, 409) == {"error":"upgrade_required"}, "Unexpected migration on open")
        check_assignment(post, login, owner, seed)
        seed["owner"] = owner
        refused(source, extra, version)

    run(source, clean, prepare)
    before = snapshot(source)
    shutil.copytree(source, scratch)
    digest = events(scratch, clean)
    refused(source, extra, 8-version)
    require(upgrade(source, target, history_format=version) == version, "Format changed")
    require(reopen(source) == reopen(target), "Saved configuration changed")
    require(events(target, clean) == digest, "Changed existing events")
    observed = {}

    def inspect(port, key):
        api = Club(port, key)
        post, login = staff_client(api, codes)
        post("/staff", dict(action="current"), seed["owner"], 403)
        owner, admin = login(0), login(2)
        require(login(4)["roles"] == ["coach","finance"], "Lost linked roles")
        coach, other = profile(post, codes[4]), login(5)
        check_roster(seed["team"], post("/staff", dict(action="team"), owner)["members"])
        personal = [post("", dict(actor="coach"), who)["calendar"]["bookings"] for who in (coach, other)]
        require(personal == seed["calendars"], "Changed existing lessons")
        api.read("player")
        require(api.post("player", seed["move"], lookup=True)["result"] == seed["receipt"], "Transfer changed")
        tariff = post("/tariffs", dict(actor="owner", action="read", run=api.run), owner)
        require(tariff["history"] == seed["history"], "Changed tariff history")
        policy = post(PATH, options, owner)
        default = not observed
        require(policy == dict(run=api.run, revision=0 if default else 1, personal=not default,
                               adminShifts=False, coaches=[]), "Unexpected permissions")
        request = dict(actor="owner", action="hours", role="coach", person=5, run=api.run,
                       revision=policy["revision"])
        post(PATH, dict(request, actor="admin"), admin, 403)
        shifts = post(PATH, request, owner)["history"]
        access = post(PATH, dict(request, action="access"), owner)["history"]
        require(not shifts["more"] and not access["more"], "Unexpected continuation")
        row, = shifts["entries"]
        require(row["revision"] == 2 and row["previous"] == [9,21]*7 and row["hours"] == [10,18]*7
                and row["author"] == 1, "Lost original shift")
        require([(e["revision"],e["enabled"],e["author"]) for e in access["entries"]] == [(3,True,2),(2,False,1)],
                "Lost role changes")
        for item in [row, *access["entries"]]:
            require(datetime.fromisoformat(item["at"]).utcoffset().total_seconds() == 7*3600, "Invalid event time")
        own = dict(actor="coach", action="hours", run=api.run, revision=1)
        if default:
            post(PATH, dict(own, revision=0), coach, 403)
            update = dict(actor="owner", action="save", personal=True, adminShifts=False, revision=0, run=api.run)
            require(post(PATH, update, owner)["revision"] == 1, "Failed to save permission")
            observed.update(access=access, shifts=shifts)
        else:
            require(observed == dict(access=access, shifts=shifts), "Changed history on restart")
        require(post(PATH, own, coach)["history"] == dict(entries=[dict(row, author=None)], more=False), "Self scope")
        require(not post(PATH, own, other)["history"]["entries"], "Wrong coach")

    run(target, clean, inspect)
    saved = snapshot(target)
    refused(target, extra, version)
    require(saved == snapshot(target), "Repeat changed installed history")
    run(target, clean, inspect)
    require(events(target, clean) == digest and snapshot(source) == before, "Events or stopped source changed")
    print(f"Staff history copy {version}: source, roles, lessons, tariffs, events, grants, refusals and restart OK.")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__, allow_abbrev=False)
    parser.add_argument("--old-root", type=Path, required=True)
    earlier = parser.parse_args().old_root.resolve(strict=True)
    for fmt in (3, 5):
        with TemporaryDirectory(prefix="migo-staff-history-copy-") as root:
            check(earlier, Path(root).resolve(), fmt)
