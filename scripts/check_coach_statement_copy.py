"""Refresh just the reading function on disposable copies with existing postings."""
import argparse
from datetime import date, timedelta
from pathlib import Path
import shutil
from tempfile import TemporaryDirectory
from uuid import uuid4

import run_local_club as launcher
from check_club_staff import staff_client
from check_club_state import check_roster
from check_club_upgrade import snapshot
from check_coach_statement import check as check_limit, ledger, offline
from check_coach_upgrade import original, run, verify
from check_local_club import Club, require
from club_state import reopen
from upgrade_local_club import CoachCopyRefused, upgrade


def refuse(folder, version):
    before = snapshot(folder)
    dest = folder.parent / "refused"
    try:
        upgrade(folder, dest, statement_format=version)
    except CoachCopyRefused as error:
        require("earlier coach projection" in str(error), "Unexpected reason for refusal")
        require(not dest.exists() and not list(folder.parent.glob(".migo-copy-*")), "Partial publication")
        require(before == snapshot(folder), "Refused source changed")
    else:
        raise AssertionError("Unexpected second publication")


def contents(folder, clean, own, other, *, correct=False, previous=None, replay=()):
    observed = {}

    def inspect(port, key):
        api = Club(port, key)
        post, login = staff_client(api, own["codes"])
        owner = login(0)
        check_roster(own["team"], post("/staff", dict(action="team"), owner)["members"])
        require(login(4)["roles"] == ["coach", "finance"], "Lost linked roles")
        query = {"actor": "owner", "action": "statement", "day": own["day"], "from": own["day"]}
        if previous:
            post("/coach-pay", query, previous, 403)
        for who in (other["owner"], login(2), login(5), login(7)):
            require(post("/coach-pay", query, who, 403) == {"error": "denied"}, "Statement role or club")
        entry = own["receipt"]["id"]
        history = dict(actor="owner", action="journal", entry=entry)
        if correct:
            latest = post("/coach-pay", history, owner)
            first, = latest["journal"]
            change = dict(actor="owner", action="correct", entry=entry, key=str(uuid4()), day=own["day"],
                          run=latest["run"], version=first["version"], revision=1, sequence=1, amount=12500,
                          reason="rate_error")
            require(post("/coach-pay", change, owner)["saved"] == 2, "Missing correction")
            observed["correction"] = change
        if replay:
            current = post("/coach-pay", history, owner)["run"]
            for original, number in zip(replay, (1, 1, 2), strict=True):
                require(post("/coach-pay", original, owner, 409) == {"error": "reset"}, "Accepted old run")
                again = dict(original, run=current)
                require(post("/coach-pay", again, owner)["saved"] == number, "Changed replay result")
                if again["action"] == "set":
                    changed = dict(again, terms=dict(again["terms"], trigger="paid_attended"))
                else:
                    changed = dict(again, amount=again["amount"]+1)
                require(post("/coach-pay", changed, owner, 400) == {"error": "invalid"}, "Changed replay accepted")
        report = post("/coach-pay", query, owner)["report"]
        require(report["total"] == dict(posted=1, unposted=1, voided=0, original=15300, delta=-2800, recorded=12500),
                "Changed journal or duplicate posting")
        selected = post("/coach-pay", dict(query, coachId=6), owner)["report"]
        line, = selected["rows"]
        require(line["fee"] == own["fee"] and line["sequence"] == 2 and line["ruleRevision"] == 1
                and f';{other["fee"]};' not in selected["csv"], "Cross-club fee")
        journal = post("/coach-pay", history, owner)["journal"]
        require(len(journal) == 2 and journal[0]["amount"] == 12500 and journal[1]["amount"] == 15300,
                "Incomplete history")
        rules = post("/coach-pay", dict(actor="owner", action="read", day=own["day"]), owner)
        require(rules["revision"] == 1 and len(rules["history"]) == 1, "Changed policy")
        observed.update(owner=owner, data=(report, selected, journal, rules["history"], rules["preview"]))

    run(folder, clean, inspect)
    return observed


