"""Репетиция первой миграции каталога только в собственной одноразовой PostgreSQL 18."""
import argparse
import json
import os
from pathlib import Path
import signal
import subprocess
import tempfile

from run_stand import BASELINE_ID, Database, ROOT, clean_env
from catalog_time_proof import verify_catalog_time
from availability_ledger_proof import verify_availability_ledger
from booking_write_isolation import verify_booking_write_isolation
from persistent_authority_proof import verify_persistent_authority

CATALOG_ID = "20261216000200_CatalogBaseline"
POOL_PROBE = ROOT / "tests/catalog-pool/bin/Release/net10.0/MiGO.Catalog.PoolProbe.dll"
SCHEDULE_READ_PROBE = ROOT / "tests/schedule-read/bin/Release/net10.0/MiGO.Schedule.ReadProbe.dll"
BOOKING_RACE_PROBE = ROOT / "tests/booking-race/bin/Release/net10.0/MiGO.Booking.RaceProbe.dll"
CATALOG_HISTORY = 'migo_meta."__CatalogMigrationsHistory"'
MIGRATOR = ROOT / "src/migrations/bin/Release/net10.0/MiGO.Stand.Migrations.dll"
A = "10000000-0000-0000-0000-000000000001"
B = "10000000-0000-0000-0000-000000000002"
A1 = "20000000-0000-0000-0000-000000000001"  # Такой же локальный ID у B1.
A2 = "20000000-0000-0000-0000-000000000002"
COURT = "30000000-0000-0000-0000-000000000001"
COURT2 = "30000000-0000-0000-0000-000000000002"
COACH = "30000000-0000-0000-0000-000000000003"
B_ONLY = "30000000-0000-0000-0000-000000000004"
TABLES = ("tenant", "venue", "resource", "resource_venue")


def sql(db, role, label, statement, *, rejected=None):
    result = db.psql(role, "migo_stand", sql=statement, timeout=12)
    if rejected is not None:
        if result.returncode == 0 or rejected not in result.stderr:
            raise RuntimeError(f"Не доказан отказ {rejected}: {label}.")
    elif result.returncode:
        # Только одноразовые данные; пароль/DSN не входят ни в SQL, ни в сообщение.
        raise RuntimeError(f"Не прошла проверка «{label}»: {result.stderr.strip()}")
    return result.stdout.strip()


def require(condition, explanation):
    if not condition:
        raise RuntimeError(explanation)


def owner_sql(db, label, statement, *, tenant=None, rejected=None):
    # SET ROLE вызван контрольным bootstrap только внутри своего лабораторного кластера.
    scope = "" if tenant is None else f"SET LOCAL migo.tenant_id = '{tenant}';"
    return sql(db, "migo_bootstrap", label,
        f"BEGIN; SET LOCAL ROLE migo_owner; {scope}\n{statement}\n{'ROLLBACK' if rejected else 'COMMIT'};",
        rejected=rejected)


def apply_catalog(db, dotnet, *, forced_failure=False):
    with db.migrator_lease() as password:
        result = subprocess.run(
            [dotnet, MIGRATOR, "--catalog", db.socket], input=password + "\n", env=db.env,
            cwd=ROOT, text=True, capture_output=True, timeout=20,
        )
    db.assert_migrator_revoked()
    if forced_failure:
        require(result.returncode != 0 and "применение каталога" in result.stderr and "SQLSTATE 23514" in result.stderr,
                f"Не подтверждён ожидаемый отказ записи версии каталога: {result.stderr.strip()}")
    else:
        require(result.returncode == 0 and "Каталог подтверждён." in result.stdout,
                f"Каталог не применился: {result.stderr.strip()}")


