"""Exercise the maintenance report on two fresh synthetic installations only."""
import json
from pathlib import Path
import subprocess
import sys
from tempfile import TemporaryDirectory
from uuid import uuid4

from check_club_upgrade import snapshot
from check_coach_statement import offline
from check_coach_upgrade import run
from check_local_club import require
from inspect_notice_history import Completed, Recovery, Snapshot, inspect_history, report
from run_local_club import ROOT, clean_environment

# 1 shares its ID with two other sites. 3 and 18 disagree on recipient or expiry.
# 10 and 11 have impossible route histories. 13/19 are expired/live fourth leases.
# 14 is done, 15 awaits a first claim, 16/20 have inconsistent attempt counts.
FIXTURE = b"""BEGIN;
SET LOCAL club.tenant='1';
SET LOCAL club.venue='1';
INSERT INTO club.outbox(tenant,venue,id,recipient,kind,starts,court,expires,state,attempts,lease,available_at)
SELECT 1,1,('10000000-0000-0000-0000-'||lpad(n::text,12,'0'))::uuid,'player',
       CASE WHEN n IN (17,18) THEN 'seat_offer' ELSE 'book' END, now()+interval '1 hour',1,
       CASE WHEN n IN (17,18) THEN now()-interval '1 minute' END,
       CASE WHEN n IN (13,19) THEN 'leased' WHEN n=14 THEN 'done' WHEN n IN (15,20) THEN 'ready' ELSE 'dead' END,
       CASE n WHEN 16 THEN 3 WHEN 15 THEN 0 ELSE 4 END, CASE WHEN n IN (13,19) THEN gen_random_uuid() END,
       CASE WHEN n=19 THEN now()+interval '1 day' ELSE now()-interval '1 hour' END
FROM generate_series(1,20) AS s(n);
INSERT INTO club.outbox(tenant,venue,id,recipient,kind,starts,court,state,attempts)
SELECT t,v,'10000000-0000-0000-0000-000000000001',r,'cancel',now(),2,'dead',4
FROM (VALUES(1,2,'player'),(2,1,'guest')) AS x(t,v,r);
INSERT INTO club.inbox(tenant,venue,id,recipient,kind,starts,court,created,expires)
SELECT tenant,venue,id,CASE WHEN n=3 THEN 'guest' ELSE recipient END,
       kind,starts,court,created,CASE WHEN n<>18 THEN expires END
FROM (SELECT *,right(id::text,2)::int n FROM club.outbox) f
WHERE tenant=2 OR n<>1;
INSERT INTO club.delivery(tenant,venue,event_id,attempt,channel,outcome,resolution)
SELECT i.tenant,i.venue,i.id,v.a,v.channel,v.outcome,v.resolution
FROM club.inbox i JOIN (VALUES
 (1,1,'max','unknown',NULL),
 (4,1,'max','unknown',NULL),
 (5,1,'max','unknown','delivered'),
 (6,1,'max','unknown','failed'),(6,2,'telegram','delivered',NULL),
 (7,1,'none','skipped',NULL),
 (8,1,'max','failed',NULL),(8,2,'telegram','failed',NULL),
 (9,1,'max','failed',NULL),(9,2,'telegram','unknown',NULL),
 (10,2,'max','delivered',NULL),
 (11,1,'max','delivered',NULL),(11,2,'telegram','delivered',NULL),
 (12,1,'max','failed',NULL)
) v(n,a,channel,outcome,resolution) ON right(i.id::text,2)::int=v.n;

-- One old job of each kind. Job 15 and the lease on 24 are only an hour
-- overdue. Old creation times must not turn a future retry into a late job.
INSERT INTO club.outbox(tenant,venue,id,recipient,kind,starts,court,created,
                        state,attempts,lease,available_at)
SELECT t,v,('10000000-0000-0000-0000-'||lpad(n::text,12,'0'))::uuid,
       recipient,'book',now()+interval '1 hour',1,now()-interval '7 days',
       state,attempts,CASE WHEN state='leased' THEN gen_random_uuid() END,
       now()+make_interval(hours=>offset_hours)
FROM (VALUES
    (1,1,21,'player','ready',0,-48),
    (1,1,22,'player','ready',3,-48),
    (1,1,23,'player','leased',2,-48),
    (1,1,24,'player','leased',1,-1),
    (1,1,25,'player','ready',1,24),
    (1,1,26,'player','leased',3,24),
    (1,1,27,'player','leased',0,-48),
    (1,1,28,'player','leased',4,-48),
    (1,2,28,'player','leased',4,-48),
    (2,1,28,'guest','leased',4,-48),
    (1,2,21,'player','ready',0,-48),
    (2,1,21,'guest','leased',1,-48)
) AS x(t,v,n,recipient,state,attempts,offset_hours);

-- Job 14 already matches. Add two mismatches (including an expired one),
-- three absent messages and a matching expired invitation. Neighbouring
-- sites have matching rows for the same keys, even when this site has none.
INSERT INTO club.outbox(tenant,venue,id,recipient,kind,starts,court,expires,state,attempts)
SELECT t,v,('10000000-0000-0000-0000-'||lpad(n::text,12,'0'))::uuid,'player',
       CASE WHEN n IN (31,33) THEN 'book' ELSE 'seat_offer' END,
       now()+interval '2 days',1,
       CASE WHEN n IN (32,34,36) THEN now()-interval '1 hour' WHEN n=35 THEN now()+interval '1 day' END,
       'done',1 FROM generate_series(31,36) n CROSS JOIN (VALUES(1,1),(1,2),(2,1)) sites(t,v);
INSERT INTO club.inbox(tenant,venue,id,recipient,kind,starts,court,created,expires)
SELECT tenant,venue,id,CASE WHEN home AND n=32 THEN 'guest' ELSE recipient END,
       kind,starts,CASE WHEN home AND n=31 THEN 2 ELSE court END,created,expires
FROM (SELECT *,right(id::text,2)::int n,(tenant,venue)=(1,1) home FROM club.outbox WHERE state='done') d
WHERE n BETWEEN 31 AND 36 AND (NOT home OR n IN (31,32,36));
INSERT INTO club.delivery(tenant,venue,event_id,attempt,channel,outcome)
SELECT tenant,venue,id,1,'max','delivered' FROM club.inbox WHERE right(id::text,2) IN ('31','32');
COMMIT;"""

DONE = Completed(2, 2, 2, 1)

