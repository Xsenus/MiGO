"""Exercise grouped cash counts on a disposable LocalClub from a trusted earlier Release."""

import argparse
import re
from pathlib import Path
import shutil
from tempfile import TemporaryDirectory
from unittest.mock import patch

import run_local_club as launcher
import upgrade_local_club as copy
from check_cash_receipts import TABLES, simulate
from check_club_discrepancies import prepare_issue_orders
from check_club_finance_copy import evidence
from check_club_staff import staff_client
from check_club_upgrade import credentials, snapshot
from check_coach_statement import offline
from check_coach_upgrade import run
from check_local_club import Club, require
from check_owner_summary_copy import refuse


def owner_identity(folder, clean):
    result = offline(folder, clean, b"""SELECT concat_ws('/',oid,proowner,proacl) AS owner_identity
        FROM pg_proc WHERE oid='club.owner_cash_review(int,int,timestamptz,timestamptz)'::regprocedure;""")
    identity, = re.findall(rb'owner_identity = "([^"]+)"', result)
    return identity


def prior_rows(folder, clean):
    # All five synthetic receipts are beyond the first 500 rows. Empty
    # periods, disabled owner access and shared booking IDs must remain distinct.
    offline(folder, clean, b"""BEGIN;
        INSERT INTO club.entry(tenant,venue,id,customer,court,coach,starts,ends,price,status,payment,version)
        SELECT 1,1,gen_random_uuid(),'player',1,false,e.starts-interval '1 hour',e.starts,
               120000,'cancelled','unpaid',2
        FROM club.entry e CROSS JOIN generate_series(1,501)
        WHERE (e.tenant,e.venue,e.customer,e.payment)=(1,1,'player','paid');
        INSERT INTO club.entry(tenant,venue,id,customer,court,coach,starts,ends,price,status,payment,version)
        SELECT s.t,s.v,e.id,'player',1,false,e.starts,e.ends,120000,'cancelled','unpaid',2
        FROM club.entry e CROSS JOIN (VALUES (1,2),(2,1)) s(t,v)
        WHERE (e.tenant,e.venue,e.customer,e.payment)=(1,1,'player','paid');
        COMMIT;""")


def validate_source(source, flags, clean):
    refresh = "owner_orders_format" in flags
    alterations = (
        b"REVOKE EXECUTE ON FUNCTION club.finance_cash_page(int,int,timestamptz,timestamptz,bigint,bigint) FROM club_runtime;",
        b"ALTER FUNCTION club.finance_cash_page(int,int,timestamptz,timestamptz,bigint,bigint) STRICT;",
        b"ALTER POLICY scoped_cash ON club.cash_event USING (false);",
        b"GRANT SELECT(amount) ON club.cash_event TO club_runtime;",
        b"ALTER VIEW club.payment_evidence SET (security_barrier=false);",
        b"GRANT SELECT(kind) ON club.payment_evidence TO club_runtime;",
        b"""DO $$ BEGIN EXECUTE 'CREATE OR REPLACE VIEW club.payment_evidence WITH (security_barrier=true) AS '
            ||rtrim(pg_get_viewdef('club.payment_evidence'::regclass), ';')||' WHERE false'; END $$;""",
    )
    if refresh:
        alterations += (
            b"ALTER FUNCTION club.owner_cash_review(int,int,timestamptz,timestamptz) STRICT;",
            b"REVOKE EXECUTE ON FUNCTION club.owner_cash_review(int,int,timestamptz,timestamptz) FROM club_runtime;",
            b"""DO $$ BEGIN EXECUTE replace(pg_get_functiondef(
                'club.owner_cash_review(int,int,timestamptz,timestamptz)'::regprocedure),
                'SELECT r.reason,r.bookings,','SELECT r.reason,r.bookings+1,'); END $$;""",
        )
    for sql in alterations:
        with TemporaryDirectory(dir=source.parent) as tmp:
            changed = Path(tmp) / "changed"
            shutil.copytree(source, changed)
            offline(changed, clean, sql)
            refuse(changed, flags, failure=copy.CashCopyRefused)
    ddl = copy.cash_upgrade(existing=True, owner=True, refresh=refresh)
    for marker, changed in (
        ("WHERE (p.tenant,p.venue,p.kind,p.entry_id,p.item_id)=",
         "WHERE p.verified AND (p.tenant,p.venue,p.kind,p.entry_id,p.item_id)="),
        ("WHERE d.reason IS NOT NULL", "WHERE false"),
        ("WHERE d.status='declined' AND d.reason IS NULL", "WHERE d.status='declined'"),
        ("count(*) FILTER (WHERE c.kind='booking')::int", "0::int"),
        ("SELECT r.reason,r.bookings,r.seats,d.*", "SELECT r.reason,r.bookings+((t,v)=(1,2))::int,r.seats,d.*"),
        ("SELECT r.reason,r.bookings,r.seats,d.*", "SELECT r.reason,r.bookings+((t,v)=(2,1))::int,r.seats,d.*"),
    ):
        require(ddl.count(marker) == 1, "Missing owner comparison")
        with patch.object(copy, "cash_upgrade", return_value=ddl.replace(marker, changed)):
            refuse(source, flags, failure=copy.CashRowsChanged)


