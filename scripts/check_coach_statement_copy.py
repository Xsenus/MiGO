"""Refresh just the reading function on disposable copies with existing postings."""
import argparse
from datetime import date, timedelta
from pathlib import Path
import re
import shutil
from tempfile import TemporaryDirectory
import time
from uuid import uuid4

import run_local_club as launcher
from check_club_staff import staff_client
from check_club_state import check_roster
from check_club_upgrade import profile, snapshot
from check_coach_statement import check as check_limit, ledger, offline
from check_coach_upgrade import original, run, verify
from check_local_club import Club, find, require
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


def check_assignment(post, login, owner, own):
    # Two distinct owners change only the linked coach assignment. The other
    # role and its current session must be unaffected by either action.
    code = own["codes"][4]
    finance = post("/staff", dict(action="login", assignment="finance", code=code))
    change = dict(action="access", person=5, role="coach", revision=1, enabled=False)
    paused = post("/staff", change, owner)["members"]

    def team(enabled, revision):
        return [dict(m, enabled=enabled, revision=revision) if m["person"] == 5 and m["role"] == "coach"
                else m for m in own["team"]]

    check_roster(team(False, 2), paused)
    post("/staff", dict(action="login", assignment="coach", code=code), expected=403)
    post("/staff", dict(action="current"), finance)
    second = login(1)
    post("/staff", change, second, 409)
    post("/staff", dict(change, enabled=True, revision=2), second)
    post("/staff", dict(action="current"), finance)
    restored = post("/staff", dict(action="team"), owner)["members"]
    check_roster(team(True, 3), restored)
    own["team"] = restored


def policy_pages(post, owners, own, create):
    # Keep the original day under rule 1. Later personal changes exercise the
    # page edges without changing the historical basis for the posting.
    query = dict(actor="owner", action="read", day=own["day"])
    tomorrow = (date.fromisoformat(own["day"])+timedelta(days=1)).isoformat()
    authors = {m["person"]: m["name"] for m in own["team"] if m["role"] == "owner"}
    first, second = owners
    if create:
        run_id = post("/coach-pay", query, first)["run"]
        for revision in range(2, 26):
            command = dict(actor="owner", action="set", revision=revision-1, run=run_id, key=str(uuid4()),
                           coachId=5, terms=dict(lesson=dict(kind="fixed", value=10000+revision)),
                           **{"from": tomorrow})
            require(post("/coach-pay", command, owners[revision % 2])["saved"] == revision, "Missing rule")
    current = post("/coach-pay", query, first)
    require(current["revision"] == 25 and [r["revision"] for r in current["effective"]] == [1],
            "A later change altered the historical policy")
    page = current
    rows = []
    for expected in (12, 12, 1):
        require(len(page["history"]) == expected, "Wrong policy page size")
        rows.extend(page["history"])
        page = post("/coach-pay", dict(query, before=rows[-1]["revision"]), second)
        require(all(page[field] == current[field] for field in ("run", "revision", "effective", "preview")),
                "Reading older policies changed the selected day")
    require(not page["history"] and [row["revision"] for row in rows] == list(range(25, 0, -1)),
            "Missing or duplicate policy revision")
    for row in rows[:-1]:
        number = row["revision"]
        require(row["author"] == authors[1 + number % 2] and row["coachId"] == 5 and row["from"] == tomorrow
                and row["terms"] == dict(lesson=dict(kind="fixed", value=10000+number),
                                         trigger="paid_attended", cancellation=None, noShow=None),
                "Wrong personal policy, author or effective date")
    require(rows[-1]["author"] == authors[1] and rows[-1]["coachId"] is None
            and rows[-1]["from"] == own["day"] and rows[-1]["terms"] == current["effective"][0]["terms"],
            "Lost original general policy")
    future = post("/coach-pay", dict(query, day=tomorrow), first)["effective"]
    require({r["coachId"]: r["revision"] for r in future} == {5: 25, None: 1}, "Lost planned policy")
    return rows, current["preview"], future


def posting(number):
    # The initial correction and the final one agree, but a void and a second
    # owner in between must survive even if the statement total is unchanged.
    if number == 1:
        return 0, 15300, "cancelled"
    if number == 13:
        return 1, 0, "void"
    return number % 2, 12500 if number in (2, 25) else 12000 + number, "rate_error"


def journal_pages(post, owners, own, query, rule, run_id):
    authors = {m["person"]: m["name"] for m in own["team"] if m["role"] == "owner"}
    require(set(authors) == {1, 2} and len(set(authors.values())) == 2, "Fixture must distinguish the two owners")
    entries = []
    for page, size in enumerate((12, 12, 1, 0)):
        request = dict(query, before=entries[-1]["sequence"]) if entries else query
        result = post("/coach-pay", request, owners[page % 2])
        require(result["run"] == run_id, "Journal page belongs to a different run")
        rows = result["journal"]
        require(len(rows) == size, "Incomplete journal page")
        entries.extend(rows)
    previous = 0
    for number, row in enumerate(reversed(entries), 1):
        actor, amount, reason = posting(number)
        require(row["sequence"] == number and row["amount"] == amount and row["delta"] == amount-previous
                and row["author"] == authors[1+actor] and row["reason"] == reason,
                "Missing, duplicate or incorrect posting")
        require(row["fee"] == own["fee"] and row["quoteVersion"] == 3 and row["ruleRevision"] == 1
                and row["version"] == own["receipt"]["version"]+1 and row["personalCoach"] is None
                and row["terms"] == rule["terms"] and row["from"] == own["day"], "Posting basis changed")
        previous = amount
    return entries


