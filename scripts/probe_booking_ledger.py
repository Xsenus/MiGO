"""D3: отдельный opt-in EF Up и запись подтверждённой книги только на disposable PG18."""
import argparse
import json
import os
from pathlib import Path
import secrets
import signal
import subprocess
import tempfile

from check_catalog import BOOKING_RACE_PROBE, MIGRATOR, CATALOG_HISTORY, CATALOG_ID, apply_catalog, fixtures
from persistent_move_restore_proof import cluster_marker
from probe_resolver_acl import bootstrap, require
from probe_session_store import (
    CATALOG_SNAPSHOT, SESSION_SNAPSHOT, MIGRATION as SESSION_ID, apply_sessions, fixture_roles as session_roles,
)
from run_stand import Database, ROOT, clean_env

VERSION = "20261217000100_BookingLedgerBaseline"
HISTORY = 'migo_meta."__BookingLedgerMigrationsHistory"'
WRITER = "migo_d3_writer"
ACL = ROOT / "infra/stand/d3-booking-ledger-writer.sql"


def migrate(db, dotnet, *, rejected=False):
    with db.migrator_lease() as secret:
        result = subprocess.run([dotnet, MIGRATOR, "--booking-ledger", db.socket], cwd=ROOT, env=db.env,
                                input=secret+"\n", text=True, capture_output=True, timeout=18)
    db.assert_migrator_revoked()
    require(
        result.returncode != 0 and "применение внутренней книги бронирования" in result.stderr and "SQLSTATE 23514" in result.stderr
        if rejected else result.returncode == 0 and "Внутренняя версия книги бронирования подтверждена." in result.stdout,
        "Opt-in EF миграция D3 вернула неожиданный результат.",
    )


METADATA = """
SELECT jsonb_build_object(
 'tables',(SELECT jsonb_object_agg(c.relname,jsonb_build_array(pg_get_userbyid(c.relowner),c.relrowsecurity,c.relforcerowsecurity))
           FROM pg_class c WHERE c.relnamespace='migo_booking'::regnamespace AND c.relkind='r'),
 'constraints',(SELECT jsonb_agg(jsonb_build_array(c.conname,pg_get_constraintdef(c.oid,false),c.condeferred,c.convalidated)
                             ORDER BY c.conname,c.conrelid)
                FROM pg_constraint c WHERE c.connamespace='migo_booking'::regnamespace),
 'policies',(SELECT jsonb_agg(jsonb_build_array(c.relname,p.polname,pg_get_expr(p.polqual,p.polrelid),
                                              pg_get_expr(p.polwithcheck,p.polrelid)) ORDER BY c.relname,p.polname)
             FROM pg_policy p JOIN pg_class c ON c.oid=p.polrelid WHERE c.relnamespace='migo_booking'::regnamespace)
);
"""


def assert_fixture_role(db):
    require(bootstrap(db, "ограниченная D3 fixture роль", f"""
        SELECT (SELECT NOT (rolsuper OR rolbypassrls OR rolcreatedb OR rolcreaterole OR rolreplication OR rolcanlogin OR rolinherit)
                       AND rolpassword IS NULL AND NOT has_database_privilege(oid,'migo_stand','CONNECT,TEMP,CREATE')
                FROM pg_authid WHERE rolname='{WRITER}')
           AND NOT EXISTS (SELECT FROM pg_auth_members a WHERE a.member='{WRITER}'::regrole OR a.roleid='{WRITER}'::regrole)
           AND has_schema_privilege('{WRITER}','migo_booking','USAGE')
           AND NOT has_schema_privilege('{WRITER}','migo_booking','CREATE')
           AND NOT has_schema_privilege('{WRITER}','migo_extensions','USAGE')
           AND NOT has_schema_privilege('{WRITER}','migo_session_store','USAGE')
           AND has_column_privilege('{WRITER}','migo_booking.snapshot_requirement','during','SELECT')
           AND NOT has_any_column_privilege('{WRITER}','migo_catalog.resource','SELECT,INSERT,UPDATE,REFERENCES')
           AND NOT has_any_column_privilege('{WRITER}','migo_catalog.resource_venue','SELECT,INSERT,UPDATE,REFERENCES')
           AND NOT EXISTS (SELECT FROM pg_class c WHERE c.relnamespace='migo_booking'::regnamespace AND c.relkind='r'
              AND (has_table_privilege('{WRITER}',c.oid,'SELECT,INSERT,UPDATE,DELETE,TRUNCATE,REFERENCES,TRIGGER,MAINTAIN')
                   OR has_any_column_privilege('{WRITER}',c.oid,'UPDATE,REFERENCES,SELECT WITH GRANT OPTION,INSERT WITH GRANT OPTION')))
           AND NOT has_schema_privilege('migo_api','migo_booking','USAGE,CREATE');
        """) == "t", "У D3 не подтверждена ограниченная fixture роль.")