def migration_lifecycle(db, dotnet):
    db.bootstrap()
    db.migrate(dotnet, MIGRATOR, prove_failure=False)
    require(db.bootstrap_sql("SELECT to_regnamespace('migo_catalog') IS NULL;") == "t",
            "Техническая baseline неожиданно создала каталог.")
    # Контрольное ограничение ломает только последнюю запись EF уже после выполнения Up.
    owner_sql(db, "сторожевой CHECK истории", f"""
        CREATE TABLE {CATALOG_HISTORY} (
            "MigrationId" varchar(150) PRIMARY KEY,
            "ProductVersion" varchar(32) NOT NULL,
            CHECK ("MigrationId" <> '{CATALOG_ID}')
        );
    """)
    apply_catalog(db, dotnet, forced_failure=True)
    require(db.bootstrap_sql(f"""
        SELECT to_regnamespace('migo_catalog') IS NULL
           AND NOT EXISTS (SELECT 1 FROM {CATALOG_HISTORY})
           AND (SELECT count(*) FROM migo_meta."__EFMigrationsHistory") = 1;
    """) == "t", "После позднего отказа остался DDL каталога или запись версии.")
    print("Catalog rollback: поздний отказ записи EF (23514), схема/RLS/ACL не остались, версия каталога не записана.")
    owner_sql(db, "удаление лабораторного сторожа", f"DROP TABLE {CATALOG_HISTORY};")

    for _ in range(2):
        apply_catalog(db, dotnet)
    require(db.bootstrap_sql(f'SELECT "MigrationId" FROM {CATALOG_HISTORY};') == CATALOG_ID,
            "Два применения не дали ровно одну ожидаемую версию каталога.")
    require(db.bootstrap_sql('SELECT "MigrationId" FROM migo_meta."__EFMigrationsHistory";') == BASELINE_ID,
            "Отдельная техническая история изменилась.")
    print("Catalog EF: два применения, одна продуктовая версия и одна неизменная техническая baseline.")


def fixtures(db):
    for tenant, site, zone in ((A, A1, "Europe/Berlin"), (B, A1, "UTC")):
        owner_sql(db, "организация, площадка, корт и тренер", f"""
            INSERT INTO migo_catalog.tenant (id) VALUES ('{tenant}');
            INSERT INTO migo_catalog.venue (tenant_id,id,timezone_name) VALUES ('{tenant}','{site}','{zone}');
            INSERT INTO migo_catalog.resource (tenant_id,id,kind,court_venue_id) VALUES
                ('{tenant}','{COURT}','court','{site}'), ('{tenant}','{COACH}','coach',NULL);
            INSERT INTO migo_catalog.resource_venue (tenant_id,venue_id,resource_id,kind) VALUES
                ('{tenant}','{site}','{COURT}','court'), ('{tenant}','{site}','{COACH}','coach');
        """, tenant=tenant)
    owner_sql(db, "вторая площадка первого клуба и тот же тренер", f"""
        INSERT INTO migo_catalog.venue (tenant_id,id,timezone_name) VALUES ('{A}','{A2}','Asia/Novosibirsk');
        INSERT INTO migo_catalog.resource (tenant_id,id,kind,court_venue_id) VALUES ('{A}','{COURT2}','court','{A2}');
        INSERT INTO migo_catalog.resource_venue (tenant_id,venue_id,resource_id,kind) VALUES
            ('{A}','{A2}','{COURT2}','court'), ('{A}','{A2}','{COACH}','coach');
    """, tenant=A)
    owner_sql(db, "контрольный ресурс только второго клуба", f"""
        INSERT INTO migo_catalog.resource (tenant_id,id,kind) VALUES ('{B}','{B_ONLY}','coach');
        INSERT INTO migo_catalog.resource_venue (tenant_id,venue_id,resource_id,kind) VALUES
            ('{B}','{A1}','{B_ONLY}','coach');
    """, tenant=B)