EXPECTED = {
    ("dead", "absent"): 1,
    ("dead", "unrouted"): 2,
    ("dead", "different"): 2,
    ("dead", "unknown"): 2,
    ("dead", "confirmed"): 2,
    ("dead", "skipped"): 1,
    ("dead", "both_failed"): 1,
    ("dead", "sequence"): 2,
    ("dead", "first_failed"): 1,
    ("elapsed", "unrouted"): 1,
    ("elapsed", "absent"): 1,
    ("active", "unrouted"): 1,
    ("inconsistent", "unrouted"): 2,
    ("inconsistent", "absent"): 1,
}


def command(folder, clean, *, success, minutes=0):
    option = ["--waiting-minutes", str(minutes)] if minutes else []
    result = subprocess.run(
        [sys.executable, "-X", "utf8", ROOT / "scripts/inspect_notice_history.py", "--state-dir", folder, *option],
        capture_output=True, env=clean, timeout=60)
    if success:
        require(result.returncode == 0 and not result.stderr, "Maintenance command failed")
        expected = Snapshot(EXPECTED, (1, 1, 1) if minutes else (2, 1, 2), minutes, Recovery(0, 0, 0),
                            final_overdue=1 if minutes else 2, completed=DONE)
        require(result.stdout.decode().splitlines() == report(expected).splitlines(), "Unexpected CLI result")
    else:
        require(result.returncode == 1 and not result.stdout and
                result.stderr.decode().startswith("Сверка не завершена."), "Expected refusal without counts")


def check(version):
    clean = clean_environment()
    with TemporaryDirectory(prefix="migo-notice-check-") as tmp:
        folder = Path(tmp).resolve() / "source"
        # Start the registered watcher on format 5 and retain the default path on format 3.
        run(folder, clean, lambda port, key: command(folder, clean, success=False),
            version=version, notice_waiting_minutes=30 if version == 5 else None)
        require("CLUB_NOTICE_WAIT_MINUTES" not in json.loads((folder / "state.json").read_bytes()),
                "Transient queue monitoring setting persisted")
        require(inspect_history(folder) == Snapshot({}, (0, 0, 0), recovery=Recovery(0, 0, 0)),
                "New club must have an empty history")
        offline(folder, clean, FIXTURE)
        before = snapshot(folder)
        require(inspect_history(folder) == Snapshot(EXPECTED, (2, 1, 2), recovery=Recovery(0, 0, 0),
                                                    final_overdue=2, completed=DONE),
                "Unexpected counts or sibling data")
        require(inspect_history(folder, 72 * 60) ==
                Snapshot(EXPECTED, (0, 0, 0), 72 * 60, Recovery(0, 0, 0), final_overdue=0, completed=DONE),
                "Creation time or unrelated expired lease affected the threshold")
        command(folder, clean, success=True)
        command(folder, clean, success=True, minutes=1440)
        marker = folder / "state.json"
        original = marker.read_bytes()
        try:
            # Syntactically valid marker for another installation must not produce zero counts.
            marker.write_text(json.dumps(dict(json.loads(original), CLUB_INSTALLATION=uuid4().hex)), encoding="utf-8")
            command(folder, clean, success=False)
        finally:
            marker.write_bytes(original)
        require(snapshot(folder) == before, "Source files changed")
        require(not list(folder.parent.glob(".migo-notices-*")), "Unexpected remaining copy")
        print(f"Notice history: format {version}, 7 done (2 matching, 2 different, 3 absent), "
              "20 final or abnormal, 5 due, 3 due for a day, "
              "2 expired final leases, 1 overdue for a day, 0 for three days, two clubs and a branch, "
              "invalid sequences, leases, busy and wrong source denied, original files unchanged.", flush=True)


def seed_review(folder, clean):
    """Exhausted jobs in two clubs and two venues of a fresh test installation only."""
    offline(folder, clean, b"""BEGIN;
        SET LOCAL club.tenant='1'; SET LOCAL club.venue='1';
        UPDATE club.access SET archived=true WHERE tenant=1 AND venue=1 AND actor='guest';
        INSERT INTO club.outbox(tenant,venue,id,recipient,kind,starts,court,created,expires,state,attempts)
        SELECT t,v,('20000000-0000-0000-0000-'||lpad(n::text,12,'0'))::uuid,
            CASE n WHEN 5 THEN 'guest' WHEN 6 THEN 'admin' ELSE 'player' END,
            CASE n WHEN 4 THEN 'seat_offer' ELSE 'book' END,
            now()+make_interval(hours=>n),1,now()-interval '2 hours',
            CASE WHEN n=4 THEN now()-interval '1 minute' END,'dead',CASE n WHEN 13 THEN 3 ELSE 4 END
        FROM generate_series(1,13) n CROSS JOIN (VALUES(1,1),(1,2),(2,1)) sites(t,v);
        INSERT INTO club.inbox(tenant,venue,id,recipient,kind,starts,court,created,expires)
        SELECT tenant,venue,id,recipient,kind,starts,CASE WHEN right(id::text,2)='03' THEN 2 ELSE court END,
               created,expires FROM club.outbox WHERE tenant=1 AND venue=1
               AND right(id::text,2) IN ('02','03','07','08','09','10','11','12');
        COMMIT;""")