def check_payment(folder, clean, own):
    # The control above matched both payments. Change only the paid receipt of
    # coach 5 in this disposable copy. The order and evidence retain their key.
    sql = b"""BEGIN;
    SELECT set_config('club.tenant','1',true),set_config('club.venue','1',true),set_config('club.actor','player',true);
    WITH changed AS (
        UPDATE club.receipt r SET request_id=gen_random_uuid()
        FROM club.entry e WHERE (r.tenant,r.venue,r.entry_id)=(e.tenant,e.venue,e.id)
        AND e.tenant=1 AND e.venue=1 AND e.coach_id=5 AND e.payment='paid' AND r.action='pay'
        RETURNING r.version
    ) SELECT count(*) AS mismatch FROM changed;
    COMMIT;"""
    require(b'mismatch = "1"' in offline(folder, clean, sql), "Expected one changed receipt")

    def verify_payment(port, key):
        post, login = staff_client(Club(port, key), own["codes"])
        owner = login(0)
        query = {"actor": "owner", "action": "statement", "day": own["day"], "from": own["day"]}
        for body in (query, dict(query, coachId=6)):
            require(post("/coach-pay", body, owner, 409) == {"error": "inconsistent"}, "Partial payment report")
        day = (date.fromisoformat(own["day"])+timedelta(days=1)).isoformat()
        report = post("/coach-pay", dict(query, day=day, **{"from": day}), owner)["report"]
        require(report["rows"] == [] and len(report["csv"].splitlines()) == 1, "Unrelated date unavailable")
        print(f"Coach statement {own['version']}: payment mismatch refused before coach filter, other day OK.")

    run(folder, clean, verify_payment)


def check(old):
    clean = launcher.clean_environment()
    with TemporaryDirectory(prefix="migo-statement-copy-") as temp:
        base = Path(temp).resolve()
        one, two = base / "one", base / "two"
        left, right = original(old, clean, one, 3), original(old, clean, two, 5)
        for source, own, other in ((one, left, right), (two, right, left)):
            version = own["version"]
            # Use the new API against the old projection to establish a comparison.
            commands = verify(source, clean, own, other, ready=True, request_id=str(uuid4()))
            before = contents(source, clean, own, other, correct=True)
            commands.append(before["correction"])
            saved = ledger(source, clean)
            files = snapshot(source)
            target = base / (source.name + "-updated")
            require(upgrade(source, target, statement_format=version) == version, "Format change")
            require(reopen(target) == reopen(source), "Settings changed")
            require(ledger(target, clean) == saved, "Updated copy changed stored rules or postings")
            after = contents(target, clean, own, other, previous=before["owner"], replay=commands)
            require(before["data"] == after["data"], "Changed statement, schedule, rules or journal")
            again = contents(target, clean, own, other, previous=after["owner"], replay=commands)
            require(again["data"] == before["data"], "Restart changed journal")
            require(ledger(target, clean) == saved, "Restart or replay changed stored rules or postings")
            print(f"Coach statement copy {version}: complete rows, rule, posting and correction replays OK.")
            refuse(target, version)
            duplicate = base / (source.name + "-unknown")
            shutil.copytree(source, duplicate)
            offline(duplicate, clean, b"ALTER FUNCTION club.coach_lessons(int,int,timestamptz) STABLE;")
            refuse(duplicate, version)
            offline(duplicate, clean, b"ALTER FUNCTION club.coach_lessons(int,int,timestamptz) VOLATILE;"
                                      b"ALTER TABLE club.coach_accrual NO FORCE ROW LEVEL SECURITY;")
            refuse(duplicate, version)
            check_payment(target, clean, own)
            require(snapshot(source) == files, "Source changed")
            print(f"Coach statement copy {version}: history, correction, access, CSV, restart and refusals OK.")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__, allow_abbrev=False)
    parser.add_argument("--old-root", type=Path, required=True)
    old = parser.parse_args().old_root.resolve(strict=True)
    check_limit(old)
    check(old)