def verify_acl(db):
    expected = "\n".join(sorted(TABLES))
    require(db.bootstrap_sql("""
        SELECT c.relname FROM pg_class AS c
        JOIN pg_namespace AS n ON n.oid = c.relnamespace
        WHERE n.nspname='migo_catalog' AND c.relkind='r'
          AND c.relrowsecurity AND c.relforcerowsecurity
          AND pg_get_userbyid(c.relowner)='migo_owner'
          AND NOT EXISTS (SELECT 1 FROM aclexplode(coalesce(c.relacl,acldefault('r',c.relowner)))
                          WHERE grantee = 0)
        ORDER BY c.relname;
    """) == expected, "Не все четыре таблицы имеют RLS/FORCE, ожидаемого владельца и закрытый PUBLIC.")
    require(db.bootstrap_sql("""
        SELECT count(*)=4 FROM pg_policies
        WHERE schemaname='migo_catalog' AND policyname='tenant_isolation'
          AND cmd='ALL' AND qual IS NOT NULL AND with_check IS NOT NULL
          AND roles @> ARRAY['migo_api','migo_owner']::name[] AND cardinality(roles)=2;
    """) == "t", "Нет полной политики USING/WITH CHECK для всех четырёх таблиц.")
    require(db.bootstrap_sql("""
        SELECT pg_get_userbyid(n.nspowner) = 'migo_owner'
          AND NOT EXISTS (SELECT 1 FROM aclexplode(coalesce(n.nspacl,acldefault('n',n.nspowner))) WHERE grantee=0)
          AND NOT EXISTS (SELECT 1 FROM pg_auth_members WHERE member = 'migo_api'::regrole)
          AND NOT pg_has_role('migo_api','migo_owner','SET')
          AND NOT pg_has_role('migo_api','migo_migrator','SET')
          AND EXISTS (SELECT 1 FROM pg_roles WHERE rolname='migo_owner' AND NOT rolcanlogin
                      AND NOT rolsuper AND NOT rolbypassrls)
          AND EXISTS (SELECT 1 FROM pg_roles WHERE rolname='migo_api' AND rolcanlogin
                      AND NOT rolsuper AND NOT rolbypassrls AND NOT rolcreatedb AND NOT rolcreaterole
                      AND NOT rolreplication AND NOT rolinherit)
          AND EXISTS (SELECT 1 FROM pg_auth_members WHERE member='migo_migrator'::regrole
                      AND roleid='migo_owner'::regrole AND set_option AND NOT inherit_option AND NOT admin_option)
          AND NOT has_schema_privilege('migo_api','migo_catalog','CREATE')
          AND NOT has_database_privilege('migo_api','migo_stand','CREATE,TEMPORARY')
          AND NOT has_schema_privilege('migo_api','public','CREATE,USAGE')
          AND NOT EXISTS (
              SELECT 1 FROM pg_class c WHERE c.relnamespace=n.oid AND relkind='r'
              AND (NOT has_table_privilege('migo_api',c.oid,'SELECT')
                OR has_table_privilege('migo_api',c.oid,'INSERT,UPDATE,DELETE,TRUNCATE,TRIGGER,REFERENCES,MAINTAIN')
                OR has_table_privilege('migo_api',c.oid,'SELECT WITH GRANT OPTION'))
          )
        FROM pg_namespace n WHERE nspname='migo_catalog';
    """) == "t", "Владелец или эффективные разрешения каталога не совпали с инвентарём.")
    require(sql(db, "migo_bootstrap", "default grants на новые объекты своей схемы", """
        BEGIN;
        SET LOCAL ROLE migo_owner;
        CREATE FUNCTION migo_catalog.catalog_default() RETURNS boolean LANGUAGE sql AS 'SELECT true';
        CREATE TABLE migo_catalog.catalog_default_probe(id integer);
        SELECT NOT has_function_privilege('migo_api','migo_catalog.catalog_default()','EXECUTE')
           AND NOT has_table_privilege('migo_api','migo_catalog.catalog_default_probe','SELECT');
        ROLLBACK;
    """) == "t", "Новый объект неожиданно получает лишний default grant.")

    for label, statement in (
        ("создание схемы", "CREATE SCHEMA catalog_forbidden"),
        ("создание таблицы", "CREATE TABLE migo_catalog.forbidden (id integer)"),
        ("изменение DDL", "ALTER TABLE migo_catalog.venue DISABLE ROW LEVEL SECURITY"),
        ("TRUNCATE", "TRUNCATE migo_catalog.resource_venue"),
        ("SET ROLE", "SET ROLE migo_owner"),
        ("чтение миграционной истории", f"SELECT * FROM {CATALOG_HISTORY}"),
        ("закрытая функция", "SELECT migo_catalog.valid_iana_zone('UTC')"),
        ("прямая запись даже в своём клубе", f"INSERT INTO migo_catalog.tenant (id) VALUES ('{A}')"),
    ):
        sql(db, "migo_api", label, f"BEGIN; SET LOCAL migo.tenant_id = '{A}'; {statement}; ROLLBACK;",
            rejected="42501")
    print("Catalog ACL: 4 FORCE RLS, owner NOLOGIN, API SELECT only, no DDL/TRUNCATE/SET/member/history.")