def check_review(version, *, previous=False):
    from concurrent.futures import ThreadPoolExecutor
    from check_club_staff import staff_client
    from check_club_upgrade import credentials
    from check_local_club import Club
    from check_club_finance_copy import evidence
    from check_owner_summary_copy import refuse
    from club_state import reopen
    from upgrade_local_club import NoticeCopyRefused, NoticeFilterCopyRefused, upgrade

    path = "/staff/notice"
    clean = clean_environment()
    with TemporaryDirectory(prefix="migo-notice-repeat-") as tmp:
        folder = Path(tmp).resolve() / "source"
        run(folder, clean, lambda *_: None, version=version)
        codes = credentials(folder.with_suffix(".txt"))
        seed_review(folder, clean)
        if previous:
            # Only the new, synthetic installation built inside this temporary directory
            # can enter here. Reconstruct the prior schema before exercising the real copier.
            source = folder
            offline(source, clean, b"""BEGIN;
                DO $empty$ BEGIN
                    IF EXISTS (SELECT FROM club.notice_repeat) OR EXISTS (SELECT FROM club.notice_policy)
                    THEN RAISE EXCEPTION 'Non-empty fixture'; END IF;
                END $empty$;
                DROP FUNCTION club.notice_page(int,int,int,text,text),club.notice_retry(int,int,int,text),
                    club.notice_cases(int,int,int,text,text),
                    club.notice_recipient(int,int,text),club.notice_allow(int,int,int,boolean),club.notice_rights(int,int);
                DROP TABLE club.notice_repeat,club.notice_policy;
                DROP INDEX club.notice_exhausted,club.notice_lookup;
                DROP POLICY notice_match ON club.inbox;
                DROP POLICY notice_restore ON club.inbox;
                DROP POLICY notice_admin_visible ON club.staff_assignment;
                DROP POLICY notice_admin_lock ON club.staff_assignment;
                DROP POLICY exhausted ON club.outbox;
                REVOKE ALL ON club.access,club.staff_assignment,club.inbox,club.outbox FROM club_notice_review;
                REVOKE ALL ON FUNCTION club.actor(),club.staff_id(),club.allowed(int,int),club.scoped(int,int),
                    club.staff_session_ok(boolean),club.d2_binding(),club.delivery_version(int,int,text)
                    FROM club_notice_review;
                REVOKE USAGE ON SCHEMA club FROM club_notice_review;
                DROP ROLE club_notice_review;
                COMMIT;""")

            def legacy(port, key):
                post, login = staff_client(Club(port, key), codes)
                require(post(path, dict(action="options", actor="owner"), login(0), 409)
                        == {"error": "upgrade_required"}, "Unexpected legacy access")

            run(source, clean, legacy)
            require(inspect_history(source).recovery is None, "Missing journal labelled as empty")
            flags = dict(notice_format=version)
            refuse(source, dict(notice_filter_format=version), failure=NoticeFilterCopyRefused)
            # A missing simulator prerequisite must refuse publication, even if D2 is current.
            offline(source, clean, b"REVOKE EXECUTE ON FUNCTION club.delivery_version(int,int,text) FROM club_channels;")
            refuse(source, flags, failure=NoticeCopyRefused)
            offline(source, clean, b"GRANT EXECUTE ON FUNCTION club.delivery_version(int,int,text) TO club_channels;")
            tables = ("access", "inbox", "outbox", "channel_plan", "delivery")
            before = evidence(source, clean, tables)
            frozen = snapshot(source)
            folder = source.parent / "updated"
            require(upgrade(source, folder, **flags) == version and reopen(folder) == reopen(source),
                    "Changed notice installation identity")
            require(evidence(folder, clean, tables) == before, "Inbox, queue or history changed on copy")
            refuse(folder, flags, failure=NoticeCopyRefused)

            def interrupted(port, key):
                post, login = staff_client(Club(port, key), codes)
                owner = login(0)
                rule = post(path, dict(actor="owner", action="options"), owner)
                request = dict(actor="owner", run=rule["run"], revision=rule["revision"])
                rows = post(path, dict(request, action="list"), owner)["items"]
                shared, = [item for item in rows if item["recipient"] == "admin"]
                item = dict(request, action="inspect", handle=shared["handle"])
                retry = dict(item, action="retry")
                require(post(path, item, owner)["items"][0]["status"] == "absent", "Shared preview unavailable")
                for person in (3, 4):
                    post("/staff", dict(action="access", person=person, role="admin", revision=1, enabled=False), owner)
                    if person == 3:
                        require(post(path, item, owner)["items"][0]["status"] == "absent",
                                "The second administrator still has access")
                require(post(path, retry, owner)["items"][0]["status"] == "blocked",
                        "A preview cannot authorize recovery after the last administrator leaves")
                for person in (3, 4):
                    post("/staff", dict(action="access", person=person, role="admin", revision=2, enabled=True), owner)
                require(post(path, item, owner)["items"] == [shared], "Shared inbox access did not return")
                require(post(path, retry, owner, 503) == {"error": "unavailable"}, "Expected a failed audit write")
                require(post(path, item, owner)["items"] == [shared], "Partial inbox write survived an audit failure")

            # Only on this throwaway updated fixture. Reject the audit insert after the
            # inbox insert, then exercise a successful retry after a normal restart.
            offline(folder, clean, b"ALTER TABLE club.notice_repeat ADD CONSTRAINT fixture_failure CHECK(false);")
            run(folder, clean, interrupted)
            offline(folder, clean, b"ALTER TABLE club.notice_repeat DROP CONSTRAINT fixture_failure;")
            print(f"Notice recovery {version}: lost recipient after preview, audit rollback OK.", flush=True)
        saved = {}
        authors = []

        def exercise(port, key):
            post, login = staff_client(Club(port, key), codes)
            owner, admin = login(0), login(2)
            options = dict(action="options", actor="owner")
            policy = post(path, options, owner)
            require(policy == dict(run=policy["run"], revision=0, admin=False, permitted=True), "Unsafe default")
            require(not post(path, dict(options, actor="admin"), admin)["permitted"], "Implicit admin review")
            post(path, options, None, 403)
            post(path, dict(options, actor="finance"), login(6), 403)
            post(path, dict(options, tenant=2), owner, 400)
            start = dict(actor="owner", action="list", run=policy["run"], revision=0)
            post(path, dict(start, actor="admin"), admin, 403)
            page = post(path, start, owner)
            require(page["more"] and len(page["items"]) == 10, "Wrong first notice page")
            tail = post(path, dict(start, before=page["items"][-1]["handle"]), owner)
            require(not tail["more"] and len(tail["items"]) == 2, "Wrong final notice page")
            items = list(reversed(page["items"] + tail["items"]))
            require(len({i["handle"] for i in items}) == 12 and all(set(i) == {
                    "handle", "recipient", "kind", "starts", "court", "created", "expires",
                    "status", "byRole", "own", "repeatedAt"} for i in items), "Private or duplicate notice data")
            require([i["status"] for i in items] ==
                    ["absent", "present", "different", "expired", "blocked", "absent"] + ["present"]*6,
                    "Wrong notice evidence")
            post(path, dict(start, before="f"*64), owner, 409)
            post(path, dict(start, filter="missing", actor="admin"), admin, 403)
            post(path, dict(start, filter="missing", before="f"*64), owner, 409)
            post(path, dict(start, filter="missing", venue=2), owner, 400)
            post(path, dict(start, filter="all"), owner, 400)
            for subset, indexes in (("missing", (5, 4, 3, 0)), ("different", (2,)), ("repeated", ())):
                reply = post(path, dict(start, filter=subset), owner)
                require(reply == dict(run=start["run"], revision=0, filter=subset,
                                      items=[items[i] for i in indexes], more=False),
                        "Inbox filter applied after paging or across sites")
            save = dict(start, action="save", admin=True)
            post(path, dict(save, actor="admin"), admin, 403)
            for item in items[1:5]:
                same = post(path, dict(start, action="retry", handle=item["handle"]), owner)
                require(same["items"] == [item], "Unexpected retry of a blocked or present notice")
            require(post(path, save, owner) == dict(policy, revision=1, admin=True), "Owner grant failed")
            post(path, save, owner, 409)
            post(path, dict(start, actor="admin"), admin, 409)
            retry = dict(start, revision=1, action="retry", handle=items[0]["handle"], actor="admin")
            post(path, dict(start, actor="admin", filter="different"), admin, 409)
            delegated = dict(start, actor="admin", filter="missing", revision=1)
            require(post(path, delegated, admin)["items"][-1] == items[0], "Delegated page lost last job")
            post(path, dict(retry, filter="missing"), admin, 400)
            post(path, dict(retry, recipient="guest"), admin, 400)
            post(path, dict(retry, handle="f"*64), admin, 409)
            first = post(path, retry, admin)
            require(first["items"][0]["status"] == "repeated" and first["items"][0]["own"]
                    and first == post(path, retry, admin), "Lost reply duplicated a repeat")
            saved.update(retry)
            require(len(post(path, delegated, admin)["items"]) == 3, "Restored job still missing")
            require(post(path, dict(delegated, filter="repeated"), admin)["items"] == first["items"],
                    "Repeat author differs from selected message")
            other = dict(retry, handle=items[5]["handle"])
            with ThreadPoolExecutor(max_workers=2) as pool:
                results = list(pool.map(lambda p: post(path, dict(other, actor=p[0]), p[1]),
                                        (("admin",admin), ("owner",owner))))
            require(all(r["items"][0]["status"] == "repeated" for r in results) and
                    sum(r["items"][0]["own"] for r in results) == 1, "Concurrent repeat lost its author")
            authors.extend((first["items"][0]["byRole"], results[0]["items"][0]["byRole"]))
            require(post(path, dict(save, revision=1, admin=False), owner)["revision"] == 2, "Revoke failed")
            post(path, retry, admin, 403)
            post(path, dict(start, actor="admin", revision=2), admin, 403)
            post(path, dict(delegated, revision=2), admin, 403)

        def resume(port, key):
            post, login = staff_client(Club(port, key), codes)
            owner = login(0)
            policy = post(path, dict(actor="owner", action="options"), owner)
            require(policy["revision"] == 2 and not policy["admin"], "Notice policy lost")
            post(path, dict(saved, actor="owner", revision=2), owner, 409)
            row, = post(path, dict(saved, actor="owner", action="inspect", revision=2, run=policy["run"]), owner)["items"]
            require(row["byRole"] == "admin" and row["status"] == "repeated" and not row["own"], "Repeat lost")
            query = dict(actor="owner", action="list", revision=2, run=policy["run"], filter="repeated")
            restored = post(path, query, owner)["items"]
            require(len(restored) == 2 and restored[-1] == row, "Filtered history lost on restart")

        run(folder, clean, exercise)
        if previous:
            # Reconstruct a review-capable club before the filter reader was shipped.
            journal = folder
            offline(journal, clean, b"DROP FUNCTION club.notice_page(int,int,int,text,text);")

            def unfiltered(port, key):
                post, login = staff_client(Club(port, key), codes)
                owner = login(0)
                rule = post(path, dict(actor="owner", action="options"), owner)
                query = dict(actor="owner", action="list", revision=2, run=rule["run"])
                require(post(path, query, owner)["more"], "Earlier review unavailable")
                require(post(path, dict(query, filter="missing"), owner, 409) == {"error": "upgrade_required"},
                        "A legacy reader returned a partial page")

            run(journal, clean, unfiltered)
            flags = dict(notice_filter_format=version)
            offline(journal, clean, b"REVOKE EXECUTE ON FUNCTION club.notice_cases(int,int,int,text,text) FROM club_runtime;")
            refuse(journal, flags, failure=NoticeFilterCopyRefused)
            offline(journal, clean, b"GRANT EXECUTE ON FUNCTION club.notice_cases(int,int,int,text,text) TO club_runtime;")
            protected = (*tables, "notice_policy", "notice_repeat")
            recorded = evidence(journal, clean, protected)
            original = snapshot(journal)
            folder = journal.parent / "filtered"
            require(upgrade(journal, folder, **flags) == version and reopen(folder) == reopen(journal),
                    "Filter upgrade changed installation identity")
            require(evidence(folder, clean, protected) == recorded, "Filter upgrade changed history")
            refuse(folder, flags, failure=NoticeFilterCopyRefused)
            require(snapshot(journal) == original, "Filter upgrade changed the source journal")
            print(f"Notice filters {version}: {len(recorded)} tables intact, missing grant and repeat refused.", flush=True)

        run(folder, clean, resume)
        result = offline(folder, clean, b"""BEGIN READ ONLY;
            SELECT count(*) AS injected FROM club.notice_repeat;
            SELECT count(*) AS messages FROM club.inbox;
            SELECT count(*) AS preserved FROM club.outbox WHERE state='dead' AND attempts=4;
            SELECT count(*) AS copied FROM club.notice_repeat r JOIN club.inbox i
              ON (i.tenant,i.venue,i.id)=(r.tenant,r.venue,r.event_id) JOIN club.outbox q
              ON (q.tenant,q.venue,q.id)=(i.tenant,i.venue,i.id)
              WHERE (i.tenant,i.venue)=(1,1) AND (i.recipient,i.kind,i.starts,i.court,i.created,i.expires)
                 IS NOT DISTINCT FROM (q.recipient,q.kind,q.starts,q.court,q.created,q.expires);
            SET LOCAL ROLE club_runtime;
            SELECT NOT has_any_column_privilege(current_user,'club.notice_repeat','SELECT,INSERT,UPDATE')
                AND NOT has_any_column_privilege(current_user,'club.outbox','SELECT,UPDATE')
                AND NOT has_any_column_privilege(current_user,'club.inbox','INSERT,UPDATE') AS isolated;
            COMMIT;""")
        require(all(token in result for token in (b'injected = "2"', b'messages = "10"', b'preserved = "36"',
                b'copied = "2"', b'isolated = "t"')), "Notice log, payload, site or grants changed")
        intact = snapshot(folder)
        reviewed = inspect_history(folder)
        require(reviewed.recovery == Recovery(authors.count("owner"), authors.count("admin"), 0)
                and sum(n for (phase, _), n in reviewed.counts.items() if phase == "dead") == 12,
                "Revocation, duplicate retries or sibling sites changed the recovery totals")
        require(snapshot(folder) == intact, "Review inspection changed the stopped club")
        # Corrupt only this disposable fixture. One policy never authorized the
        # administrator. The second manual record no longer matches its inbox.
        offline(folder, clean, b"""BEGIN;
            UPDATE club.notice_repeat SET rule=2 WHERE tenant=1 AND venue=1 AND right(event_id::text,2)='01';
            UPDATE club.inbox SET court=2 WHERE tenant=1 AND venue=1 AND right(id::text,2)='06';
            COMMIT;""")
        require(inspect_history(folder).recovery == Recovery(0, 0, 2), "Unproven recovery counted as matching")
        if not previous:
            check_pages(folder, clean, codes, version)
        print(f"Notice audit {version}: two recoveries counted once, wrong policy and inbox drift separated.",
              flush=True)
        if previous:
            require(snapshot(source) == frozen, "Original club changed during upgrade or recovery")
            print(f"Notice copy {version}: {len(before)} tables unchanged, original intact, bad grant and repeat refused.",
                  flush=True)
        print(f"Manual inbox recovery {version}: 12 notices, two exact inserts, restart, race and revoked admin OK.",
              flush=True)


