"""D4: D2 scope/permission, D3 writer и durable success receipt внутри одного Stand PostgreSQL."""
import argparse
import json
import os
from pathlib import Path
import secrets
import signal
import stat
import subprocess
import tempfile

import confirm_effects
from confirmation_routines import confirmation_metadata
from joined_routines import EXECUTABLE_SQL, SCHEMAS_SQL
import persistent_move_restore_proof as c6
from check_catalog import MIGRATOR, SCHEDULE_READ_PROBE, apply_catalog, fixtures
from persistent_move_restore_proof import cluster_marker, quoted_roles
from probe_booking_ledger import install_extension, migrate as apply_ledger
from probe_joined_session import ACTORS as D2_ACTORS, CONTRACT as D2_CONTRACT, manifest_matches, metadata, setup as setup_d2
from probe_resolver_acl import bootstrap, require, sql_result
from probe_session_store import READER, REVOKER, apply_sessions, fixture_roles
from run_stand import Database, ROOT, clean_env

VERSION = "20261217000200_ConfirmLedgerBaseline"
HISTORY = 'migo_meta."__ConfirmLedgerMigrationsHistory"'
ACL = ROOT / "infra/stand/d4-confirm-writer.sql"
MANIFEST = ROOT / "infra/stand/d4-permissions-v1.json"
WRITER = "migo_d4_writer"
ACTORS = ("migo_probe_resolver", WRITER, "migo_d2_revoker_a")


def migrate(db, dotnet, *, reject=False):
    with db.migrator_lease() as password:
        got = subprocess.run([dotnet, MIGRATOR, "--booking-confirm", db.socket], cwd=ROOT, env=db.env,
                             input=password+"\n", text=True, capture_output=True, timeout=18)
    db.assert_migrator_revoked()
    require(got.returncode != 0 and "SQLSTATE 23514" in got.stderr and
            "применение внутреннего подтверждения бронирования" in got.stderr if reject else
            got.returncode == 0 and "Внутренняя версия подтверждения бронирования подтверждена." in got.stdout,
            "Unexpected opt-in D4 EF migration result.")


def verify_migrations(db, dotnet):
    migrate(db, dotnet, reject=True)
    require(bootstrap(db, "D4 без prerequisite", "SELECT to_regnamespace('migo_d4_confirm') IS NULL;") == "t",
            "Книга D4 появилась до prerequisite.")
    fixture_roles(db)
    apply_sessions(db, dotnet)
    install_extension(db)
    apply_ledger(db, dotnet)
    for _ in range(2):
        migrate(db, dotnet)
    require(bootstrap(db, "две установки D4 не активируют runtime", f"""
        SELECT (SELECT array_agg("MigrationId") FROM {HISTORY}) = ARRAY['{VERSION}']::varchar[]
           AND (SELECT count(*)=2 AND bool_and(relrowsecurity AND relforcerowsecurity AND pg_get_userbyid(relowner)='migo_owner')
                FROM pg_class WHERE relnamespace='migo_d4_confirm'::regnamespace AND relkind='r')
           AND (SELECT condeferred AND condeferrable AND convalidated FROM pg_constraint
                WHERE connamespace='migo_d4_confirm'::regnamespace AND conname='d4_receipt_exact_snapshot')
           AND NOT EXISTS(SELECT FROM pg_roles WHERE rolname='{WRITER}')
           AND NOT has_schema_privilege('migo_api','migo_d4_confirm','USAGE,CREATE');
        """) == "t", "Версия, FK или закрытый D4 migration scope не подтверждены.")
    broken = db.psql("migo_bootstrap", "migo_stand", sql="""
        BEGIN; SET LOCAL ROLE migo_owner; SET LOCAL migo.tenant_id='10000000-0000-0000-0000-000000000001';
        INSERT INTO migo_d4_confirm.receipt
        VALUES ('10000000-0000-0000-0000-000000000001','30000000-0000-0000-0000-000000000006',
                'confirm_booking','fixture-unbacked', decode(repeat('ab',32),'hex'),
                '20000000-0000-0000-0000-000000000001','40000000-0000-0000-0000-000000000089',
                '50000000-0000-0000-0000-000000000089');
        COMMIT;
        """, timeout=10)
    sql_result(broken, "deferred exact snapshot", expected_failure="23503")
    require("d4_receipt_exact_snapshot" in broken.stderr and bootstrap(db, "unbacked receipt rollback",
            "SELECT NOT EXISTS (SELECT FROM migo_d4_confirm.receipt);") == "t",
            "Квитанция ошибочно сохраняется без точного снимка.")
    print("Confirm D4: missing prerequisites rejected; two opt-in applies, one version, no runtime grants; "
          "deferred exact snapshot FK rejects receipt without booking.", flush=True)


