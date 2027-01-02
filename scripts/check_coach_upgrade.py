"""Check a private PG18 copy from a trusted pre-accrual LocalClub Release build."""
import argparse
from pathlib import Path
import shutil
import subprocess
from tempfile import TemporaryDirectory
from types import SimpleNamespace
from unittest.mock import patch
from uuid import uuid4

import run_local_club as launcher
from check_club_staff import staff_client
from check_club_state import check_roster
from check_club_upgrade import change_group, credentials, profile, snapshot
from check_local_club import Club, choice, command, find, require
from club_state import installation, reopen
from upgrade_local_club import CoachCopyRefused, upgrade


def run(folder, clean, verify, *, version=None, notice_waiting_minutes=None):
    staff = folder.with_suffix(".txt") if version else None
    args = SimpleNamespace(append_staff=None, staff_codes=staff, staff_roster=None,
                           database_only=False, port=launcher.port(), notice_waiting_minutes=notice_waiting_minutes)
    with installation(folder, staff, launcher.ROOT, channels=version == 5) as state:
        launcher.run(args, clean, folder, state=state, verify=verify)


def original(old, clean, source, version):
    result = {"version": version}

    def prepare(port, key):
        player = Club(port, key)
        codes = credentials(source.with_suffix(".txt"))
        post, login = staff_client(player, codes)
        owner = login(0)
        first, day = player.read("player")["days"][3:5]
        band = dict(days=list(range(1, 8)), start=15, end=17, court=2, through=day, **{"from": first})
        shift = dict(action="hours", role="coach", person=5, revision=1, hours=[10, 18]*7)
        team = post("/staff", shift, owner)["members"]

        def price(revision, fee, rule=None):
            request = dict(actor="owner", action="reprice" if rule else "add", run=player.run, key=str(uuid4()),
                           revision=revision, band=dict(band, price=220000-fee, coach=fee))
            if rule:
                request["id"] = rule
            return post("/tariffs", request, owner)

        rule = price(1, 80000)["history"][0]["id"]
        book = command("book", coachId=5, **choice(player.read("player"), first, "15:00", 2, True))
        paid = player.write("player", command("pay", player.write("player", book), provider="local"))
        fee = 50000 if version == 3 else 62500
        price(2, fee, rule)
        move = command("move", paid, coachId=6, **choice(player.read("player"), day, "16:00", 2, True))
        receipt = player.post("player", move)["result"]
        history = price(3, 120000, rule)["history"]
        fallback = command("book", coachId=5, **choice(player.read("player"), day, "12:00", 1, True))
        # The price belongs to version 1 while the latest receipt proves payment at version 2.
        second = player.write("player", fallback)
        player.write("player", command("pay", second, provider="local"))
        calendars = [post("", dict(actor="coach"), login(i))["calendar"]["bookings"] for i in (4, 5)]
        require(all(len(items) == 1 for items in calendars), "Expected one lesson for each coach")
        result.update(codes=codes, move=move, receipt=receipt, owner=owner, team=team, fee=fee, day=day,
                      history=history, calendars=calendars)

    with patch.object(launcher, "ROOT", old):
        run(source, clean, prepare, version=version)
        change_group(source, clean, result["codes"])
    return result