def check_pages(folder, clean, codes, version):
    from check_club_staff import staff_client
    from check_local_club import Club

    offline(folder, clean, b"""INSERT INTO club.outbox(tenant,venue,id,recipient,kind,starts,court,created,state,attempts)
        SELECT t,v,('30000000-0000-0000-0000-'||lpad(n::text,12,'0'))::uuid,
            'player','book',now()+make_interval(hours=>n),1,now(),'dead',4
        FROM generate_series(1,21) n CROSS JOIN (VALUES(1,1),(1,2),(2,1)) sites(t,v);""")

    def pages(port, key):
        post, login = staff_client(Club(port, key), codes)
        owner = login(0)
        path = "/staff/notice"
        rule = post(path, dict(actor="owner", action="options"), owner)
        base = dict(actor="owner", action="list", run=rule["run"], revision=2)
        changed = post(path, dict(base, filter="different"), owner)["items"]
        require(len(changed) == 2 and all(r["byRole"] is None and r["repeatedAt"] is None and not r["own"]
                                         for r in changed), "Inbox drift looked like a confirmed repeat")
        query = dict(base, filter="missing")
        first = post(path, query, owner)
        cursor = first["items"][-1]["handle"]
        require(post(path, dict(base, action="retry", handle=cursor), owner)["items"][0]["status"] == "repeated",
                "Cursor recovery failed")
        second = post(path, dict(query, before=cursor), owner)
        last = post(path, dict(query, before=second["items"][-1]["handle"]), owner)
        require([(len(p["items"]), p["more"]) for p in (first, second, last)] == [(10, True), (10, True), (3, False)],
                "Filtered page boundary changed")
        rows = first["items"] + second["items"] + last["items"]
        require(len({i["handle"] for i in rows}) == 23 and
                [i["status"] for i in rows] == ["absent"] * 21 + ["blocked", "expired"], "Mixed sites or lost ties")

    run(folder, clean, pages)
    print(f"Notice pages {version}: 23 missing across three pages, restored cursor, changed inbox OK.", flush=True)