RUNTIME_SNAPSHOT = """
SELECT json_build_object(
  'backend', pg_backend_pid(),
  'tenant', ARRAY(SELECT id FROM migo_catalog.tenant ORDER BY id),
  'venue', ARRAY(SELECT json_build_array(tenant_id,id,timezone_name) FROM migo_catalog.venue ORDER BY tenant_id,id),
  'resource', ARRAY(SELECT json_build_array(tenant_id,id,kind,court_venue_id) FROM migo_catalog.resource ORDER BY tenant_id,id),
  'resource_venue', ARRAY(SELECT json_build_array(tenant_id,venue_id,resource_id,kind,court_venue_id)
                         FROM migo_catalog.resource_venue ORDER BY tenant_id,venue_id,resource_id)
);
"""


def expected_runtime():
    none = {table: [] for table in TABLES}
    club_a = {
        "tenant": [A],
        "venue": [[A, A1, "Europe/Berlin"], [A, A2, "Asia/Novosibirsk"]],
        "resource": [[A, COURT, "court", A1], [A, COURT2, "court", A2], [A, COACH, "coach", None]],
        "resource_venue": [[A, A1, COURT, "court", A1], [A, A1, COACH, "coach", None],
                           [A, A2, COURT2, "court", A2], [A, A2, COACH, "coach", None]],
    }
    club_b = {
        "tenant": [B],
        "venue": [[B, A1, "UTC"]],
        "resource": [[B, COURT, "court", A1], [B, COACH, "coach", None], [B, B_ONLY, "coach", None]],
        "resource_venue": [[B, A1, COURT, "court", A1], [B, A1, COACH, "coach", None],
                           [B, A1, B_ONLY, "coach", None]],
    }
    return none, club_a, club_b


def visible_rows(snapshot):
    return {key: value for key, value in snapshot.items() if key != "backend"}


def verify_runtime_snapshots(clean, sequence):
    none, club_a, club_b = expected_runtime()
    require(visible_rows(clean) == none, "Чистая сессия API видит строки.")
    require([visible_rows(snapshot) for snapshot in sequence] == [none, club_a, none, club_b, none, none, none]
            and all(type(snapshot.get("backend")) is int and snapshot["backend"] > 0 for snapshot in sequence)
            and len({snapshot["backend"] for snapshot in sequence}) == 1,
            "Неверный состав RLS/контекста после commit или rollback; счётчика строк недостаточно.")


