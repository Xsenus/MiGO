"""D1: opt-in EF схема и логическое восстановление сессий в закрытом PG18 Stand."""

import argparse
import json
import os
from pathlib import Path
import secrets
import signal
import subprocess
import tempfile

from check_catalog import A, B, MIGRATOR, SCHEDULE_READ_PROBE, CATALOG_ID, CATALOG_HISTORY, apply_catalog, fixtures
from persistent_move_restore_proof import archive_command, cluster_marker
from probe_resolver_acl import bootstrap, require, sql_result
from run_stand import ROOT, Database, clean_env

MIGRATION = "20261216000300_SessionStoreBaseline"
HISTORY = 'migo_meta."__SessionStoreMigrationsHistory"'
READER = "migo_session_probe_reader"
REVOKER = "migo_session_probe_revoker"
FIXTURE = ROOT / "infra/stand/session-store-proof.sql"

SESSION_SNAPSHOT = """
SELECT jsonb_build_object(
 'admissions', (SELECT jsonb_agg(to_jsonb(m) ORDER BY tenant_id,account_id,admission_id)
                FROM migo_session_store.membership_admission m),
 'sessions', (SELECT jsonb_agg(to_jsonb(s) ORDER BY tenant_id,session_id)
              FROM migo_session_store.verified_session s),
 'version', (SELECT "MigrationId" FROM migo_meta."__SessionStoreMigrationsHistory")
);
"""

CATALOG_SNAPSHOT = """
SELECT jsonb_build_object(
 'tenants', (SELECT jsonb_agg(to_jsonb(t) ORDER BY id) FROM migo_catalog.tenant t),
 'venues', (SELECT jsonb_agg(to_jsonb(v) ORDER BY tenant_id,id) FROM migo_catalog.venue v),
 'resources', (SELECT jsonb_agg(to_jsonb(r) ORDER BY tenant_id,id) FROM migo_catalog.resource r),
 'assignments', (SELECT jsonb_agg(to_jsonb(r) ORDER BY tenant_id,venue_id,resource_id) FROM migo_catalog.resource_venue r),
 'acl', (SELECT jsonb_agg(jsonb_build_array(c.relname,c.relacl,c.relforcerowsecurity) ORDER BY c.relname)
         FROM pg_class c WHERE c.relnamespace='migo_catalog'::regnamespace),
 'functions', (SELECT jsonb_agg(jsonb_build_array(p.proname,p.proacl,pg_get_functiondef(p.oid)) ORDER BY p.proname)
               FROM pg_proc p WHERE p.pronamespace='migo_catalog'::regnamespace),
 'schemaAcl', (SELECT nspacl FROM pg_namespace WHERE nspname='migo_catalog'));
"""


def fixture_roles(db):
    bootstrap(db, "закрытые actors D1", f"""
        CREATE ROLE {READER} NOLOGIN NOINHERIT NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION NOBYPASSRLS;
        CREATE ROLE {REVOKER} NOLOGIN NOINHERIT NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION NOBYPASSRLS;
        """, database="postgres")


def apply_sessions(db, dotnet, *, rejection=None):
    with db.migrator_lease() as password:
        result = subprocess.run([dotnet, MIGRATOR, "--session-store", db.socket], cwd=ROOT, env=db.env,
                                input=password + "\n", text=True, capture_output=True, timeout=18)
    db.assert_migrator_revoked()
    if rejection is not None:
        require(result.returncode != 0 and f"SQLSTATE {rejection}" in result.stderr and
                "применение внутреннего хранилища сессий" in result.stderr,
                "Ожидаемый rollback внутренней миграции D1 не подтверждён.")
    else:
        require(result.returncode == 0 and "Внутренняя версия хранилища сессий подтверждена." in result.stdout,
                "Opt-in Stand миграция D1 не применилась.")