def check_calendars(own, calendars, player):
    # Anchor both calendars to the old installation, before either the
    # cancellation or the access change. Two equally empty snapshots can agree.
    (kept,), (moved,) = own["calendars"]
    receipt = own["receipt"]
    require(kept["coachId"] == 5 and kept["version"] == 2 and kept["status"] == "confirmed"
            and kept["id"] != receipt["id"], "Missing original paid lesson")
    require(moved["coachId"] == 6 and moved["status"] == "confirmed"
            and all(moved[k] == receipt[k] for k in ("id", "number", "version")), "Missing original transfer")
    version = moved["version"] + 1
    require(calendars == [[kept], [dict(moved, version=version, status="cancelled")]],
            "Lost, duplicated or changed coach lesson")
    cancelled = find(player, dict(receipt, version=version))
    require(cancelled["coachId"] == 6 and cancelled["status"] == "cancelled"
            and cancelled["payment"] == "refunded", "Cancelled lesson and refund disagree")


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
        owners = owner, login(1)
        if correct:
            latest = post("/coach-pay", history, owner)
            first, = latest["journal"]
            observed["corrections"] = []
            for number in range(2, 26):
                actor, amount, reason = posting(number)
                change = dict(actor="owner", action="correct", entry=entry, key=str(uuid4()), day=own["day"],
                              run=latest["run"], version=first["version"], revision=1, sequence=number-1,
                              amount=amount, reason=reason)
                require(post("/coach-pay", change, owners[actor])["saved"] == number, "Missing correction")
                observed["corrections"].append(change)
            # Retry the latest correction before adding any future policies or restarting.
            before_retry = post("/coach-pay", history, owner)
            require(before_retry["run"] == latest["run"] and before_retry["journal"][0]["sequence"] == 25,
                    "Missing final correction")
            require(post("/coach-pay", change, owners[actor])["saved"] == 25, "Immediate retry changed receipt")
            require(post("/coach-pay", history, owner) == before_retry, "Immediate retry changed journal")
            check_assignment(post, login, owner, own)
            # The local worker confirms a requested refund independently. Compare
            # two settled states, not a pending request against a later confirmation.
            deadline = time.monotonic() + 10
            cancelled = dict(own["receipt"], version=first["version"])
            while find(api.read("player"), cancelled)["payment"] != "refunded":
                require(time.monotonic() < deadline, "Missing test refund before snapshot")
                time.sleep(0.2)
        policies = policy_pages(post, owners, own, correct)
        if replay:
            current = post("/coach-pay", history, owner)["run"]
            for original, number in zip(replay, (1, *range(1, 26)), strict=True):
                actor = posting(number)[0]
                require(post("/coach-pay", original, owners[actor], 409) == {"error": "reset"}, "Accepted old run")
                again = dict(original, run=current)
                require(post("/coach-pay", again, owners[1-actor], 409) == {"error": "stale"}, "Wrong owner replay")
                require(post("/coach-pay", again, owners[actor])["saved"] == number, "Changed replay result")
                if again["action"] == "set":
                    changed = dict(again, terms=dict(again["terms"], trigger="paid_attended"))
                else:
                    changed = dict(again, amount=again["amount"]+1)
                require(post("/coach-pay", changed, owners[actor], 400) == {"error": "invalid"}, "Changed replay accepted")
        statement = post("/coach-pay", query, owner)
        report = statement["report"]
        require(report["total"] == dict(posted=1, unposted=1, voided=0, original=15300, delta=-2800, recorded=12500),
                "Changed journal or duplicate posting")
        selected = post("/coach-pay", dict(query, coachId=6), owner)["report"]
        line, = selected["rows"]
        require(line["fee"] == own["fee"] and line["sequence"] == 25 and line["ruleRevision"] == 1
                and f';{other["fee"]};' not in selected["csv"], "Cross-club fee")
        journal = journal_pages(post, owners, own, history, policies[0][-1], statement["run"])
        require(sum(row["delta"] for row in journal) == line["recorded"]
                and selected["csv"].splitlines()[-1].endswith(";1;25;15300;-2800;12500"),
                "Journal and statement disagree")
        calendars = [post("", dict(actor="coach"), who)["calendar"]["bookings"]
                     for who in (profile(post, own["codes"][4]), login(5))]
        check_calendars(own, calendars, api.read("player"))
        observed.update(owner=owner, data=(report, selected, journal, policies, calendars))

    run(folder, clean, inspect)
    return observed