def verify(folder, clean, expected, other, *, ready, request_id):
    commands = []

    def check(port, key):
        api = Club(port, key)
        codes = expected["codes"]
        post, login = staff_client(api, codes)
        owner = login(0)
        query = dict(actor="owner", action="read", day=expected["day"])
        post("/staff", dict(action="current"), expected["owner"], 403)
        post("/staff", dict(action="login", code=other["codes"][0]), expected=403)
        require(login(4)["roles"] == ["coach", "finance"], "Lost linked assignments")
        coach, peer = profile(post, codes[4]), login(5)
        check_roster(expected["team"], post("/staff", dict(action="team"), owner)["members"])
        personal = [post("", dict(actor="coach"), who)["calendar"]["bookings"] for who in (coach, peer)]
        require(personal == expected["calendars"], "Coach schedule changed")
        api.read("player")
        require(api.post("player", expected["move"], lookup=True)["result"] == expected["receipt"],
                "Lost original transfer receipt")
        require(api.post("player", other["move"], lookup=True)["result"] is None, "Other club receipt")
        tariff = post("/tariffs", dict(actor="owner", action="read", run=api.run), owner)
        require(tariff["history"] == expected["history"], "Tariff history changed")
        statement = dict(query, action="statement", **{"from": expected["day"]})
        if not ready:
            require(post("/coach-pay", statement, owner, 409)["error"] == "upgrade_required", "Unexpected report")
            require(post("/coach-pay", query, owner, 409)["error"] == "upgrade_required", "Unexpected schema")
            return
        post("/coach-pay", query, coach, 403)
        post("/coach-pay", query, other["owner"], 403)
        for foreign in (other["owner"], coach, login(2), login(7)):
            require(post("/coach-pay", statement, foreign, 403) == {"error": "denied"}, "Statement leaked")
        data = post("/coach-pay", query, owner)
        require(data["revision"] == 0 and not data["history"] and data["preview"]["recorded"] == 0,
                "Pre-existing rules or postings")
        base, moved = data["preview"]["rows"]
        require(moved["id"] == expected["receipt"]["id"] and moved["payment"] == "paid"
                and moved["coachId"] == 6 and moved["tariffRevision"] == 3 and moved["quoteVersion"] == 3
                and moved["estimate"]["fee"] == expected["fee"] and base["estimate"]["fee"] == 80000
                and base["payment"] == "paid" and base["quoteVersion"] == 1 and base["version"] == 2,
                "Wrong historical split")
        change = {"actor": "owner", "action": "set", "revision": 0, "from": data["day"], "run": data["run"],
                  "key": request_id, "terms": dict(lesson=dict(kind="percent", value=5000), trigger="paid",
                                                    cancellation=dict(kind="fixed", value=15300))}
        require(post("/coach-pay", change, owner)["saved"] == 1, "Rule on updated copy")
        after = post("/coach-pay", query, owner)["preview"]
        require(after["total"] == 40000 + expected["fee"] // 2 and after["recorded"] == 0, "Wrong upgraded preview")
        # A journal is a scoped list. An unrelated ID must return an empty list.
        journal = dict(actor="owner", action="journal", entry=other["receipt"]["id"])
        require(post("/coach-pay", journal, owner) == dict(run=data["run"], journal=[]), "Foreign journal")
        cancelled = api.write("player", command("cancel", find(api.read("player"), expected["receipt"])))
        record = dict(query, action="record", entry=moved["id"], run=data["run"], key=str(uuid4()),
                      revision=1, version=cancelled["version"], sequence=0, amount=15300)
        post("/coach-pay", dict(record, entry=journal["entry"]), owner, 403)
        require(post("/coach-pay", record, owner)["saved"] == 1, "Missing first posting")
        actual, = post("/coach-pay", dict(journal, entry=moved["id"]), owner)["journal"]
        require(actual["amount"] == 15300 and actual["fee"] == expected["fee"] and actual["quoteVersion"] == 3,
                "Journal lost original split")
        require(not post("/coach-pay", journal, owner)["journal"], "Foreign journal after posting")
        report = post("/coach-pay", statement, owner)["report"]
        first, second = report["rows"]
        require(first["fee"] == 80000 and first["recorded"] is None and second["fee"] == expected["fee"]
                and second["recorded"] == 15300 and second["number"] == moved["number"]
                and report["total"]["posted"] == report["total"]["unposted"] == 1
                and report["total"]["recorded"] == 15300, "Statement mixed two clubs or ignored a transfer")
        selected = post("/coach-pay", dict(statement, coachId=6), owner)["report"]
        require(selected["rows"] == [second] and len(selected["csv"].splitlines()) == 2
                and f';{expected["fee"]};' in selected["csv"] and f';{other["fee"]};' not in selected["csv"],
                "Unexpected coach fee in filtered CSV")
        commands.extend((change, record))
        print(f"Coach statement {expected['version']}: owner only, two clubs and historical CSV OK.")

    run(folder, clean, check)
    return commands


def refused_copy(root, version, detail):
    before = snapshot(root)
    refused = root.parent / "refused"
    try:
        upgrade(root, refused, pay_format=version)
    except CoachCopyRefused as error:
        require(detail in str(error), "Unexpected reason for refusal")
        require(not refused.exists() and not list(root.parent.glob(".migo-copy-*")), "Partial second copy")
        require(snapshot(root) == before, "Refusal changed the copy")
    else:
        raise AssertionError("Unexpected upgrade")


def incomplete_quotes(source, clean, version):
    # Damage a new disposable duplicate for each case. The real source remains stopped.
    for cause, change, row in (
        ("tariff", b"tariff_revision=NULL", b"action='move'"),
        ("version", b"snapshot=snapshot-'version'", b"action='move'"),
        ("wrong_version", b"snapshot=snapshot || jsonb_build_object('version',version-1)", b"action='move'"),
        ("status", b"snapshot=snapshot-'status'", b"action='move'"),
        ("earlier_quote", b"snapshot=snapshot-'version'", b"action='book' AND snapshot->>'court'='1'"),
    ):
        with TemporaryDirectory(prefix="incomplete-", dir=source.parent) as temp:
            broken = Path(temp) / "legacy"
            shutil.copytree(source, broken)
            sql = (b"WITH omitted AS (UPDATE club.receipt SET " + change +
                   b" WHERE " + row + b" RETURNING entry_id) SELECT count(*) AS missing_quote FROM omitted;\n\n")
            result = subprocess.run(["postgres", "--single", "-D", broken / "data", "-j", "postgres"],
                                    input=sql, cwd=broken, env=clean, capture_output=True, timeout=30, check=True)
            require(b'missing_quote = "1"' in result.stdout, "Missing incomplete fixture")
            refused_copy(broken, version, "historical coach quote")
            print(f"Incomplete quote {version} {cause}: stopped before publication, no partial copy.")


def check(old):
    clean = launcher.clean_environment()
    with TemporaryDirectory(prefix="migo-coach-copy-") as temp:
        base = Path(temp).resolve()
        one, two = base / "one", base / "two"
        left = original(old, clean, one, 3)
        right = original(old, clean, two, 5)
        before = [snapshot(one), snapshot(two)]
        request_id = str(uuid4())
        for source, own, other in ((one, left, right), (two, right, left)):
            target = base / (source.name + "-updated")
            version = own["version"]
            incomplete_quotes(source, clean, version)
            require(upgrade(source, target, pay_format=version) == version, "Format changed")
            require(reopen(source) == reopen(target), "Saved configuration changed")
            verify(target, clean, own, other, ready=True, request_id=request_id)
            refused_copy(target, version, "without coach pay")
            rollback = base / (source.name + "-rollback")
            shutil.copytree(source, rollback)
            verify(rollback, clean, own, other, ready=False, request_id=request_id)
            print(f"Coach pay copy {version}: linked roles, schedules, tariff, original move, same key, repeat and rollback OK.")
        require([snapshot(one), snapshot(two)] == before, "Stopped source changed")
        print("Two original PG18 directories unchanged, all files compared.")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__, allow_abbrev=False)
    parser.add_argument("--old-root", type=Path, required=True)
    check(parser.parse_args().old_root.resolve(strict=True))