def run_writer(db, dotnet):
    password = secrets.token_hex(24)
    try:
        bootstrap(db, "выдать одноразовый D3 LOGIN после проверок", f"""
            BEGIN; ALTER ROLE {WRITER} LOGIN PASSWORD '{password}';
            GRANT CONNECT ON DATABASE migo_stand TO {WRITER}; COMMIT;
            """)
        result = subprocess.run([dotnet, BOOKING_RACE_PROBE, "--booking-ledger", db.socket], cwd=ROOT, env=db.env,
                                input=password+"\n"+db.owner_password+"\n", text=True, capture_output=True, timeout=24)
        lines = [line for line in result.stdout.splitlines() if line.startswith("Booking ledger D3: ")]
        diagnostic = next((line for line in result.stderr.splitlines()
                           if line.startswith("Booking ledger: ") and len(line)<=210), "без безопасного сообщения")
        require(result.returncode == 0 and len(lines) == 2, f"D3 runtime не подтверждён (код {result.returncode}): {diagnostic}")
        print("\n".join(lines), flush=True)
    finally:
        bootstrap(db, "закрыть одноразовый D3 LOGIN", f"""
            BEGIN; ALTER ROLE {WRITER} NOLOGIN PASSWORD NULL;
            REVOKE CONNECT ON DATABASE migo_stand FROM {WRITER}; COMMIT;
            """)
        require(bootstrap(db, "нет D3 backend", f"""
            SELECT NOT EXISTS (SELECT FROM pg_stat_activity WHERE usename='{WRITER}');
            """) == "t", "Не закрыты физические соединения D3.")
        assert_fixture_role(db)


def assert_no_ledger(db):
    require(bootstrap(db, "нет частичной D3 схемы", "SELECT to_regnamespace('migo_booking') IS NULL;") == "t",
            "Отказ D3 оставил ledger.")
    exists = bootstrap(db, "состояние EF history при отказе", f"SELECT to_regclass('{HISTORY}') IS NOT NULL;")
    if exists == "t":
        require(bootstrap(db, "нет успешного D3 Up", f"SELECT NOT EXISTS (SELECT FROM {HISTORY});") == "t",
                "Отказ D3 оставил успешную версию в EF history.")


def install_extension(db):
    bootstrap(db, "выделенный bootstrap btree_gist 1.8", """
        BEGIN;
        CREATE SCHEMA migo_extensions AUTHORIZATION migo_bootstrap;
        REVOKE ALL ON SCHEMA migo_extensions FROM PUBLIC;
        CREATE EXTENSION btree_gist WITH SCHEMA migo_extensions VERSION '1.8';
        REVOKE ALL ON ALL FUNCTIONS IN SCHEMA migo_extensions FROM PUBLIC;
        GRANT USAGE ON SCHEMA migo_extensions TO migo_owner;
        COMMIT;
        """)