def history(folder, clean):
    # This fixture starts with coach pay installed. No column is added by the
    # statement upgrade. Compare all fields, including authors and timestamps.
    keys = {
        "staff_event": "tenant,venue,actor,staff_id,revision",
        "shift_event": "tenant,venue,staff_id,revision",
        "tariff_log": "tenant,venue,revision",
        "entry": "tenant,venue,id",
        "receipt": "tenant,venue,actor,staff_id,request_id",
        "payment_order": "tenant,venue,id",
        "payment_event": "provider,environment,merchant,event_id",
        "payment_issue": "tenant,venue,order_id,event_id,reason",
        "refund_part": "tenant,venue,request_id",
        "refund_event": "tenant,venue,provider,event_id",
        "refund_ack": "tenant,venue,entry_id",
        "payment_evidence": "tenant,venue,kind,entry_id,item_id,request_id",
    }
    # The view uses the club scope. Empty tables must still return a digest.
    sql = """BEGIN READ ONLY;
    SET LOCAL TIME ZONE 'UTC';
    SELECT set_config('club.tenant','1',true),set_config('club.venue','1',true);
    """
    for name, order in keys.items():
        sql += f"""SELECT '{name}:'||count(*)||':'||encode(sha256(convert_to(
            coalesce(jsonb_agg(t ORDER BY {order}),'[]'::jsonb)::text,'UTF8')),'hex') AS history_digest
            FROM club.{name} t;
        """
    output = offline(folder, clean, (sql+"COMMIT;").encode("ascii"))
    rows = re.findall(rb'history_digest = "([a-z_]+):([0-9]+):([a-f0-9]{64})"', output)
    require([name.decode() for name, _, _ in rows] == list(keys), "Incomplete history comparison")
    saved = {name.decode(): (int(count), digest) for name, count, digest in rows}
    for name in ("staff_event", "shift_event", "tariff_log", "entry", "receipt",
                 "payment_order", "payment_event", "payment_evidence"):
        require(saved[name][0] > 0, f"Empty {name} fixture")
    require(saved["staff_event"][0] == 2 and saved["shift_event"][0] == 1, "Unexpected staff history")
    require(all(saved[name][0] == 1 for name in ("refund_part", "refund_event", "refund_ack")),
            "Missing or duplicate test refund")
    return saved


def compare(saved, current, step):
    changed = {name:(saved[name][0],current[name][0]) for name in saved if saved[name] != current[name]}
    require(not changed, f"Operational history changed {step}: {changed}")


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
            commands.extend(before["corrections"])
            saved = ledger(source, clean, count=25, policies=25)
            records = history(source, clean)
            files = snapshot(source)
            target = base / (source.name + "-updated")
            require(upgrade(source, target, statement_format=version) == version, "Format change")
            require(reopen(target) == reopen(source), "Settings changed")
            require(ledger(target, clean, count=25, policies=25) == saved, "Updated copy changed stored rules or postings")
            compare(records, history(target, clean), "after update")
            after = contents(target, clean, own, other, previous=before["owner"], replay=commands)
            require(before["data"] == after["data"], "Changed statement, schedule, rules or journal")
            require(ledger(target, clean, count=25, policies=25) == saved,
                    "First restart or replay changed stored rules or postings")
            compare(records, history(target, clean), "after first start")
            again = contents(target, clean, own, other, previous=after["owner"], replay=commands)
            require(again["data"] == before["data"], "Restart changed journal")
            require(ledger(target, clean, count=25, policies=25) == saved, "Restart or replay changed stored rules or postings")
            print(f"Coach statement copy {version}: 25 rules and 25 postings, authors, deltas and replays OK.")
            compare(records, history(target, clean), "after second start")
            print(f"Staff history {version}: assignment, shifts, both calendars, receipts and payment records retained.")
            refuse(target, version)
            duplicate = base / (source.name + "-unknown")
            shutil.copytree(source, duplicate)
            offline(duplicate, clean, b"ALTER FUNCTION club.coach_lessons(int,int,timestamptz) STABLE;")
            refuse(duplicate, version)
            offline(duplicate, clean, b"ALTER FUNCTION club.coach_lessons(int,int,timestamptz) VOLATILE;"
                                      b"ALTER TABLE club.coach_accrual NO FORCE ROW LEVEL SECURITY;")
            refuse(duplicate, version)
            check_payment(target, clean, own)
            changed = history(target, clean)
            require([name for name in records if records[name] != changed[name]] == ["receipt"],
                    "Receipt control did not isolate the changed table")
            require(snapshot(source) == files, "Source changed")
            print(f"Coach statement copy {version}: history, correction, access, CSV, restart and refusals OK.")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__, allow_abbrev=False)
    parser.add_argument("--old-root", type=Path, required=True)
    old = parser.parse_args().old_root.resolve(strict=True)
    check_limit(old)
    check(old)