def check(old, *, previous=False, refresh=False, prior_owner_sql=None):
    if (previous and refresh) != (prior_owner_sql is not None):
        raise ValueError("A prior owner SQL file is needed only for a refresh after the journal upgrade")
    clean = launcher.clean_environment()
    for version in (3, 5):
        with TemporaryDirectory(prefix="migo-owner-cash-") as tmp:
            source = Path(tmp).resolve() / "source"
            flags = dict(owner_orders_format=version) if refresh else dict(owner_cash_format=version)
            with patch.object(launcher, "ROOT", old):
                day, other = prepare_issue_orders(source, clean, version)
            codes = credentials(source.with_suffix(".txt"))
            if previous:
                # Earlier journal with separate private helpers, then receipt pages.
                for name in ("issue", "cash"):
                    target = source.parent / name
                    files = snapshot(source)
                    require(copy.upgrade(source, target, **{name+"_format": version}) == version, "Format changed")
                    require(files == snapshot(source), "Earlier source changed")
                    source = target
                if refresh:
                    # Recreate the initial projection on the upgraded journal with its separate helper names.
                    ddl = prior_owner_sql.read_text(encoding="utf-8").replace("_review_rows(", "_issue_rows(")
                    offline(source, clean, ("BEGIN;\n"+ddl.rstrip()+"\nCOMMIT;").encode())
            simulate(source, clean)
            prior_rows(source, clean)
            reports = []

            def read(port, key):
                post, login = staff_client(Club(port, key), codes)
                owner, finance = login(0), login(6)
                query = dict(actor="finance", date=day, cashReview=True)
                first = post("/report", dict(query, after=""), finance)
                second = post("/report", dict(query, after=first["page"]["last"]), finance)
                require(len(first["rows"]) == 500 and first["page"]["more"] and not any(first["total"].values())
                        and len(second["rows"]) == 4 and not second["page"]["more"], "Wrong receipt boundary")
                expected = dict(documents=5, confirmed=2, pending=0, unknown=1, declined=0, flagged=2)
                require(all(second["total"][k] == v for k, v in expected.items() if k != "documents"),
                        "Receipts did not follow the first page")
                summaries = []
                for date in (day, None, other):
                    body = dict(actor="owner", date=date, discrepancySummary=True, completeSummary=True)
                    original = post("/report", body, owner)
                    response = post("/report", dict(body, includeCash=True), owner)
                    require("cash" not in original, "Legacy request changed")
                    if reports or refresh:
                        counts = dict.fromkeys(expected, 0) if date == other else expected
                        require(response == dict(original, cash=counts), "Incorrect document or record counts")
                    else:
                        require(response == original, "Owner totals already installed")
                    summaries.append(original)
                reports.append((first, second, summaries))

            run(source, clean, read)
            other_mode = dict(owner_cash_format=version) if refresh else dict(owner_orders_format=version)
            refuse(source, other_mode, failure=copy.CashCopyRefused)
            if version == 5:
                validate_source(source, flags, clean)
                offline(source, clean, b"UPDATE club.access SET enabled=false WHERE (tenant,venue,actor)=(1,2,'owner');")
            tables = TABLES + ("access",)
            identity = owner_identity(source, clean) if refresh else None
            before, files = evidence(source, clean, tables), snapshot(source)
            target = source.parent / "owner"
            require(copy.upgrade(source, target, **flags) == version, "Format changed")
            if refresh:
                require(owner_identity(target, clean) == identity, "Function identity or access changed")
            run(target, clean, read)
            require(reports[0] == reports[1], "Existing reports changed")
            require(before == evidence(target, clean, tables), "Stored facts changed")
            refuse(target, flags, failure=copy.CashCopyRefused)
            refuse(target, other_mode, failure=copy.CashCopyRefused)
            require(files == snapshot(source), "Original source changed")
            print(f"Owner cash copy: format {version}, separate helpers {previous}, refresh {refresh}, "
                  "5 documents after row 501, "
                  "day/week, empty, 20 tables, source and repeat OK.", flush=True)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__, allow_abbrev=False)
    parser.add_argument("--old-root", type=Path, required=True)
    parser.add_argument("--previous", action="store_true", help="Use a trusted journal build before issue pages.")
    parser.add_argument("--refresh", action="store_true", help="Refresh the initial 93bcc46 owner summary.")
    parser.add_argument("--prior-owner-sql", type=Path, help="Trusted 93bcc46 owner-cash.sql for --previous --refresh.")
    args = parser.parse_args()
    check(args.old_root.resolve(strict=True), previous=args.previous, refresh=args.refresh,
          prior_owner_sql=args.prior_owner_sql)