def assert_session_acl(db):
    require(bootstrap(db, "effective D1 ACL и отдельные owners", f"""
        SELECT (SELECT count(*)=2 AND bool_and(NOT (rolsuper OR rolbypassrls OR rolcreatedb OR
                                                    rolcreaterole OR rolreplication OR rolinherit OR rolcanlogin)
                                          AND rolpassword IS NULL
                                          AND NOT has_database_privilege(rolname,'migo_stand','CONNECT,TEMPORARY,CREATE'))
                FROM pg_authid WHERE rolname IN ('{READER}','{REVOKER}'))
           AND NOT EXISTS (SELECT FROM pg_auth_members x JOIN pg_roles r ON r.oid=x.member OR r.oid=x.roleid
                           WHERE r.rolname IN ('{READER}','{REVOKER}'))
           AND (SELECT count(*)=2 AND bool_and(relforcerowsecurity AND relrowsecurity
                                          AND pg_get_userbyid(relowner)='migo_owner')
                FROM pg_class WHERE relnamespace='migo_session_store'::regnamespace AND relkind='r')
           AND (SELECT pg_get_userbyid(nspowner)='migo_owner'
                FROM pg_namespace WHERE nspname='migo_session_store')
           AND (SELECT pg_get_userbyid(datdba)='migo_owner' FROM pg_database WHERE datname=current_database())
           AND NOT has_schema_privilege('{READER}','migo_session_store','CREATE')
           AND NOT has_schema_privilege('{REVOKER}','migo_session_store','CREATE')
           AND NOT has_schema_privilege('{READER}','migo_catalog','USAGE')
           AND NOT has_schema_privilege('{REVOKER}','migo_catalog','USAGE')
           AND NOT has_schema_privilege('migo_api','migo_session_store','USAGE')
           AND NOT has_function_privilege('migo_api','migo_session_store.scope_uuid(text)','EXECUTE')
           AND has_column_privilege('{READER}','migo_session_store.verified_session','session_id','SELECT')
           AND NOT has_table_privilege('{READER}','migo_session_store.verified_session','SELECT,INSERT,UPDATE,DELETE,TRUNCATE,REFERENCES,TRIGGER,MAINTAIN')
           AND NOT has_any_column_privilege('{READER}','migo_session_store.verified_session','INSERT,UPDATE,REFERENCES')
           AND has_column_privilege('{REVOKER}','migo_session_store.verified_session','revoked_at','UPDATE')
           AND has_column_privilege('{REVOKER}','migo_session_store.membership_admission','revoked_at','UPDATE')
           AND NOT has_column_privilege('{REVOKER}','migo_session_store.verified_session','expires_at','UPDATE')
           AND NOT has_column_privilege('{REVOKER}','migo_session_store.verified_session','account_id','UPDATE')
           AND NOT has_table_privilege('{REVOKER}','migo_session_store.verified_session','SELECT,INSERT,UPDATE,DELETE,TRUNCATE,REFERENCES,TRIGGER,MAINTAIN')
           AND NOT EXISTS (
             SELECT FROM (
               SELECT nspacl AS acl FROM pg_namespace WHERE nspname='migo_session_store'
               UNION ALL SELECT relacl FROM pg_class WHERE relnamespace='migo_session_store'::regnamespace
               UNION ALL SELECT a.attacl FROM pg_attribute a JOIN pg_class c ON c.oid=a.attrelid
                   WHERE c.relnamespace='migo_session_store'::regnamespace AND a.attnum>0
               UNION ALL SELECT COALESCE(p.proacl,acldefault('f',p.proowner))
                   FROM pg_proc p WHERE p.pronamespace='migo_session_store'::regnamespace
             ) z CROSS JOIN LATERAL aclexplode(z.acl) a
             WHERE a.grantee=0 OR (a.is_grantable AND a.grantee IN ('{READER}'::regrole,'{REVOKER}'::regrole))
           );
        """) == "t", "Effective grants/ownership/RLS D1 не совпали с fixture контрактом.")


def check_constraints(db, *, restored=False):
    unknown_tenant = "10000000-0000-0000-0000-000000000009"
    actor = "30000000-0000-0000-0000-000000000001"
    known_a_only = "30000000-0000-0000-0000-000000000002"
    admission = "70000000-0000-0000-0000-000000000001"
    known_a_admission = "70000000-0000-0000-0000-000000000002"
    id_one = "50000000-0000-0000-0000-000000000001"
    live_a = "50000000-0000-0000-0000-000000000006" if restored else id_one
    extraneous = "50000000-0000-0000-0000-000000000099"

    def denied(scope, label, statement, code):
        result = db.psql("migo_bootstrap", "migo_stand", sql=f"""
            BEGIN; SET LOCAL ROLE migo_owner; SET LOCAL migo.tenant_id='{scope}';
            {statement}
            ROLLBACK;
            """, timeout=8)
        sql_result(result, label, expected_failure=code)

    denied(unknown_tenant, "FK admission требует существующий tenant", f"""
        INSERT INTO migo_session_store.membership_admission(tenant_id,account_id,admission_id)
        VALUES ('{unknown_tenant}','{actor}','{admission}');
        """, "23503")
    insert = """INSERT INTO migo_session_store.verified_session
                   (tenant_id,account_id,admission_id,session_id,starts_at,expires_at)"""
    denied(B, "FK scope не привязывает к A admission", f"""
        {insert} VALUES ('{B}','{known_a_only}','{known_a_admission}','{extraneous}',
                         clock_timestamp(),clock_timestamp()+interval '1 hour');
        """, "23503")
    denied(B, "не переиспользуется глобальный handle сессии A", f"""
        {insert} VALUES ('{B}','{actor}','{admission}','{id_one}',
                         clock_timestamp(),clock_timestamp()+interval '1 hour');
        """, "23505")
    denied(A, "время окончания должно быть конечным", f"""
        {insert} VALUES ('{A}','{actor}','{admission}','{extraneous}',clock_timestamp(),'infinity');
        """, "23514")
    denied(A, "нельзя продлить окно вместе с revoke", f"""
        UPDATE migo_session_store.verified_session SET expires_at=expires_at+interval '1 hour', revoked_at=clock_timestamp()
        WHERE session_id='{live_a}';
        """, "23514")
    denied(A, "нельзя заменить аккаунт даже при подходящем FK", f"""
        UPDATE migo_session_store.verified_session SET account_id='{known_a_only}', admission_id='{known_a_admission}',
            revoked_at=clock_timestamp() WHERE session_id='{live_a}';
        """, "23514")


