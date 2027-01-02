"""Separate disposable D2 clubs for dispute decisions and the customer directory. No live services."""
import json
from pathlib import Path
import subprocess
from tempfile import TemporaryDirectory

from check_club_discrepancies import EXTRA, ISSUES, check_summary, decision_scope, prepare_issue_orders
from check_club_finance_copy import evidence
from check_club_staff import staff_client
from check_club_upgrade import credentials, snapshot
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


def upgrade_directory(source, clean, version):
    """Recreate the last short directory in a disposable club with real D2 commands."""
    from check_owner_summary_copy import refuse
    from club_state import reopen
    from upgrade_local_club import CustomerHistoryRefused, upgrade

    flags = dict(customer_history_format=version)
    target = source.with_name("updated")
    tables = ("access", "profile_event", "game", "court_line")
    original = evidence(source, clean, tables)
    offline(source, clean, (ROOT / "tests/local-club/previous-directory.sql").read_bytes())
    # Inspect three incompatible copies independently before testing the supported one.
    offline(source, clean, b"REVOKE SELECT(roster) ON club.game FROM club_directory;")
    refuse(source, flags, failure=CustomerHistoryRefused)
    offline(source, clean, b"GRANT SELECT(roster) ON club.game TO club_directory;")
    offline(source, clean, b"ALTER FUNCTION club.directory_items(int,int) RESET search_path;")
    refuse(source, flags, failure=CustomerHistoryRefused)
    offline(source, clean, b"ALTER FUNCTION club.directory_items(int,int) SET search_path = pg_catalog, club;")
    offline(source, clean, b"UPDATE club.access SET card_version=10 WHERE tenant=1 AND venue=1 AND actor='player';")
    refuse(source, flags, failure=CustomerHistoryRefused)
    offline(source, clean, b"UPDATE club.access SET card_version=8 WHERE tenant=1 AND venue=1 AND actor='player';")
    require(evidence(source, clean, tables) == original, "Legacy fixture changed the stored history")
    frozen = snapshot(source)
    require(upgrade(source, target, **flags) == version and reopen(target) == reopen(source),
            "Customer history changed installation identity")
    require(snapshot(source) == frozen and evidence(target, clean, tables) == original,
            "Customer history copy changed the source, bookings, cards or audit")
    refuse(target, flags, failure=CustomerHistoryRefused)
    if version == 5:
        # A second supported source already has pagination, but no personal lookup.
        offline(target, clean, b"DROP FUNCTION club.card_outcome(int,int,uuid);")
        previous = target
        target = source.with_name("paged")
        paged = snapshot(previous)
        require(upgrade(previous, target, **flags) == version and snapshot(previous) == paged
                and reopen(target) == reopen(source) and evidence(target, clean, tables) == original,
                "Paged directory upgrade changed its source or customer data")
        refuse(target, flags, failure=CustomerHistoryRefused)
    result = offline(target, clean, b"""BEGIN READ ONLY;
        SET LOCAL ROLE club_runtime;
        SET LOCAL club.tenant='1'; SET LOCAL club.venue='1'; SET LOCAL club.actor='admin';
        SELECT revision=8 AND jsonb_array_length(items)=7 AS present
            FROM club.customer_history(1,1,'player','events','infinity',100);
        SELECT NOT EXISTS (SELECT FROM club.customer_history(2,1,'player','visits','infinity',100))
           AND NOT EXISTS (SELECT FROM club.customer_history(1,2,'player','events','infinity',100)) AS hidden;
        SET LOCAL club.tenant='2';
        SELECT revision=1 AND items='[]' AS empty_card
            FROM club.customer_history(2,1,'player','events','infinity',100);
        SELECT NOT EXISTS (SELECT FROM club.customer_history(1,1,'player','events','infinity',100)) AS hidden;
        SET LOCAL club.tenant='1'; SET LOCAL club.venue='2';
        SELECT revision=1 AND items='[]' AS empty_card
            FROM club.customer_history(1,2,'player','visits','infinity',100);
        SET LOCAL club.venue='1'; SET LOCAL club.actor='finance';
        SELECT NOT EXISTS (SELECT FROM club.customer_history(1,1,'player','visits','infinity',100)) AS hidden;
        ROLLBACK;""")
    require(b'present = "t"' in result and result.count(b'hidden = "t"') == 3
            and result.count(b'empty_card = "t"') == 2, "Unscoped directory after copy")
    return target, frozen


def check_directory(version=5, *, previous=False):
    clean = clean_environment()
    for name in ("NODE_PATH", "NODE_OPTIONS", "DEBUG", "PWDEBUG"):
        clean.pop(name, None)
    with TemporaryDirectory(prefix="migo-directory-web-") as temp:
        folder = Path(temp).resolve() / "club"
        changes = []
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
                changes.append((api.run, change["key"]))
                reply = post("/people", dict(actor="admin", run=api.run, **change), admin)
                require(reply["result"] == "applied", "Failed to prepare customer history")

        run(folder, clean, prepare, version=version)
        codes = credentials(folder.with_suffix(".txt"))
        target = folder
        if previous:
            target, frozen = upgrade_directory(folder, clean, version)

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
            author, peer = login(2), login(3)
            read = dict(actor="admin", action="read", track=True)
            first = post("/people", read, author)
            other = post("/people", read, peer)
            require(first["cardPartition"] and first["cardPartition"] != other["cardPartition"],
                    "Staff directory partition shared")
            old_run, request_id = changes[0]
            lookup = dict(actor="admin", action="lookup", key=request_id, run=first["run"],
                          cardPartition=first["cardPartition"])
            post("/people", dict(lookup, run=old_run), author, 409)
            post("/people", dict(lookup, subject="guest"), author, 400)
            post("/people", lookup, peer, 403)
            post("/people", lookup, login(6), 403)
            hidden = post("/people", dict(lookup, cardPartition=other["cardPartition"]), peer)
            require(hidden["result"] == "missing" and hidden["outcome"] is None, "Peer recovered an archive")
            found = post("/people", lookup, author)
            require(found == post("/people", lookup, author) and found["result"] == "recorded"
                    and found["outcome"] == dict(subject="player", revision=2, archived=True)
                    and found["cards"] == first["cards"] and found["key"] == request_id,
                    "Original archive missing or changed after a later restore")
        run(target, clean, browser)
        if previous:
            require(snapshot(folder) == frozen, "Use of the updated club changed the original")
            print(f"D2 customer history copy {version}: source intact, rows identical, cross-club access denied.",
                  flush=True)
        print("D2 customer history: 7 same-hour visits, archive log after restart, stale admin page denied.", flush=True)
        print("D2 card recovery: one owner restore after lost reply, original archive found, peer denied.", flush=True)


if __name__ == "__main__":
    check()
    check_directory()
    for saved_format in (3, 5):
        check_directory(saved_format, previous=True)