def verify_isolation(db):
    snapshot = RUNTIME_SNAPSHOT
    clean = json.loads(sql(db, "migo_api", "чистая сессия API", snapshot))
    sequence = sql(db, "migo_api", "контексты одной сессии", f"""
        {snapshot}
        BEGIN; SET LOCAL migo.tenant_id = '{A}'; {snapshot} COMMIT;
        {snapshot}
        BEGIN; SET LOCAL migo.tenant_id = '{B}'; {snapshot} ROLLBACK;
        {snapshot}
        BEGIN; SET LOCAL migo.tenant_id = 'not-a-uuid'; {snapshot} ROLLBACK;
        BEGIN; SET LOCAL migo.tenant_id = ''; {snapshot} ROLLBACK;
    """)
    verify_runtime_snapshots(clean, [json.loads(line) for line in sequence.splitlines()])
    none, _, _ = expected_runtime()
    require(visible_rows(json.loads(owner_sql(db, "владелец под FORCE без контекста", snapshot))) == none,
            "Владелец обошёл FORCE в обычном запросе.")

    owner_sql(db, "WITH CHECK без контекста",
              f"INSERT INTO migo_catalog.tenant (id) VALUES ('{A1}');", rejected="42501")
    owner_sql(db, "WITH CHECK существующего чужого клуба", f"""
        INSERT INTO migo_catalog.venue (tenant_id,id,timezone_name) VALUES ('{B}','{A2}','UTC');
    """, tenant=A, rejected="42501")
    for invalid_zone in ("MSK", "Europe/Unknown"):
        owner_sql(db, "сокращение или отсутствующее в IANA имя", f"""
            INSERT INTO migo_catalog.venue (tenant_id,id,timezone_name) VALUES ('{A}','{B_ONLY}','{invalid_zone}');
        """, tenant=A, rejected="23514")
    for tenant, venue, resource, kind in ((A, A1, B_ONLY, "coach"), (B, A2, COACH, "coach"),
                                          (A, A2, COURT, "court"), (A, A2, COURT, "coach")):
        owner_sql(db, "чужой составной FK или неверный тип/площадка корта", f"""
            INSERT INTO migo_catalog.resource_venue (tenant_id,venue_id,resource_id,kind)
            VALUES ('{tenant}','{venue}','{resource}','{kind}');
        """, tenant=tenant, rejected="23503")
    print("Catalog runtime: clean/invalid/empty scope denied, exact tenant/venue/resource/resource_venue A1/A2/B under app LOGIN and one backend, WITH CHECK/FK denied.")


def verify_npgsql_pool(db, dotnet):
    # Та же учебная роль API, но отдельный процесс: не запускает миграции и не получает пароль владельца.
    proof = subprocess.run(
        [dotnet, POOL_PROBE, db.socket], cwd=ROOT, env=db.env,
        input=db.app_password + "\n", text=True, capture_output=True, timeout=22,
    )
    require(proof.returncode == 0 and "rebuilt backend verified" in proof.stdout,
            f"Независимая проба Npgsql/EF не прошла: {proof.stderr.strip()}")
    print(proof.stdout.strip(), flush=True)


def verify_schedule_read(db, dotnet):
    # Отдельный тестовый процесс только на своём сокете. Пароль bootstrap не попадает в env/argv/API.
    proof = subprocess.run(
        [dotnet, SCHEDULE_READ_PROBE, db.socket], cwd=ROOT, env=db.env,
        input=db.owner_password + "\n", text=True, capture_output=True, timeout=24,
    )
    require(proof.returncode == 0 and "fixture schema removed" in proof.stdout,
            f"Проба чтения расписания не прошла: {proof.stderr.strip()}")
    print(proof.stdout.strip(), flush=True)