def verify_runtime(db, dotnet, *, restored=False):
    active_roles = [READER, REVOKER]
    passwords = [secrets.token_hex(24) for _ in active_roles]
    try:
        bootstrap(db, "выдача ограниченных D1 LOGIN", "BEGIN;" + "".join(
            f"ALTER ROLE {name} LOGIN PASSWORD '{password}'; GRANT CONNECT ON DATABASE migo_stand TO {name};"
            for name, password in zip(active_roles, passwords, strict=True)
        ) + "COMMIT;")
        marker = "Durable session D1: new process" if restored else "Durable session D1: distinct scoped reader"
        result = subprocess.run(
            [dotnet, SCHEDULE_READ_PROBE, "--session-store-restored" if restored else "--session-store-live", db.socket],
            cwd=ROOT, env=db.env, input="\n".join(passwords + ([] if restored else [db.owner_password])) + "\n",
            text=True, capture_output=True, timeout=21,
        )
        line = next((item for item in result.stdout.splitlines() if item.startswith(marker)), None)
        diagnostic = next((item for item in result.stderr.splitlines()
                           if item.startswith("Durable session: ") and len(item) <= 190), "без безопасного сообщения")
        require(result.returncode == 0 and line is not None, f"D1 приёмочная проверка не прошла: {diagnostic}")
        print(line, flush=True)
    finally:
        bootstrap(db, "отзыв временных D1 LOGIN", f"""
            BEGIN; ALTER ROLE {READER} NOLOGIN PASSWORD NULL; ALTER ROLE {REVOKER} NOLOGIN PASSWORD NULL;
            REVOKE CONNECT ON DATABASE migo_stand FROM {READER},{REVOKER}; COMMIT;
            """)
        require(bootstrap(db, "подтверждение закрытия D1 actors", f"""
            SELECT NOT EXISTS (SELECT FROM pg_authid
               WHERE rolname IN ('{READER}','{REVOKER}') AND (rolcanlogin OR rolpassword IS NOT NULL
                  OR has_database_privilege(rolname,'migo_stand','CONNECT')))
               AND NOT EXISTS (SELECT FROM pg_stat_activity WHERE usename IN ('{READER}','{REVOKER}'));
            """) == "t", "После D1 остались actor LOGIN или сессии.")