def check_manifest(db, contract, *, drift=""):
    rows = json.loads(bootstrap(db, "точные effective D4 grants", f"""
        BEGIN; {drift}
        {metadata(quoted_roles([WRITER]))}
        ROLLBACK;
        """))
    expected = {(WRITER, "USAGE", scope, "") for scope in contract["usage"]}
    expected.update((WRITER, "EXECUTE", function, "") for function in contract["execute"])
    for access in ("select", "insert"):
        expected.update((WRITER, access.upper(), table, column)
                        for table,names in contract[access].items() for column in names.split())
    return (set(map(tuple,rows["rights"])) == expected and rows["actors"] == {WRITER:True}
            and not rows["memberships"] and rows["owners"] and rows["databaseOwner"]=="migo_owner"
            and bootstrap(db, "нет app grants вне D4 fixture роли", """
                SELECT NOT has_schema_privilege('migo_api','migo_d4_confirm','USAGE,CREATE')
                   AND NOT has_schema_privilege('migo_api','migo_booking','USAGE,CREATE');
                """) == "t")


def lookup_after_exit(db, dotnet, resolver, writer):
    # The first .NET driver has exited. Verify this on the original disposable PG18,
    # before the temporary logins are closed. No application login on the restored copy.
    def require_disconnected():
        require(bootstrap(db, "D4 process boundary", f"""
            SELECT NOT EXISTS (SELECT FROM pg_stat_activity WHERE usename IN ({quoted_roles(ACTORS)}));
            """) == "t", "D4: unexpected connection at the lookup process boundary.")

    require_disconnected()
    before = recovery_snapshot(db)
    verify_recovery(before)
    matches = [r for r in before["migo_d4_confirm.receipt"]
               if r.get("tenant_id") == "10000000-0000-0000-0000-000000000002"
               and r.get("principal_id") == "30000000-0000-0000-0000-000000000006"
               and r.get("venue_id") == "20000000-0000-0000-0000-000000000001"
               and r.get("command_key") == "fixture-d4-shared-key"]
    require(len(matches) == 1, "D4: missing or ambiguous B receipt before restart.")
    expected = " ".join(matches[0][key] for key in ("venue_id", "booking_id", "snapshot_id")) + "\n"
    child = subprocess.run([dotnet, SCHEDULE_READ_PROBE, "--lookup-durable-booking", db.socket],
                           cwd=ROOT, env=db.env, input=f"{resolver}\n{writer}\n",
                           text=True, capture_output=True, timeout=14)
    require(child.returncode == 0 and not child.stderr and child.stdout == expected,
            "D4: independent process did not recover the precise B receipt.")
    require_disconnected()
    verify_recovery(recovery_snapshot(db), before)
    print("Confirm D4: independent process after exit, exact B receipt, revoked A denied, "
          "13 tables unchanged, no shared backend.", flush=True)