def verify_booking_rls_read(db, dotnet, *, with_transport=False):
    fixture = ROOT / "infra/stand/booking-rls-read.sql"
    require(db.bootstrap_sql("SELECT to_regnamespace('booking_read_probe') IS NULL;") == "t",
            "Фикстура пробы чтения уже существует.")
    owner_sql(db, "одноразовая фикстура чтения с FORCE RLS", fixture.read_text(encoding="utf-8"))
    try:
        # Только app пароль через stdin, на приватном Unix-сокете. HTTP не запускается.
        mode = "--booking-rls-transport" if with_transport else "--booking-rls-read"
        proof = subprocess.run(
            [dotnet, SCHEDULE_READ_PROBE, mode, db.socket],
            cwd=ROOT, env=db.env, input=db.app_password + "\n",
            text=True, capture_output=True, timeout=38 if with_transport else 22,
        )
        require(proof.returncode == 0 and "Booking RLS read 105-05B1: app LOGIN and one backend" in proof.stdout
                and (not with_transport or "Booking RLS HTTP 105-05B2: loopback only" in proof.stdout),
                f"Проба чтения через ядро API и RLS не прошла: {proof.stderr.strip()}")
    finally:
        owner_sql(db, "удаление схемы пробы чтения", "DROP SCHEMA booking_read_probe CASCADE;")
        require(db.bootstrap_sql("SELECT to_regnamespace('booking_read_probe') IS NULL;") == "t",
                "Не удалось удалить фикстуру пробы чтения.")
    print(proof.stdout.strip(), flush=True)
    print("Booking RLS read 105-05B1: fixture schema removed.", flush=True)