def migrate_and_check(db, dotnet):
    before_catalog = json.loads(bootstrap(db, "снимок 102-01", CATALOG_SNAPSHOT))
    before_sessions = json.loads(bootstrap(db, "снимок отдельной D1", SESSION_SNAPSHOT))
    require(before_sessions["version"] == SESSION_ID, "D1 проверка сосуществования не подтверждена.")
    migrate(db, dotnet, rejected=True)
    assert_no_ledger(db)
    install_extension(db)
    # Доказать fail-closed у того же Up, пока не выдан ни один LOGIN/грант D3.
    support = "migo_extensions.gbt_uuid_consistent(internal,uuid,smallint,oid,internal)"
    for grant,revoke in (
        ("GRANT USAGE ON SCHEMA migo_extensions TO PUBLIC", "REVOKE USAGE ON SCHEMA migo_extensions FROM PUBLIC"),
        (f"GRANT EXECUTE ON FUNCTION {support} TO PUBLIC", f"REVOKE EXECUTE ON FUNCTION {support} FROM PUBLIC"),
    ):
        bootstrap(db, "синтетический drift ACL extension", grant+";")
        try:
            migrate(db, dotnet, rejected=True)
            assert_no_ledger(db)
        finally:
            bootstrap(db, "устранить только синтетический drift", revoke+";")
    bootstrap(db, "late EF history guard D3", f"""
        SET ROLE migo_owner;
        CREATE TABLE IF NOT EXISTS {HISTORY} (
             "MigrationId" varchar(150) PRIMARY KEY, "ProductVersion" varchar(32) NOT NULL);
        ALTER TABLE {HISTORY} ADD CONSTRAINT d3_reject_ef_version CHECK ("MigrationId" <> '{VERSION}');
        RESET ROLE;
        """)
    migrate(db, dotnet, rejected=True)
    require(bootstrap(db, "поздний откат D3 таблиц, индексов и истории", f"""
        SELECT to_regnamespace('migo_booking') IS NULL AND NOT EXISTS (SELECT FROM {HISTORY})
          AND (SELECT extversion='1.8' FROM pg_extension WHERE extname='btree_gist');
        """) == "t", "Поздний failure оставил часть книги или изменил отдельную extension.")
    bootstrap(db, "снять fixture history guard", f"ALTER TABLE {HISTORY} DROP CONSTRAINT d3_reject_ef_version;")
    migrate(db, dotnet)
    baseline = json.loads(bootstrap(db, "схема первой D3 версии", METADATA))
    require(baseline["tables"] == {name: ["migo_owner",True,True]
                for name in ("booking","booking_snapshot","snapshot_requirement","allocation")} and
            len([c for c in baseline["constraints"] if c[0] in (
                "d3_current_snapshot","d3_active_is_current","d3_court_required","d3_coach_required","d3_requirement_filled")
                and c[2] and c[3]]) == 5, "Нужна полная FORCE RLS и deferred FK схема D3.")
    migrate(db, dotnet)
    require(json.loads(bootstrap(db, "D3 после второго Up", METADATA)) == baseline
            and json.loads(bootstrap(db, "102-01 неизменён", CATALOG_SNAPSHOT)) == before_catalog
            and json.loads(bootstrap(db, "D1 неизменён", SESSION_SNAPSHOT)) == before_sessions,
            "Повтор Up изменил D3, каталог или D1.")
    require(bootstrap(db, "отдельные истории, никаких runtime grants", f"""
        SELECT (SELECT array_agg("MigrationId") FROM {HISTORY})=ARRAY['{VERSION}']::varchar[]
           AND (SELECT "MigrationId" FROM {CATALOG_HISTORY})='{CATALOG_ID}'
           AND NOT has_schema_privilege('migo_api','migo_booking','USAGE,CREATE')
           AND NOT has_schema_privilege('migo_api','migo_extensions','USAGE,CREATE')
           AND NOT EXISTS (SELECT FROM pg_roles WHERE rolname='{WRITER}');
        """) == "t", "D3 Up изменил старые версии или выдал рабочий доступ.")
    print("Booking ledger D3: closed btree_gist 1.8 prerequisite, schema/routine PUBLIC drift rejected, late EF rollback, two idempotent applies, "
          "separate history, untouched catalog and D1, no runtime grants.", flush=True)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--pg-bin", type=Path, default=Path("/usr/lib/postgresql/18/bin"))
    parser.add_argument("--dotnet", default="dotnet")
    args = parser.parse_args()
    if (os.name != "posix" or os.uname().sysname != "Linux" or os.geteuid() == 0 or
            not MIGRATOR.is_file() or not BOOKING_RACE_PROBE.is_file()):
        parser.error("Нужны непривилегированный Linux, PG18 и Release мигратора/пробы.")
    def interrupted(_signal, _frame):
        raise KeyboardInterrupt

    signal.signal(signal.SIGTERM, interrupted)
    try:
        with tempfile.TemporaryDirectory(prefix="migo-stand-") as folder:
            location = Path(folder)
            db = Database(args.pg_bin.resolve(), location, clean_env())
            db.initialize()
            with db.start():
                cluster_marker(db)
                db.bootstrap()
                db.migrate(args.dotnet, MIGRATOR, prove_failure=False)
                apply_catalog(db, args.dotnet)
                fixtures(db)
                session_roles(db)
                apply_sessions(db, args.dotnet)
                migrate_and_check(db, args.dotnet)
                bootstrap(db, "обособить тестового D3 writer", f"""
                    CREATE ROLE {WRITER} NOLOGIN NOINHERIT NOSUPERUSER NOBYPASSRLS NOCREATEDB NOCREATEROLE NOREPLICATION;
                    """, database="postgres")
                bootstrap(db, "fixture политики и минимальные колонки", "BEGIN; SET LOCAL ROLE migo_owner;\n"+
                          ACL.read_text(encoding="utf-8")+"\nCOMMIT;")
                assert_fixture_role(db)
                run_writer(db, args.dotnet)
        require(not location.exists(), "Кластер D3 не удалён.")
        print("Booking ledger D3: disposable cluster and temporary identity removed.", flush=True)
    except KeyboardInterrupt:
        raise SystemExit(130) from None
    except (OSError, RuntimeError, ValueError, subprocess.SubprocessError) as error:
        raise SystemExit(str(error)) from None


if __name__ == "__main__":
    main()