def verify_restore(source, dotnet):
    source_marker = cluster_marker(source)
    expected = json.loads(bootstrap(source, "устойчивый снимок source D1", SESSION_SNAPSHOT))
    require(expected["version"] == MIGRATION and len(expected["admissions"]) == 4 and len(expected["sessions"]) == 6,
            "Не подтверждён точный объём исходного сценария D1.")
    with tempfile.TemporaryDirectory(prefix="migo-stand-") as folder:
        target_path = Path(folder)
        target = Database(source.bin, target_path, source.env)
        archive = target_path / "d1-fixture.dump"
        archive_command(source, "D1 custom dump", "pg_dump", "--format=custom", "--file", archive)
        require(archive.stat().st_mode & 0o777 == 0o600, "Логический архив D1 должен быть закрыт.")
        target.initialize()
        with target.start():
            require(cluster_marker(target) != source_marker, "D1 требует отдельный новый PostgreSQL.")
            bootstrap(target, "пустая restore DB без рабочих LOGIN", """
                CREATE ROLE migo_owner NOLOGIN;
                CREATE ROLE migo_migrator NOLOGIN NOINHERIT;
                GRANT migo_owner TO migo_migrator WITH INHERIT FALSE, SET TRUE, ADMIN FALSE;
                CREATE ROLE migo_api NOLOGIN NOINHERIT;
                CREATE DATABASE migo_stand TEMPLATE template0 OWNER migo_owner;
                REVOKE ALL ON DATABASE migo_stand,postgres,template1 FROM PUBLIC;
                GRANT CONNECT ON DATABASE migo_stand TO migo_api;
                """, database="postgres")
            fixture_roles(target)
            require(bootstrap(target, "проверка пустого D1 назначения", """
                SELECT NOT EXISTS (SELECT FROM pg_namespace WHERE left(nspname,5)='migo_');
                """) == "t", "D1 назначение не пустое до restore.")
            archive_command(target, "D1 restore", "pg_restore", "--single-transaction", "--exit-on-error", archive)
            assert_session_acl(target)
            require(json.loads(bootstrap(target, "восстановленный снимок D1", SESSION_SNAPSHOT)) == expected,
                    "Точный снимок срока, отзыва и инкарнаций после restore не совпал.")
            # Тот же активный набор отрицаний после restore: не полагаемся на успешно прочитанные строки.
            check_constraints(target, restored=True)
            verify_runtime(target, dotnet, restored=True)
            require(json.loads(bootstrap(target, "read-only restored D1", SESSION_SNAPSHOT)) == expected and
                    json.loads(bootstrap(source, "source D1 неизменён", SESSION_SNAPSHOT)) == expected,
                    "Восстановление или сверка изменила исходные авторизационные факты.")
    require(not target_path.exists(), "Временные кластер и архив D1 не удалены.")
    print("Durable session D1: custom restore into empty PostgreSQL cluster, exact rows/ACL, active FK and immutable constraints, source unchanged and target removed.")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--pg-bin", type=Path, default=Path("/usr/lib/postgresql/18/bin"))
    parser.add_argument("--dotnet", default="dotnet")
    args = parser.parse_args()
    if (os.name != "posix" or os.uname().sysname != "Linux" or os.geteuid() == 0 or
            not MIGRATOR.is_file() or not SCHEDULE_READ_PROBE.is_file()):
        parser.error("Нужны непривилегированный Linux, PostgreSQL 18 и Release сборка Stand.")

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
                fixture_roles(db)
                apply_sessions(db, args.dotnet, rejection="23514")  # 102-01 ещё нет.
                require(bootstrap(db, "отказ без 102-01", "SELECT to_regnamespace('migo_session_store') IS NULL;") == "t",
                        "Схема осталась после отсутствующей зависимости.")
                apply_catalog(db, args.dotnet)
                fixtures(db)
                initial = json.loads(bootstrap(db, "исходный каталог D1", CATALOG_SNAPSHOT))
                bootstrap(db, "поздний контроль журнала EF D1", f"""
                    SET ROLE migo_owner;
                    CREATE TABLE IF NOT EXISTS {HISTORY} (
                        "MigrationId" varchar(150) PRIMARY KEY, "ProductVersion" varchar(32) NOT NULL);
                    ALTER TABLE {HISTORY} ADD CONSTRAINT d1_reject_version CHECK ("MigrationId" <> '{MIGRATION}');
                    RESET ROLE;
                    """)
                apply_sessions(db, args.dotnet, rejection="23514")
                require(bootstrap(db, "откат сессий и ACL", f"""
                    SELECT to_regnamespace('migo_session_store') IS NULL AND NOT EXISTS (SELECT FROM {HISTORY});
                    """) == "t", "DDL остался после позднего отказа EF history.")
                bootstrap(db, "снять fixture history guard", f"ALTER TABLE {HISTORY} DROP CONSTRAINT d1_reject_version;")
                apply_sessions(db, args.dotnet)
                apply_sessions(db, args.dotnet)
                require(bootstrap(db, "отдельные EF версии", f"""
                    SELECT (SELECT array_agg("MigrationId") FROM {HISTORY})=ARRAY['{MIGRATION}']::varchar[]
                           AND (SELECT "MigrationId" FROM {CATALOG_HISTORY})='{CATALOG_ID}';
                    """) == "t", "Нет единственной идемпотентной версии D1 и неизменного 102-01.")
                require(json.loads(bootstrap(db, "отдельный opt-in Up", CATALOG_SNAPSHOT)) == initial,
                        "Снимок существующего каталога изменился.")
                print("Durable session D1: explicit separate EF history; missing catalog and late history rejection, "
                      "two idempotent applies and unchanged catalog snapshot.", flush=True)
                bootstrap(db, "искусственные D1 факты и revoke grants", f"""
                    BEGIN; SET LOCAL ROLE migo_owner;
                    {FIXTURE.read_text(encoding='utf-8')}
                    COMMIT;
                    """)
                assert_session_acl(db)
                check_constraints(db)
                print("Durable session D1: PostgreSQL rejects foreign scope FK, reused session id, infinite TTL, "
                      "relinking and expiry extension.", flush=True)
                verify_runtime(db, args.dotnet)
                verify_restore(db, args.dotnet)
        require(not location.exists(), "Исходный временный кластер D1 не удалён.")
    except KeyboardInterrupt:
        raise SystemExit(130) from None
    except (OSError, RuntimeError, ValueError, subprocess.SubprocessError) as error:
        raise SystemExit(str(error)) from None


if __name__ == "__main__":
    main()