def run(db, dotnet, contract):
    roles = quoted_roles(ACTORS)
    passwords = [secrets.token_hex(24) for _ in ACTORS]
    try:
        bootstrap(db, "временные D4/узкий D2 CONTROL/Resolver LOGIN", "BEGIN;"+"".join(
            f"ALTER ROLE {actor} LOGIN PASSWORD '{secret}'; GRANT CONNECT ON DATABASE migo_stand TO {actor};"
            for actor,secret in zip(ACTORS,passwords,strict=True))+"COMMIT;")
        got = subprocess.run([dotnet,SCHEDULE_READ_PROBE,"--confirm-durable-booking",db.socket],
                              cwd=ROOT, env=db.env, input="\n".join([*passwords,db.owner_password])+"\n",
                              text=True, capture_output=True, timeout=28)
        facts = [line for line in got.stdout.splitlines() if line.startswith("Confirm D4: ")]
        info = next((line for line in got.stderr.splitlines() if line.startswith("Booking confirm:")
                     and len(line)<=235), "без безопасного сообщения")
        require(got.returncode == 0 and len(facts)==4
                and sum(line.startswith("Confirm D4: independent COMMIT before TCP RST,") for line in facts)==1,
                f"D4 runtime не подтверждён (код {got.returncode}): {info}")
        print("\n".join(facts), flush=True)
        lookup_after_exit(db, dotnet, passwords[0], passwords[1])
    finally:
        bootstrap(db, "закрытие только временных D4 LOGIN", "BEGIN;"+"".join(
            f"ALTER ROLE {actor} NOLOGIN PASSWORD NULL; REVOKE CONNECT ON DATABASE migo_stand FROM {actor};"
            for actor in ACTORS)+"COMMIT;")
        require(bootstrap(db, "отзыв LOGIN и физические сессии", f"""
            SELECT NOT EXISTS (SELECT FROM pg_authid WHERE rolname IN ({roles})
                AND (rolcanlogin OR rolpassword IS NOT NULL OR has_database_privilege(oid,'migo_stand','CONNECT')))
               AND NOT EXISTS (SELECT FROM pg_stat_activity WHERE usename IN ({roles}));
            """) == "t" and check_manifest(db,contract), "После D4 остался временный доступ/отличается manifest.")


def setup_d4_writer(db):
    bootstrap(db,"закрытая D4 fixture identity",f"""
        CREATE ROLE {WRITER} NOLOGIN NOINHERIT NOSUPERUSER NOBYPASSRLS NOCREATEROLE NOCREATEDB NOREPLICATION;
        """,database="postgres")
    bootstrap(db,"D4 fixture ACL, не миграция", "BEGIN; SET LOCAL ROLE migo_owner;\n"+
        ACL.read_text(encoding="utf-8")+"\nCOMMIT;")


# Fixed source names only. This small snapshot never leaves the disposable runner.
RECOVERY_TABLES = {
    "migo_booking.booking": 3,
    "migo_booking.booking_snapshot": 3,
    "migo_booking.snapshot_requirement": 5,
    "migo_booking.allocation": 5,
    "migo_d4_confirm.receipt": 3,
    confirm_effects.AUDIT: 3,
    confirm_effects.OUTBOX: 3,
    "migo_d4_confirm.venue_permission": 3,
    "migo_session_store.verified_session": None,
    "migo_session_store.membership_admission": None,
    "migo_d2_scope.venue_admission": None,
    "migo_c1_read.tenant_state": None,
    "migo_c1_read.venue_grant": None,
}


def recovery_snapshot(db):
    graph = (ROOT / "infra/stand/d4-recovery.sql").read_text(encoding="utf-8")
    raw = bootstrap(db, "D4 snapshot", snapshot_sql(RECOVERY_TABLES, graph))
    return checked_snapshot(raw, availability=False)


def checked_snapshot(raw, *, availability):
    snapshot = json.loads(raw)
    require(isinstance(snapshot, dict), "Invalid confirmation snapshot.")
    for key, expected in confirmation_metadata(availability=availability).items():
        if json.dumps(snapshot.pop(key, None), sort_keys=True) != json.dumps(expected, sort_keys=True):
            raise c6.ManifestMismatch(key)
    return snapshot


def snapshot_sql(tables, graph):
    # Both callers supply only script constants. No row contents reach the log.
    fields = ",\n".join(
        f"'{name}', (SELECT jsonb_agg(to_jsonb(row_data) ORDER BY to_jsonb(row_data)) FROM {name} row_data)"
        for name in tables)
    return f"""
        BEGIN READ ONLY;
        SET LOCAL TIME ZONE 'UTC';
        {SCHEMAS_SQL}
        SELECT ({graph}) || jsonb_build_object({fields}) || jsonb_build_object({EXECUTABLE_SQL});
        ROLLBACK;
        """


