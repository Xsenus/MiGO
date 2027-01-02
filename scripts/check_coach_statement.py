"""Exercise 500 and 501 lessons across dates in a new temporary staff club only."""
import argparse
from datetime import date, timedelta
import json
from pathlib import Path
import re
import subprocess
import sys
from tempfile import TemporaryDirectory
from time import monotonic
from unittest.mock import patch
from uuid import uuid4

import run_local_club as launcher
from check_club_staff import staff_client
from check_club_upgrade import credentials, snapshot
from check_coach_upgrade import run
from check_local_club import Club, require


def offline(folder, clean, sql):
    result = subprocess.run(["postgres", "--single", "-D", folder / "data", "-j", "postgres"],
                            input=sql+b"\n\n", cwd=folder, env=clean, capture_output=True, timeout=30, check=True)
    require(b"ERROR:" not in result.stderr, "Temporary fixture failed")
    return result.stdout


def ledger(folder, clean, count=2, *, policies=1):
    # The API intentionally omits request IDs and replay fingerprints. Check all
    # stored columns in these disposable fixtures, without printing rows.
    sql = b"""BEGIN READ ONLY;
    SET LOCAL TIME ZONE 'UTC';
    SELECT count(*) AS rules,
        encode(sha256(convert_to(jsonb_agg(p ORDER BY tenant,venue,revision)::text,'UTF8')),'hex') AS policies
        FROM club.coach_policy p;
    SELECT count(*) AS entries,
        encode(sha256(convert_to(jsonb_agg(a ORDER BY tenant,venue,entry_id,sequence)::text,'UTF8')),'hex') AS postings
        FROM club.coach_accrual a;
    COMMIT;"""
    output = offline(folder, clean, sql)
    require(re.findall(rb'rules = "([0-9]+)"', output) == [str(policies).encode("ascii")], "Rule count")
    require(re.findall(rb'entries = "([0-9]+)"', output) == [str(count).encode("ascii")], "Posting count")
    rows = re.findall(rb'(policies|postings) = "([0-9a-f]{64})"', output)
    require([name for name, _ in rows] == [b"policies", b"postings"], "Incomplete ledger fixture")
    return dict(rows)


def check_original(folder, clean, codes, first, rule_key, *, browser):
    # Only the 500-lesson fixture created below. Change one original on the
    # first day by one kopeck without touching its later, valid correction.
    before = ledger(folder, clean, 1000)
    changed = offline(folder, clean, b"""BEGIN;
        WITH edited AS (
            UPDATE club.coach_accrual SET amount=15301
            WHERE tenant=1 AND venue=1 AND sequence=1 AND amount=15300 AND entry_id=(
                SELECT id FROM club.entry WHERE tenant=1 AND venue=1 AND coach_id=6 AND status='cancelled'
                ORDER BY starts,id LIMIT 1
            ) RETURNING entry_id
        ) SELECT entry_id::text AS changed FROM edited;
        COMMIT;""")
    entry, = re.findall(rb'changed = "([0-9a-f-]{36})"', changed)
    altered = ledger(folder, clean, 1000)
    require(before != altered, "Missing wrong initial posting")

    def reject(port, key):
        post, login = staff_client(Club(port, key), codes)
        owner = login(0)
        route = "/coach-pay"
        day = first.isoformat()
        other = (first+timedelta(days=1)).isoformat()
        read = dict(actor="owner", action="read", day=day)
        statement = dict(read, action="statement", **{"from": day})
        history = dict(actor="owner", action="journal", entry=entry.decode("ascii"))
        journal = post(route, history, owner)
        require([row["amount"] for row in journal["journal"]] == [12500, 15301],
                "The corrected amount concealed the broken original in the journal")
        correction = dict(read, action="correct", run=journal["run"], entry=history["entry"],
                          revision=1, version=2, sequence=2, key=str(uuid4()), amount=12501, reason="rate_error")
        for body in (read, statement, dict(statement, coachId=5), correction):
            require(post(route, body, owner, 409) == {"error": "inconsistent"},
                    "Wrong original amount reached the preview, export or correction")
        require(post(route, history, owner) == journal, "Rejected command changed the journal")
        valid = post(route, dict(statement, day=other, **{"from": other}), owner)["report"]
        require(valid["total"]["recorded"] == 3125000, "Intact statement lost")
        if browser:
            web = launcher.port()
            url = f"http://{launcher.HOST}:{web}/club/staff"
            with launcher.web_server(clean, "staff", False, key, port, web, url):
                # The synthetic rule key and owner login stay on stdin. No API or database credentials.
                subprocess.run(["node", "tests/club-web/stand/coach-day.mjs"], cwd=launcher.ROOT, env=clean,
                               input=json.dumps(dict(web=web, owner=codes[0], bad=day, good=other, ruleKey=rule_key)),
                               text=True, encoding="utf-8", check=True)

    run(folder, clean, reject)
    require(ledger(folder, clean, 1000) == altered, "Rejected operation wrote to the ledger")
    offline(folder, clean, b"""UPDATE club.coach_accrual SET amount=15300
        WHERE tenant=1 AND venue=1 AND sequence=1 AND amount=15301;""")
    require(ledger(folder, clean, 1000) == before, "Original synthetic fixture not restored")
    print("Coach original: one kopeck behind a correction refused before filtering, preview and write blocked, "
          "journal, intact day and 1000 postings checked.")


