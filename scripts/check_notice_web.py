"""Check manual inbox recovery and recipient calendars on a fresh two-club fixture."""
import json
from pathlib import Path
import subprocess
from tempfile import TemporaryDirectory

from check_club_finance_copy import evidence
from check_club_staff import staff_client
from check_club_upgrade import credentials
from check_coach_statement import offline
from check_coach_upgrade import run
from check_local_club import Club, require
from check_notice_history import seed_review
from inspect_notice_history import Recovery, inspect_history
from run_local_club import HOST, ROOT, clean_environment, port, web_server


def check():
    clean = clean_environment()
    for name in ("NODE_PATH", "NODE_OPTIONS", "DEBUG", "PWDEBUG"):
        clean.pop(name, None)
    with TemporaryDirectory(prefix="migo-inbox-browser-") as temp:
        folder = Path(temp).resolve() / "club"
        run(folder, clean, lambda *_: None, version=5)
        codes = credentials(folder.with_suffix(".txt"))
        require(len(codes) == 8, "Unexpected test roster")
        seed_review(folder, clean)
        before = evidence(folder, clean, ("outbox",))

        def browser(api_port, key):
            api = Club(api_port, key)
            post, login = staff_client(api, codes)
            notices = api.read("player")["notices"]
            require(len(notices) == 7 and all(n["court"] == 1 for n in notices) and
                    not post("", dict(actor="admin"), login(3))["calendar"]["notices"],
                    "Mismatched or missing starting notice")
            web = port()
            with web_server(clean, "staff", True, key, api_port, web, f"http://{HOST}:{web}/club/staff"):
                subprocess.run(["node", "tests/club-web/stand/notice-recovery.mjs"], cwd=ROOT, env=clean,
                               input=json.dumps(dict(web=web, owner=codes[0], admin=codes[2])),
                               text=True, encoding="utf-8", check=True)

        def restart(api_port, key):
            api = Club(api_port, key)
            post, login = staff_client(api, codes)
            reviewer, recipient = login(1), login(3)
            path = "/staff/notice"
            policy = post(path, dict(actor="owner", action="options"), reviewer)
            require(policy["revision"] == 2 and not policy["admin"], "Notice policy lost")
            query = dict(actor="owner", action="list", run=policy["run"], revision=2)
            post(path, dict(query, actor="admin"), recipient, 403)
            head = post(path, query, reviewer)
            tail = post(path, dict(query, before=head["items"][-1]["handle"]), reviewer)
            restored = [x for x in head["items"] + tail["items"] if x["status"] == "repeated"]
            require([(x["recipient"], x["byRole"], x["own"]) for x in restored] ==
                    [("admin", "owner", False), ("player", "admin", False)], "Wrong restoration authors")
            # Losing review access must not remove access to the ordinary admin inbox.
            inboxes = {"player": api.read("player")["notices"],
                       "admin": post("", dict(actor="admin"), recipient)["calendar"]["notices"]}
            require(len(inboxes["player"]) == 8 and len(inboxes["admin"]) == 1 and
                    all(n["court"] == 1 for rows in inboxes.values() for n in rows), "Wrong calendar contents")
            for item in restored:
                hits = [n for n in inboxes[item["recipient"]] if n["date"] == item["starts"][:10]
                        and n["start"] == item["starts"][11:16] and n["kind"] == item["kind"]
                        and n["court"] == item["court"]]
                require(len(hits) == 1 and not hits[0]["deliveries"], "Missing, duplicate or routed message")

        run(folder, clean, browser)
        run(folder, clean, restart)
        require(before == evidence(folder, clean, ("outbox",)), "Recovery changed the original queue")
        result = offline(folder, clean, b"""BEGIN READ ONLY;
            SELECT count(*) AS all_messages FROM club.inbox;
            SELECT count(*) AS all_repeats FROM club.notice_repeat;
            SELECT count(*) AS foreign_writes FROM club.inbox WHERE (tenant,venue)<>(1,1);
            COMMIT;""")
        require(all(row in result for row in (b'all_messages = "10"', b'all_repeats = "2"', b'foreign_writes = "0"')),
                "Browser affected the wrong inbox or site")
        require(inspect_history(folder).recovery == Recovery(1, 1, 0), "Recovery totals or policy disagree")
        print("D2 browser notices after restart: player and admin calendars, two recoveries, "
              "original queue unchanged, two clubs and a branch OK.", flush=True)


if __name__ == "__main__":
    check()