def verify_recovery(actual, expected=None):
    def uid(family, number):
        return f"{family}0000000-0000-0000-0000-{number:012}"

    # Independent of the archive and of database-generated booking identifiers.
    effects = []
    for tenant, venue in ((1, 1), (1, 2), (2, 1)):
        pair = venue == 1
        key = "fixture-d4-shared-key" if pair else "fixture-d4-court-only"
        for kind, resource in ([("court", venue), ("coach", 3)] if pair else [("court", venue)]):
            effects.append([uid(1, tenant), uid(2, venue), key, kind, uid(3, resource), tenant == 1, not pair])

    require(isinstance(actual, dict) and actual.keys() == RECOVERY_TABLES.keys() | {"effects", "guards"}
            and actual["guards"] is True and json.dumps(actual["effects"]) == json.dumps(effects),
            "D4: unexpected booking, revoked access, resource window or constraint.")
    for name, count in RECOVERY_TABLES.items():
        rows = actual[name]
        require(isinstance(rows, list) and rows and (count is None or len(rows) == count)
                and all(isinstance(row, dict) and row for row in rows),
                "D4: incomplete recovery data.")
    confirm_effects.verify_pairs(actual)
    if expected is not None:
        # Keep JSON types distinct, including false vs 0 and true vs 1.
        require(json.dumps(actual, sort_keys=True) == json.dumps(expected, sort_keys=True),
                "D4: attempted recovery changed a stored value.")


def recovery_roles(d2):
    base = json.loads(c6.MANIFEST.read_text(encoding="utf-8"))
    require(base["version"] == 2 and base["database"] == "migo_stand" and base["postgresMajor"] == 18
            and base["databaseOwner"] == "migo_owner", "D4: unexpected restore contract.")
    offline = [*base["offlineRoles"], *(role for role in base["standActors"] if role != "migo_api"),
               READER, REVOKER, *d2["roles"], WRITER, confirm_effects.RECORDER]
    require(set(d2["roles"]) == set(D2_ACTORS) and len(offline) == len(set(offline)) and "migo_api" not in offline,
            "D4: unexpected role set.")
    # C6 retains the database CONNECT privilege of migo_api, but no role can log in.
    return {**base, "offlineRoles": offline, "standActors": {"migo_api": base["standActors"]["migo_api"]}}


def validate_archive(archive):
    info = archive.lstat()
    require(stat.S_ISREG(info.st_mode) and stat.S_IMODE(info.st_mode) == 0o600 and info.st_size > 5,
            "Invalid D4 archive.")


def restore_closed(source, roles, d2, inspect, *, read_copy=None):
    """Same offline restore procedure for ordinary D4 alone and D4 with D5."""
    marker = cluster_marker(source)

    def verify(db, *, restored, expected=None):
        c6.check_roles(db, roles, [] if restored else ["migo_api"])
        names = quoted_roles([*roles["offlineRoles"], *roles["standActors"]])
        require(bootstrap(db, "D4 closed connections", f"""
            SELECT NOT EXISTS (SELECT FROM pg_stat_activity WHERE usename IN ({names}))
                AND NOT EXISTS (SELECT FROM pg_authid WHERE rolname NOT IN ('migo_bootstrap',{names})
                                AND left(rolname,3)<>'pg_');
            """, database="postgres") == "t", "D4: unexpected role or live backend.")
        require(manifest_matches(db, d2), "D4: unexpected D2 permissions.")
        confirm_effects.check_recorder(db)
        return inspect(db, expected)

    before = verify(source, restored=False)
    with tempfile.TemporaryDirectory(prefix="migo-stand-") as directory:
        root = Path(directory)
        archive = root / "confirm.dump"
        c6.archive_command(source, "D4 dump", "pg_dump", "--format=custom", "--file", archive)
        validate_archive(archive)
        target = Database(source.bin, root, source.env)
        target.initialize()
        with target.start():
            require(target.socket != source.socket and cluster_marker(target) != marker,
                    "D4: expected a separate PostgreSQL 18 cluster.")
            c6.prepare_target(target, roles)
            c6.archive_command(target, "D4 restore", "pg_restore", "--single-transaction", "--exit-on-error", archive)
            verify(target, restored=True, expected=before)
            if read_copy is not None:
                try:
                    read_copy(target)
                finally:
                    verify(target, restored=True, expected=before)
        verify(source, restored=False, expected=before)
    require(not root.exists(), "D4: archive or copy remained.")