def check(old_root=None, *, browser=False):
    clean = launcher.clean_environment()
    if browser:
        for name in ("NODE_PATH", "NODE_OPTIONS", "DEBUG", "PWDEBUG"):
            clean.pop(name, None)
    with TemporaryDirectory(prefix="migo-statement-") as temp:
        folder = Path(temp).resolve() / "club"
        with patch.object(launcher, "ROOT", old_root or launcher.ROOT):
            run(folder, clean, lambda port, key: None, version=3)
        codes = credentials(folder.with_suffix(".txt"))
        # Cancelled lessons release the court. Each still needs separate, matching
        # book and cancel receipts. Keep the seed apart from the active calendar.
        sql = b"""BEGIN;
        SELECT set_config('club.tenant','1',true),set_config('club.venue','1',true),set_config('club.actor','guest',true);
        WITH params AS (
            SELECT (clock_timestamp() AT TIME ZONE 'Asia/Novosibirsk')::date-10 AS first_day
        ), inserted AS (
            INSERT INTO club.entry(tenant,venue,id,customer,court,coach,coach_id,starts,ends,price,status,payment,version)
            SELECT 1,1,gen_random_uuid(),'guest',1,true,5+i%2,slot,slot+interval '1 hour',200000,'cancelled','unpaid',2
            FROM params CROSS JOIN generate_series(0,500) n(i)
            CROSS JOIN LATERAL (SELECT (first_day+i/250+time '10:00') AT TIME ZONE 'Asia/Novosibirsk' AS slot) s
            RETURNING *
        ), receipts AS (
            INSERT INTO club.receipt(tenant,venue,actor,staff_id,request_id,fingerprint,action,entry_id,version,
                                     snapshot,tariff_revision)
            SELECT 1,1,'guest',0,gen_random_uuid(),decode(repeat('00',32),'hex'),a.action,e.id,a.version,
                to_jsonb(e)||jsonb_build_object('status',a.status,'version',a.version),a.tariff
            FROM inserted e CROSS JOIN (VALUES('book',1,'confirmed',1),('cancel',2,'cancelled',NULL))
                AS a(action,version,status,tariff)
            RETURNING version
        ) SELECT count(*) AS inserted_receipts, (SELECT first_day::text FROM params) AS fixture_day FROM receipts;
        INSERT INTO club.coach_policy(tenant,venue,revision,actor,staff_id,author,request_id,fingerprint,effective,terms)
        SELECT 1,1,1,'owner',1,'Test',gen_random_uuid(),decode(repeat('00',32),'hex'),
            min(starts AT TIME ZONE 'Asia/Novosibirsk')::date,
            '{"Lesson":{"Kind":"fixed","Value":30000},"Cancellation":{"Kind":"fixed","Value":15300}}'::jsonb
        FROM club.entry WHERE tenant=1 AND venue=1 AND status='cancelled' AND coach
        RETURNING request_id::text AS coach_rule_key;
        WITH seeded AS (
            INSERT INTO club.coach_accrual(tenant,venue,entry_id,sequence,actor,staff_id,author,request_id,fingerprint,
                                            entry_version,quote_version,rule_revision,fee,amount,reason)
            SELECT 1,1,e.id,a.seq,'owner',1,'Test',gen_random_uuid(),decode(repeat('00',32),'hex'),
                   2,1,1,80000,a.amount,a.reason
            FROM (SELECT id FROM club.entry WHERE tenant=1 AND venue=1 AND status='cancelled' AND coach
                  ORDER BY starts,id LIMIT 500) e
            CROSS JOIN (VALUES(1,15300,'cancelled'),(2,12500,'rate_error')) a(seq,amount,reason)
            RETURNING sequence
        ) SELECT count(*) AS inserted_postings FROM seeded;
        COMMIT;\n\n"""
        result = subprocess.run(["postgres", "--single", "-D", folder / "data", "-j", "postgres"],
                                input=sql, cwd=folder, env=clean, capture_output=True, timeout=30, check=True)
        require(b'inserted_receipts = "1002"' in result.stdout and b'inserted_postings = "1000"' in result.stdout
                and b"ERROR:" not in result.stderr, "Incomplete temporary fixture")

        day, = re.findall(rb'fixture_day = "([0-9-]+)"', result.stdout)
        rule_key, = re.findall(rb'coach_rule_key = "([0-9a-f-]{36})"', result.stdout)
        first = date.fromisoformat(day.decode("ascii"))

        if old_root:
            # Exercise the documented command against the previous projection with
            # 1,000 postings already on disk. Leave its source stopped and compare it.
            source, folder = folder, folder.parent / "refreshed"
            saved = ledger(source, clean, 1000)
            before = snapshot(source)
            subprocess.run([sys.executable, "-B", "scripts/upgrade_local_club.py", "--source", source,
                            "--destination", folder, "--coach-statement", "3"], cwd=launcher.ROOT,
                           check=True, timeout=60)
            require(snapshot(source) == before, "Upgrade changed the source fixture")
            require(ledger(folder, clean, 1000) == saved, "Large ledger changed on upgrade")

        def verify(port, key):
            post, login = staff_client(Club(port, key), codes)
            owner = login(0)
            valid = {"actor": "owner", "action": "statement", "from": first.isoformat(),
                     "day": (first+timedelta(days=1)).isoformat()}
            start = monotonic()
            report = post("/coach-pay", valid, owner)["report"]
            elapsed = monotonic()-start
            require(len(report["rows"]) == 500 and report["total"] == {
                    "posted": 500, "unposted": 0, "voided": 0, "original": 7650000, "delta": -1400000,
                    "recorded": 6250000} and all(row["sequence"] == 2 for row in report["rows"])
                    and len(report["csv"].splitlines()) == 501, "Incomplete report at the limit")
            require(len({line["number"] for line in report["rows"]}) == 500, "Duplicate booking")
            require(post("/coach-pay", valid, owner)["report"] == report, "Unstable ordering for equal times")
            limit = dict(valid, day=(first+timedelta(days=2)).isoformat())
            for body in (limit, dict(limit, coachId=5)):
                require(post("/coach-pay", body, owner, 413) == {"error": "limit"}, "Partial result over limit")
            single = post("/coach-pay", dict(limit, **{"from": limit["day"]}), owner)["report"]
            require(len(single["rows"]) == 1 and single["rows"][0]["sequence"] is None, "Daily recovery failed")
            print(f"Coach statement: 500 in {elapsed:.3f}s locally, 501 refused before filtering, single day OK.")

        run(folder, clean, verify)
        check_original(folder, clean, codes, first, rule_key.decode("ascii"), browser=browser)

        # A broken original quote on an excluded coach must not disappear behind
        # the filter. Corrupt only the stopped throwaway fixture, never a saved club.
        damage = b"""BEGIN;
        SELECT set_config('club.tenant','1',true),set_config('club.venue','1',true),set_config('club.actor','guest',true);
        WITH changed AS (
            UPDATE club.receipt SET snapshot=snapshot-'version'
            WHERE tenant=1 AND venue=1 AND version=1 AND entry_id=(
                SELECT id FROM club.entry WHERE tenant=1 AND venue=1 AND coach_id=6 AND status='cancelled'
                ORDER BY starts,id LIMIT 1
            ) RETURNING version
        ) SELECT count(*) AS missing FROM changed;
        COMMIT;\n\n"""
        result = subprocess.run(["postgres", "--single", "-D", folder / "data", "-j", "postgres"],
                                input=damage, cwd=folder, env=clean, capture_output=True, timeout=30, check=True)
        require(b'missing = "1"' in result.stdout and b"ERROR:" not in result.stderr, "Invalid broken quote fixture")

        def verify_incomplete(port, key):
            post, login = staff_client(Club(port, key), codes)
            owner = login(0)
            query = {"actor": "owner", "action": "statement", "from": first.isoformat(), "day": first.isoformat()}
            for body in (query, dict(query, coachId=5)):
                require(post("/coach-pay", body, owner, 409) == {"error": "inconsistent"}, "Partial statement")
            day = (first+timedelta(days=1)).isoformat()
            other = post("/coach-pay", dict(query, day=day, **{"from": day}), owner)["report"]
            require(other["total"]["recorded"] == 3125000, "Intact day missing")
            print("Coach statement: broken historical quote refused before coach filter, intact day OK.")

        run(folder, clean, verify_incomplete)
        if old_root:
            require(ledger(folder, clean, 1000) == saved, "Large ledger changed after restart")
            # A change in the replay key cannot be detected from the displayed totals.
            # Exercise this control only on the already damaged, disposable copy.
            offline(folder, clean, b"""BEGIN;
            UPDATE club.coach_policy SET request_id=gen_random_uuid() WHERE revision=1;
            UPDATE club.coach_accrual SET request_id=gen_random_uuid()
                WHERE sequence=2 AND entry_id=(SELECT entry_id FROM club.coach_accrual ORDER BY entry_id LIMIT 1);
            COMMIT;""")
            changed = ledger(folder, clean, 1000)
            require(all(saved[key]!=changed[key] for key in saved), "Replay metadata change went unnoticed")
            require(snapshot(source) == before, "Stopped source changed during verification")
            print("Coach statement: 1000 complete postings and rule retained, metadata changes detected.")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--browser", action="store_true", help="Also exercise the built staff web app in Chrome")
    check(browser=parser.parse_args().browser)