def verify_booking_race(db, dotnet):
    # В тестовый процесс пароль передаётся только по stdin; доступ API не расширяется.
    proof = subprocess.run(
        [dotnet, BOOKING_RACE_PROBE, db.socket], cwd=ROOT, env=db.env,
        input=db.owner_password + "\n", text=True, capture_output=True, timeout=42,
    )
    require(proof.returncode == 0 and "99 concurrent waiters" in proof.stdout
            and "live PG clock crosses locked expiry" in proof.stdout
            and "real second-resource collision" in proof.stdout and "pre-COMMIT deadline" in proof.stdout
            and "99 unique-key waiters, one effect" in proof.stdout and "rollback handoff" in proof.stdout
            and "fixture schema removed" in proof.stdout,
            f"Конкурентная проба бронирования не прошла: {proof.stderr.strip()}")
    print(proof.stdout.strip(), flush=True)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--pg-bin", type=Path, default=Path("/usr/lib/postgresql/18/bin"))
    parser.add_argument("--dotnet", default="dotnet")
    parser.add_argument("--with-pool", action="store_true", help="Проверить также реальный Npgsql/EF пул под app LOGIN.")
    parser.add_argument("--with-time", action="store_true", help="Проверить IANA/DST, границы суток и временные диапазоны.")
    parser.add_argument("--with-rules", action="store_true", help="Проверить учебные инварианты единой книги.")
    parser.add_argument("--with-schedule-read", action="store_true", help="Проверить SQL-фикстуру чтения расписания.")
    parser.add_argument("--with-booking-race", action="store_true", help="Проверить гонку, состояния и повтор команды на синтетике.")
    parser.add_argument("--with-booking-rls-read", action="store_true",
                        help="Проверить внутреннее чтение A1/A2/B через ядро API и PG18 RLS.")
    parser.add_argument("--with-booking-rls-transport", action="store_true",
                        help="Дополнить пробу чтения тестовым loopback HTTP и сверкой EF/raw.")
    parser.add_argument("--with-booking-rls-write", action="store_true",
                        help="Проверить узкую запись и составную связь под отдельным LOGIN стенда.")
    parser.add_argument("--with-booking-rls-write-lifecycle", action="store_true",
                        help="Дополнить пробу записи отзывом до COMMIT и известным предкоммитным откатом через POST loopback.")
    parser.add_argument("--with-persistent-booking-read", action="store_true",
                        help="Проверить соединённый resolver/auth/RLS путь карточки и сохранение отзыва после перезапуска.")
    parser.add_argument("--with-persistent-booking-move", action="store_true",
                        help="Проверить внутреннюю запись и отзыв в обоих порядках COMMIT под отдельными LOGIN.")
    parser.add_argument("--with-persistent-move-receipt", action="store_true",
                        help="Проверить receipt CAS и read-only сверку после синтетически потерянного результата.")
    args = parser.parse_args()
    if args.with_persistent_move_receipt and not args.with_persistent_booking_move:
        parser.error("--with-persistent-move-receipt требует --with-persistent-booking-move.")
    if args.with_persistent_booking_move and not args.with_persistent_booking_read:
        parser.error("--with-persistent-booking-move требует --with-persistent-booking-read.")
    if args.with_booking_rls_write_lifecycle and not args.with_booking_rls_write:
        parser.error("--with-booking-rls-write-lifecycle требует --with-booking-rls-write.")
    if args.with_booking_rls_transport and not args.with_booking_rls_read:
        parser.error("--with-booking-rls-transport требует --with-booking-rls-read.")
    if os.name != "posix" or os.uname().sysname != "Linux" or os.geteuid() == 0 or not MIGRATOR.is_file():
        parser.error("Нужны непривилегированный пользователь Linux, PostgreSQL 18 и Release мигратора.")

    if args.with_pool and not POOL_PROBE.is_file():
        parser.error("Нужна Release сборка Catalog.PoolProbe.")
    if (args.with_schedule_read or args.with_booking_rls_read or args.with_booking_rls_write
            or args.with_persistent_booking_read) and not SCHEDULE_READ_PROBE.is_file():
        parser.error("Нужна Release сборка Schedule.ReadProbe.")
    if args.with_booking_race and not BOOKING_RACE_PROBE.is_file():
        parser.error("Нужна Release сборка Booking.RaceProbe.")

    def interrupted(_signal, _frame):
        raise KeyboardInterrupt

    signal.signal(signal.SIGTERM, interrupted)
    try:
        with tempfile.TemporaryDirectory(prefix="migo-stand-") as folder:
            location = Path(folder)
            db = Database(args.pg_bin.resolve(), location, clean_env())
            db.initialize()
            with db.start(booking_race=args.with_booking_race):
                migration_lifecycle(db, args.dotnet)
                fixtures(db)
                verify_acl(db)
                verify_isolation(db)
                if args.with_pool:
                    verify_npgsql_pool(db, args.dotnet)
                if args.with_time:
                    verify_catalog_time(db, club_a=A, club_b=B, site_a1=A1, site_a2=A2, trainer=COACH, court_a2=COURT2)
                if args.with_rules:
                    verify_availability_ledger(db, club_a=A, club_b=B, site_a1=A1, site_a2=A2,
                                               court_a1=COURT, court_a2=COURT2, coach=COACH)
                if args.with_schedule_read:
                    verify_schedule_read(db, args.dotnet)
                if args.with_booking_rls_read:
                    verify_booking_rls_read(db, args.dotnet, with_transport=args.with_booking_rls_transport)
                if args.with_booking_rls_write:
                    verify_booking_write_isolation(db, args.dotnet, SCHEDULE_READ_PROBE,
                                                   with_lifecycle=args.with_booking_rls_write_lifecycle)
                if args.with_booking_race:
                    verify_booking_race(db, args.dotnet)
                if args.with_persistent_booking_read:
                    verify_persistent_authority(db, args.dotnet, SCHEDULE_READ_PROBE,
                                                with_move=args.with_persistent_booking_move,
                                                with_receipt=args.with_persistent_move_receipt)
        require(not location.exists(), "Частный кластер каталога не удалён.")
    except KeyboardInterrupt:
        raise SystemExit(130) from None
    except (OSError, RuntimeError, ValueError, subprocess.SubprocessError) as error:
        raise SystemExit(str(error)) from None
    label = "102-01A" + ("/B" if args.with_pool else "") + ("/C" if args.with_time else "")
    print(f"Catalog {label}: synthetic cluster removed, no API write or deployment.")


if __name__ == "__main__":
    main()
