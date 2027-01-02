"""Separate disposable D2 clubs for dispute decisions and the customer directory. No live services."""
import json
from pathlib import Path
import subprocess
from tempfile import TemporaryDirectory

from check_club_discrepancies import EXTRA, ISSUES, check_summary, decision_scope, prepare_issue_orders
from check_club_finance_copy import evidence
from check_club_staff import staff_client
from check_club_upgrade import credentials
from check_coach_statement import offline
from check_coach_upgrade import run
from check_local_club import Club, choice, command, require
from inspect_court_usage import Usage, inspect_usage
from run_local_club import HOST, ROOT, clean_environment, port, web_server


def check():
    clean = clean_environment()
    for name in ("NODE_PATH", "NODE_OPTIONS", "DEBUG", "PWDEBUG"):
        clean.pop(name, None)
    with TemporaryDirectory(prefix="migo-decision-web-") as temp:
        folder = Path(temp).resolve() / "club"
        day, quiet = prepare_issue_orders(folder, clean, version=5)
        require(b'stored_issues = "14"' in offline(folder, clean, ISSUES), "Wrong dispute fixture")
        codes = credentials(folder.with_suffix(".txt"))
        require(len(codes) == 8, "Unexpected test roster")
        financial = EXTRA + ("cash_event", "history_policy")
        before = evidence(folder, clean, financial)
        targets = {}

        def browser(api_port, key):
            post, login = staff_client(Club(api_port, key), codes)
            report = post("/report", dict(actor="finance", date=day, discrepanciesOnly=True), login(7))
            for row in report["rows"]:
                require(row["date"] == day and row["seat"] == (row["start"] == "14:00"),
                        "Unexpected entry in finance report")
                targets[row["start"]] = row["number"]
            require(len(report["rows"]) == len(set(targets.values())) == 3 and
                    set(targets) == {"10:00", "11:00", "14:00"}, "Expected two bookings and one seat")
            web = port()
            with web_server(clean, "staff", True, key, api_port, web, f"http://{HOST}:{web}/club/staff"):
                # Only this child gets the two disposable codes, via stdin. Never pass
                # API credentials, a database URL or a staff session to the browser.
                subprocess.run(["node", "tests/club-web/stand/owner-decisions.mjs"], cwd=ROOT, env=clean,
                               input=json.dumps(dict(web=web, owner=codes[0], finance=codes[6],
                                                     day=day, quiet=quiet, targets=targets)),
                               text=True, encoding="utf-8", check=True)

        run(folder, clean, browser)
        decision_scope(folder, clean)

        def restart(api_port, key):
            post, login = staff_client(Club(api_port, key), codes)
            owner, finance = login(1), login(6)
            path = "/staff/dispute"
            policy = post(path, dict(actor="owner", action="options"), owner)
            require(policy["revision"] == 2 and not policy["finance"], "Access was not revoked")
            for date in (day, None):
                check_summary(post, owner, date, unreviewed=1, reopened=0, closed=2)
            check_summary(post, owner, quiet, unreviewed=0, reopened=0, closed=0)
            for start, author, decision in (("11:00", "owner", "reconciled"),
                                            ("14:00", "finance", "duplicate"), ("10:00", None, None)):
                query = dict(actor="owner", run=policy["run"], revision=2, date=day,
                             start=start, number=targets[start], action="history")
                history = post(path, query, owner)
                rows = history["entries"]
                require(not history["hasEarlier"] and len(rows) == int(author is not None),
                        "Missing, duplicate or unauthorized decision after restart")
                if author:
                    entry, = rows
                    require(entry["actor"] == author and entry["decision"] == decision
                            and entry["sequence"] == 1 and not entry["own"], "Wrong decision or reviewer")
                post(path, dict(query, actor="finance"), finance, 403)

        run(folder, clean, restart)
        require(before == evidence(folder, clean, financial), "Browser review changed financial history")
        require(inspect_usage(folder, day) == Usage(3, 3, 0, 0, 0, 0, 1, 0, 0, 0)
                and inspect_usage(folder, quiet) == Usage(1, 1, 0, 0, 0, 0, 0, 0, 0, 0),
                "Payment issues or decisions changed court hours on format 5")
        print("Court audit: format 5, paid bookings, game with a seat and adjacent day OK.", flush=True)
        print("D2 browser decisions: two actors, lost response, stale permission denied, "
              "two decisions after restart, 20 tables unchanged, three scopes OK.", flush=True)


def check_directory():
    clean = clean_environment()
    for name in ("NODE_PATH", "NODE_OPTIONS", "DEBUG", "PWDEBUG"):
        clean.pop(name, None)
    with TemporaryDirectory(prefix="migo-directory-web-") as temp:
        folder = Path(temp).resolve() / "club"
        def prepare(api_port, key):
            api = Club(api_port, key)
            calendar = api.read("player")
            for _ in range(7):
                row = api.write("player", command("book", **choice(calendar, calendar["days"][4], "11:00", 1)))
                api.write("player", command("cancel", row))
            post, login = staff_client(api, credentials(folder.with_suffix(".txt")))
            admin = login(2)
            for revision in range(1,8):
                action, reason = ("archive","request") if revision % 2 else ("restore","restore")
                change = command(action, subject="player", revision=revision, reason=reason)
                reply = post("/people", dict(actor="admin", run=api.run, **change), admin)
                require(reply["result"] == "applied", "Failed to prepare customer history")

        run(folder, clean, prepare, version=5)
        codes = credentials(folder.with_suffix(".txt"))
        def browser(api_port, key):
            web = port()
            with web_server(clean, "staff", True, key, api_port, web, f"http://{HOST}:{web}/club/staff"):
                subprocess.run(["node", "tests/club-web/stand/customer-history.mjs"], cwd=ROOT, env=clean,
                               input=json.dumps(dict(web=web, owner=codes[0], admin=codes[3])),
                               text=True, encoding="utf-8", check=True)
            post, login = staff_client(Club(api_port, key), codes)
            data = post("/people", dict(actor="owner", action="read"), login(1))
            card, = [c for c in data["cards"] if c["subject"] == "player"]
            require(not card["archived"] and card["revision"] == 9 and card["events"][0]["reason"] == "restore"
                    and card["events"][0]["actor"] == "owner", "Customer changed beyond the single restore")
        run(folder, clean, browser)
        print("D2 customer history: 7 same-hour visits, archive log after restart, stale admin page denied.", flush=True)


if __name__ == "__main__":
    check()
    check_directory()