def check_calendar_visibility(folder, clean, codes):
    """Newer, inconsistent messages must not displace the twelve latest valid ones."""
    from check_club_staff import staff_client
    from check_local_club import Club

    offline(folder, clean, b"""BEGIN;
        SET LOCAL club.tenant='1'; SET LOCAL club.venue='1';
        INSERT INTO club.outbox(tenant,venue,id,recipient,kind,starts,court,created,state,attempts)
        SELECT 1,1,('40000000-0000-0000-0000-'||lpad(n::text,12,'0'))::uuid,
               CASE n WHEN 29 THEN 'guest' WHEN 30 THEN 'admin' ELSE 'player' END,
               CASE WHEN n>28 THEN 'pay' WHEN n BETWEEN 2 AND 13 THEN 'book' ELSE 'cancel' END,
               now()+make_interval(hours=>n),1,now()-make_interval(mins=>40-n),'done',1
        FROM generate_series(1,30) n;
        INSERT INTO club.inbox(tenant,venue,id,recipient,kind,starts,court,created,expires)
        SELECT tenant,venue,id,CASE n WHEN 27 THEN 'guest' WHEN 28 THEN 'admin' ELSE recipient END,
               CASE WHEN n=14 THEN 'pay' ELSE kind END,
               CASE WHEN n=15 THEN starts+interval '1 hour' ELSE starts END,
               CASE WHEN n BETWEEN 18 AND 26 THEN 2 ELSE court END,
               CASE WHEN n=16 THEN created+interval '1 second' ELSE created END,
               CASE WHEN n=17 THEN now()+interval '1 day' END
        FROM (SELECT *,right(id::text,2)::int n FROM club.outbox WHERE id::text LIKE '40000000-%') s;
        INSERT INTO club.delivery(tenant,venue,event_id,attempt,channel,outcome)
        SELECT tenant,venue,id,1,'max','delivered' FROM club.inbox WHERE id::text LIKE '40000000-%';
        COMMIT;""")
    require(inspect_history(folder).completed == Completed(15, 15, 0, 0),
            "Completed history missed a mismatch or used the calendar limit")

    def calendar(port, key):
        api = Club(port, key)
        post, login = staff_client(api, codes)
        messages = api.read("player")["notices"]
        require(len(messages) == 12 and len({(n["date"], n["start"]) for n in messages}) == 12 and
                all(n["kind"] == "book" and n["court"] == 1 and
                    n["deliveries"] == [dict(channel="max", outcome="delivered")] for n in messages),
                "Calendar applied its limit before message verification")
        for rows in (api.read("guest")["notices"], post("", dict(actor="admin"), login(2))["calendar"]["notices"]):
            require(len(rows) == 1 and rows[0]["kind"] == "pay" and rows[0]["court"] == 1,
                    "Calendar disclosed another recipient's notification")

    run(folder, clean, calendar)