def restore_confirm(source, contract):
    d2 = json.loads(D2_CONTRACT.read_text(encoding="utf-8"))

    def inspect(db, expected):
        require(check_manifest(db, contract), "D4: unexpected D4 permissions.")
        data = recovery_snapshot(db)
        verify_recovery(data, expected)
        return data

    restore_closed(source, recovery_roles(d2), d2, inspect)
    print("Confirm recovery D4: 3 receipts, 5 allocations, 3 audit/outbox pairs, A1/A2/B1, revoked session and permission preserved. "
          "Function bodies and triggers verified with the receipt and audit snapshot. "
          "No application login on the restored PG18. Separate copy and archive removed.", flush=True)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--pg-bin",type=Path,default=Path("/usr/lib/postgresql/18/bin"))
    parser.add_argument("--dotnet",default="dotnet")
    args = parser.parse_args()
    if (os.name != "posix" or os.uname().sysname != "Linux" or os.geteuid()==0 or not MIGRATOR.is_file()
        or not SCHEDULE_READ_PROBE.is_file()):
        parser.error("Нужны непривилегированный Linux, PG18 и Release мигратора/пробы.")
    def interrupted(_signal,_frame):
        raise KeyboardInterrupt

    signal.signal(signal.SIGTERM,interrupted)
    try:
        contract = json.loads(MANIFEST.read_text(encoding="utf-8"))
        require(contract["version"]==1 and contract["postgresMajor"]==18 and contract["standOnly"]
                and contract["role"]==WRITER, "Неизвестный D4 manifest.")
        with tempfile.TemporaryDirectory(prefix="migo-stand-") as folder:
            location = Path(folder)
            db = Database(args.pg_bin.resolve(),location,clean_env())
            db.initialize()
            with db.start():
                cluster_marker(db)
                db.bootstrap()
                db.migrate(args.dotnet,MIGRATOR,prove_failure=False)
                apply_catalog(db,args.dotnet)
                fixtures(db)
                verify_migrations(db,args.dotnet)
                setup_d2(db)
                setup_d4_writer(db)
                require(manifest_matches(db,json.loads(D2_CONTRACT.read_text(encoding="utf-8"))) and check_manifest(db,contract),
                        "D2/D4 isolated roles disagree with approved/explicit manifest.")
                require(not check_manifest(db,contract,drift="GRANT SELECT (account_id) ON migo_c1_read.session TO migo_d4_writer;")
                        and check_manifest(db,contract), "D4 manifest не отклонил legacy grant до LOGIN.")
                print("Confirm D4: exact D4 writer manifest; D2 fixture unchanged and legacy ACL drift denied before LOGIN.",flush=True)
                confirm_effects.install(db)
                require(manifest_matches(db,json.loads(D2_CONTRACT.read_text(encoding="utf-8")))
                        and check_manifest(db,contract), "D4 effects changed D2 or D4 permissions.")
                run(db,args.dotnet,contract)
                confirm_effects.check_source(db)
                restore_confirm(db, contract)
        require(not location.exists(),"Временный standalone D4 кластер не удалён.")
        print("Confirm D4: unused LOGIN/backends closed and disposable cluster removed.",flush=True)
    except KeyboardInterrupt:
        raise SystemExit(130) from None
    except (OSError,RuntimeError,ValueError,subprocess.SubprocessError) as error:
        raise SystemExit(str(error)) from None

if __name__=="__main__":
    main()