def previous_simulator():
    """Reconstruct the simulator and late reply handler from the prior calendar."""
    from hashlib import sha256
    from upgrade_local_club import SQL, report_definition

    channels = (SQL / "channels.sql").read_text(encoding="utf-8")
    current = report_definition(channels, "simulate_channels", paged=True)
    start = current.index("        WHERE i.tenant=t AND i.venue=v AND (d.event_id IS NULL")
    end = current.index("        ORDER BY i.created,i.id LIMIT 16", start)
    prior = current[:start] + """        WHERE i.tenant=t AND i.venue=v AND (d.event_id IS NULL OR
          (coalesce(d.resolution,d.outcome)='failed' AND NOT EXISTS
             (SELECT FROM club.delivery r WHERE r.tenant=t AND r.venue=v AND r.event_id=i.id AND r.attempt=2)))
""" + current[end:]
    require(prior != current and sha256(prior.split("$$")[1].encode()).hexdigest() ==
            "b5c125bd48ea1abcf9e41f545b0928c942234416ad8b223efc02ab0238977f28", "Unknown prior simulator")
    handler = report_definition(channels, "resolve_channel", paged=True)
    old_handler = handler[:handler.index("    -- A late failure")] + """    UPDATE club.delivery SET resolution=p_result
      WHERE tenant=t AND venue=v AND event_id=p_event AND channel=p_channel AND outcome='unknown' AND resolution IS NULL;
""" + handler[handler.index("    RETURN FOUND;"):]
    require(sha256(old_handler.split("$$")[1].encode()).hexdigest() ==
            "7d0eacc6588508785e565735fdfce66eda937559187db3b6078b98e55e225ded", "Unknown prior reply handler")
    return prior + "\nCREATE OR REPLACE FUNCTION club.resolve_channel(" + old_handler


def check_inbox_match(version):
    """Compare the previous and current dispatch rules on throwaway installations."""
    from check_club_finance_copy import evidence
    from check_club_upgrade import credentials
    from check_owner_summary_copy import refuse
    from club_state import reopen
    from upgrade_local_club import InboxMatchCopyRefused, upgrade

    clean = clean_environment()
    with TemporaryDirectory(prefix="migo-inbox-match-") as tmp:
        source, target = (Path(tmp).resolve() / name for name in ("old", "new"))
        run(source, clean, lambda *_: None, version=version)
        current = previous_simulator()
        old = current.replace("INTO pref FROM", "INTO STRICT pref FROM")
        require(current != old, "Unknown simulator format")
        remove_reader = b"""
            DROP POLICY verified_inbox ON club.inbox;
            DROP FUNCTION club.inbox_visible(int,int,uuid);
            DROP FUNCTION club.inbox_recipient(int,int);
            """
        offline(source, clean, b"BEGIN;" + remove_reader + b"""
            DROP TRIGGER inbox_delivery_match ON club.outbox;
            DROP FUNCTION club.check_inbox_delivery();
            DROP POLICY matching_channel_input ON club.outbox;
            CREATE OR REPLACE FUNCTION club.simulate_channels(""" + old.encode() + b"""
            SET LOCAL club.tenant='1'; SET LOCAL club.venue='1';
            INSERT INTO club.channel_plan(tenant,venue,actor,revision,request_id,card_version,telegram,max_mode,preferred)
            SELECT tenant,venue,actor,2,gen_random_uuid(),card_version,
                   CASE WHEN actor='owner' THEN 'delivered' ELSE 'allow' END,'off','telegram'
            FROM club.access WHERE tenant=1 AND venue=1 AND actor IN ('player','owner');
            INSERT INTO club.outbox(tenant,venue,id,recipient,kind,starts,court,state,lease,attempts)
            SELECT t,v,'30000000-0000-0000-0000-000000000001','player','book',now(),1,'leased',gen_random_uuid(),4
            FROM (VALUES (1,1),(1,2),(2,1)) sites(t,v);
            INSERT INTO club.inbox(tenant,venue,id,recipient,kind,starts,court,created)
            SELECT tenant,venue,id,recipient,kind,starts,CASE WHEN tenant=1 AND venue=1 THEN 2 ELSE court END,created
            FROM club.outbox WHERE id='30000000-0000-0000-0000-000000000001';
            COMMIT;""")
        start = b"""BEGIN;
            SET LOCAL club.tenant='1'; SET LOCAL club.venue='1'; SET LOCAL ROLE club_dispatch;
            """
        finish = b"""
            SELECT club.simulate_channels(1,1) AS processed;
            RESET ROLE;
            SELECT state AS current_state,channel AS chosen,outcome AS result
            FROM club.outbox q JOIN club.delivery d ON (d.tenant,d.venue,d.event_id)=(q.tenant,q.venue,q.id)
            WHERE q.tenant=1 AND q.venue=1 AND q.id='30000000-0000-0000-0000-000000000001';
            ROLLBACK;"""
        acknowledge = b"""UPDATE club.outbox SET state='done',lease=NULL
            WHERE tenant=1 AND venue=1 AND id='30000000-0000-0000-0000-000000000001';"""
        before = offline(source, clean, start + acknowledge + finish)
        require(all(item in before for item in (b'current_state = "done"', b'chosen = "telegram"', b'result = "delivered"')),
                "Expected a false acknowledgement and a simulated delivery on the prior schema")
        reader = b"""
            SET LOCAL ROLE club_runtime;
            SET LOCAL club.actor='player'; SET LOCAL club.tenant='1'; SET LOCAL club.venue='1';
            SELECT count(*) AS wrong_court FROM club.inbox WHERE court=2;
            SELECT count(*) AS wrong_history FROM club.delivery;
            SET LOCAL club.venue='2';
            SELECT count(*) AS other_venue FROM club.inbox WHERE court=1;
            SELECT count(*) AS other_history FROM club.delivery;
            SET LOCAL club.venue='1'; SET LOCAL club.tenant='2';
            SELECT count(*) AS other_club FROM club.inbox WHERE court=1;
            SET LOCAL club.actor='guest';
            SELECT count(*) AS foreign_actor FROM club.inbox;
            """
        require(b'wrong_court = "1"' in offline(source, clean, b"BEGIN READ ONLY;" + reader + b"ROLLBACK;"),
                "Missing previous calendar behaviour")
        flags = dict(inbox_match_format=version)
        offline(source, clean, b"REVOKE EXECUTE ON FUNCTION club.simulate_channels(int,int) FROM club_dispatch;")
        refuse(source, flags, failure=InboxMatchCopyRefused)
        offline(source, clean, b"GRANT EXECUTE ON FUNCTION club.simulate_channels(int,int) TO club_dispatch;")
        tables = ("outbox", "inbox", "channel_plan", "delivery", "notice_repeat", "notice_policy")
        original = evidence(source, clean, tables)
        files = snapshot(source)
        require(upgrade(source, target, **flags) == version and reopen(target) == reopen(source),
                "Inbox match upgrade changed the club")
        refuse(target, flags, failure=InboxMatchCopyRefused)
        result = offline(target, clean, start + b"""
            DO $test$
            DECLARE failed_name text;
            BEGIN
                BEGIN
                    """ + acknowledge + b"""
                    RAISE EXCEPTION 'Acknowledged wrong message';
                EXCEPTION WHEN check_violation THEN
                    GET STACKED DIAGNOSTICS failed_name = CONSTRAINT_NAME;
                    IF failed_name IS DISTINCT FROM 'inbox_delivery_match' THEN RAISE; END IF;
                END;
            END $test$;
            SELECT NOT has_any_column_privilege(current_user,'club.inbox','SELECT,UPDATE')
               AND NOT has_column_privilege('club_channels','club.outbox','court','SELECT') AS isolated;
            """ + finish)
        require(all(item in result for item in (b'isolated = "t"', b'current_state = "leased"',
                                                 b'chosen = "none"', b'result = "skipped"')),
                "Mismatched copy acknowledged, simulated or expanded access")
        require(original == evidence(target, clean, tables) and snapshot(source) == files,
                "Inbox upgrade changed evidence or original files")

        def verify_reader(folder, *, history):
            result = offline(folder, clean, b"BEGIN READ ONLY;" + reader + b"""
                SELECT NOT club.inbox_visible(2,1,'30000000-0000-0000-0000-000000000001')
                   AND NOT has_any_column_privilege(current_user,'club.outbox','SELECT')
                   AND NOT has_function_privilege(current_user,'club.inbox_recipient(int,int)','EXECUTE') AS isolated;
                SET LOCAL club.actor='player';
                SELECT club.inbox_visible(2,1,'30000000-0000-0000-0000-000000000001')
                   AND NOT club.inbox_visible(1,2,'30000000-0000-0000-0000-000000000001') AS scoped;
                ROLLBACK;""")
            require(all(item in result for item in (b'wrong_court = "0"', b'wrong_history = "0"',
                        f'other_history = "{history}"'.encode(),
                        b'other_venue = "1"', b'other_club = "1"', b'foreign_actor = "0"',
                        b'isolated = "t"', b'scoped = "t"')), "Incorrect calendar visibility or scope")
            archived = offline(folder, clean, b"""BEGIN;
                UPDATE club.access SET archived=true WHERE tenant=2 AND venue=1 AND actor='player';
                SET LOCAL ROLE club_runtime;
                SET LOCAL club.actor='player'; SET LOCAL club.tenant='2'; SET LOCAL club.venue='1';
                SELECT NOT club.inbox_visible(2,1,'30000000-0000-0000-0000-000000000001')
                   AND NOT EXISTS (SELECT FROM club.inbox) AND NOT EXISTS (SELECT FROM club.delivery) AS hidden;
                ROLLBACK;""")
            require(b'hidden = "t"' in archived, "Archived account retained calendar access")

        verify_reader(target, history=0)
        # Reconstruct the dispatch-only release with one existing delivery in
        # each scope. Even an earlier 'delivered' result cannot vouch for a row.
        offline(target, clean, b"BEGIN;" + remove_reader + b"""
            CREATE OR REPLACE FUNCTION club.simulate_channels(""" + current.encode() + b"""
            INSERT INTO club.delivery(tenant,venue,event_id,attempt,channel,outcome)
            SELECT tenant,venue,id,1,'telegram','delivered' FROM club.inbox;
            ALTER TABLE club.outbox DISABLE TRIGGER inbox_delivery_match;
            COMMIT;""")
        refuse(target, flags, failure=InboxMatchCopyRefused)
        offline(target, clean, b"ALTER TABLE club.outbox ENABLE TRIGGER inbox_delivery_match;")
        old_reader = offline(target, clean, b"BEGIN READ ONLY;" + reader + b"ROLLBACK;")
        require(b'wrong_court = "1"' in old_reader and b'wrong_history = "1"' in old_reader,
                "Missing historical calendar mismatch")
        prior = evidence(target, clean, tables)
        frozen = snapshot(target)
        updated = target.parent / "verified"
        require(upgrade(target, updated, **flags) == version and reopen(updated) == reopen(target),
                "Dispatch-only upgrade changed the club")
        verify_reader(updated, history=1)
        require(prior == evidence(updated, clean, tables) and snapshot(target) == frozen,
                "Calendar upgrade changed evidence or original files")
        check_calendar_visibility(updated, clean, credentials(source.with_suffix(".txt")))
        print(f"Inbox match copy {version}: both schemas, corrected skip, calendar limit, three recipients, "
              f"three scopes, {len(original)} tables, missing grant, disabled trigger and repeat refused.", flush=True)


def check_channel_sequence(version):
    """Prove both previous failure modes on a disposable pre-upgrade calendar."""
    from check_club_finance_copy import evidence
    from check_local_club import Club
    from check_owner_summary_copy import refuse
    from club_state import reopen
    from upgrade_local_club import InboxMatchCopyRefused, upgrade

    clean = clean_environment()
    with TemporaryDirectory(prefix="migo-channel-sequence-") as tmp:
        source, target = (Path(tmp).resolve() / name for name in ("old", "new"))
        run(source, clean, lambda *_: None, version=version)
        offline(source, clean, b"""BEGIN;
            CREATE OR REPLACE FUNCTION club.simulate_channels(""" + previous_simulator().encode() + b"""
            SET LOCAL club.tenant='1'; SET LOCAL club.venue='1';
            INSERT INTO club.channel_plan(tenant,venue,actor,revision,request_id,card_version,telegram,max_mode,preferred)
            SELECT tenant,venue,actor,2,gen_random_uuid(),card_version,
                   CASE WHEN actor='owner' THEN 'delivered' ELSE 'allow' END,
                   CASE WHEN actor='owner' THEN 'delivered' ELSE 'allow' END,'telegram'
            FROM club.access WHERE tenant=1 AND venue=1 AND actor IN ('player','owner');
            INSERT INTO club.outbox(tenant,venue,id,recipient,kind,starts,court,state,attempts)
            SELECT t,v,('50000000-0000-0000-0000-'||lpad(n::text,12,'0'))::uuid,'player','book',
                   '2030-01-05 08:00+07'::timestamptz+make_interval(hours=>n),1,'done',1
            FROM generate_series(1,11) n CROSS JOIN (VALUES(1,1),(1,2),(2,1)) sites(t,v)
            WHERE n=1 OR (t,v)=(1,1);
            INSERT INTO club.inbox(tenant,venue,id,recipient,kind,starts,court,created)
            SELECT tenant,venue,id,recipient,kind,starts,court,created FROM club.outbox;
            INSERT INTO club.delivery(tenant,venue,event_id,attempt,channel,outcome,resolution)
            SELECT 1,1,i.id,x.a,x.channel,x.outcome,x.resolution
            FROM club.inbox i JOIN (VALUES
              (1,2,'max','unknown',NULL),(2,2,'none','skipped',NULL),
              (3,1,'telegram','delivered',NULL),(3,2,'max','delivered',NULL),
              (4,1,'telegram','unknown',NULL),(4,2,'none','skipped',NULL),
              (5,1,'none','skipped',NULL),(5,2,'max','delivered',NULL),
              (6,1,'telegram','unknown','failed'),
              (7,1,'telegram','failed',NULL),(7,2,'none','skipped',NULL),
              (8,1,'telegram','unknown',NULL),
              (10,1,'telegram','failed',NULL),(10,2,'max','unknown',NULL)
            ) x(n,a,channel,outcome,resolution) ON right(i.id::text,2)::int=x.n
            WHERE i.tenant=1 AND i.venue=1;
            COMMIT;""")
        route = b"""BEGIN;
            SET LOCAL club.tenant='1'; SET LOCAL club.venue='1'; SET LOCAL ROLE club_dispatch;
            """
        first = offline(source, clean, route + b"""
            SELECT club.simulate_channels(1,1);
            RESET ROLE;
            SELECT count(*) AS invented FROM club.delivery WHERE attempt=1 AND right(event_id::text,2) IN ('01','02');
            ROLLBACK;""")
        require(b'invented = "2"' in first, "Prior simulator did not reconstruct the missing attempts")
        offline(source, clean, b"""INSERT INTO club.delivery(tenant,venue,event_id,attempt,channel,outcome)
            VALUES(1,1,'50000000-0000-0000-0000-000000000011',2,'telegram','delivered');""")
        collision = offline(source, clean, route + b"""
            DO $test$ BEGIN
                PERFORM club.simulate_channels(1,1);
                RAISE EXCEPTION 'Missing legacy channel collision';
            EXCEPTION WHEN unique_violation THEN NULL;
            END $test$;
            RESET ROLE;
            SELECT count(*) AS unaffected FROM club.delivery WHERE right(event_id::text,2)='09';
            ROLLBACK;""")
        require(b'unaffected = "0"' in collision, "Another message escaped the old batch rollback")
        flags = dict(inbox_match_format=version)
        offline(source, clean, b"ALTER FUNCTION club.inbox_visible(int,int,uuid) VOLATILE;")
        refuse(source, flags, failure=InboxMatchCopyRefused)
        offline(source, clean, b"ALTER FUNCTION club.inbox_visible(int,int,uuid) STABLE;")
        tables = ("outbox", "inbox", "channel_plan", "delivery", "notice_repeat", "notice_policy")
        before, frozen = evidence(source, clean, tables), snapshot(source)
        require(upgrade(source, target, **flags) == version and reopen(target) == reopen(source),
                "Calendar update changed installation")
        require(evidence(target, clean, tables) == before and snapshot(source) == frozen,
                "Calendar update rewrote source files or evidence")
        refuse(target, flags, failure=InboxMatchCopyRefused)
        routed = offline(target, clean, route + b"""
            SELECT NOT club.resolve_channel(1,1,'50000000-0000-0000-0000-000000000001','max','delivered')
               AND NOT club.resolve_channel(1,1,'50000000-0000-0000-0000-000000000004','telegram','failed')
               AND club.resolve_channel(1,1,'50000000-0000-0000-0000-000000000010','max','delivered') AS late_ok;
            SELECT NOT club.resolve_channel(1,1,'50000000-0000-0000-0000-000000000010','max','failed') AS final_ok;
            SELECT club.simulate_channels(1,1) AS processed;
            SELECT club.simulate_channels(1,1) AS repeated;
            RESET ROLE;
            SELECT count(*) AS invented FROM club.delivery WHERE attempt=1 AND right(event_id::text,2) IN ('01','02','11');
            SELECT count(*) AS foreign_writes FROM club.delivery WHERE (tenant,venue)<>(1,1);
            SET LOCAL ROLE club_dispatch;
            SET LOCAL club.venue='2';
            SELECT club.simulate_channels(1,2) AS branch;
            SET LOCAL club.tenant='2'; SET LOCAL club.venue='1';
            SELECT club.simulate_channels(2,1) AS neighbour;
            COMMIT;""")
        require(all(item in routed for item in (b'late_ok = "t"', b'final_ok = "t"',
                b'processed = "2"', b'repeated = "0"', b'invented = "0"',
                b'foreign_writes = "0"', b'branch = "1"', b'neighbour = "1"')), "Wrong routing scope or retry")
        audit = inspect_history(target)
        require(audit.completed == Completed(11, 0, 0, 0) and audit.invalid_sequences == 6 and not audit.counts,
                "Channel audit lost a completed message or counted it twice")

        def calendar(port, key):
            api = Club(port, key)
            notices = sorted(api.read("player")["notices"], key=lambda n: n["start"])
            require([n["start"] for n in notices] == [f"{hour:02d}:00" for hour in range(9,20)],
                    "Missing messages in a mixed calendar")
            failure = dict(channel="telegram", outcome="failed")
            fallback = dict(channel="max", outcome="delivered")
            require([item["deliveries"] for item in notices] == [
                None, None, None, None, None, [failure, fallback], [failure],
                [dict(channel="telegram", outcome="unknown")], [dict(channel="telegram", outcome="delivered")],
                [failure, fallback], None], "Unverified fallback shown or valid channel suppressed")
            require(not api.read("guest")["notices"], "Foreign inbox history")

        preserved = evidence(target, clean, tables)
        run(target, clean, calendar)
        require(evidence(target, clean, tables) == preserved, "Restart changed channel attempts")
        print(f"Channel sequence {version}: prior resend and batch rollback reproduced, 6 invalid histories isolated, "
              "one fresh and one fallback routed once, three scopes and calendar after restart OK.", flush=True)


if __name__ == "__main__":
    for version in (3, 5):
        check_channel_sequence(version)
        check_inbox_match(version)
        check(version)
        check_review(version)
        check_review(version, previous=True)
