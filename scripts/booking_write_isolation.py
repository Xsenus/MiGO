"""Отдельный LOGIN и схема только для одноразового кластера check_catalog."""

import json
import secrets
import subprocess

from run_stand import ROOT

FIXTURE = ROOT / "infra/stand/booking-rls-write.sql"


def verify_booking_write_isolation(db, dotnet, probe, *, with_lifecycle=False):
    if db.bootstrap_sql("""
        SELECT to_regnamespace('booking_write_probe') IS NULL
            AND NOT EXISTS (SELECT FROM pg_roles WHERE rolname = 'migo_b3_writer');
        """) != "t":
        raise RuntimeError("У пробы B3 уже есть роль или схема.")

    password = secrets.token_hex(24)
    # Пароль узкого LOGIN только в stdin setup и пробы, не в журнале, аргументах и окружении.
    # Вся подготовка одной транзакцией: неудачный DDL не оставляет доступ.
    db.bootstrap_sql(f"""
        BEGIN;
        CREATE ROLE migo_b3_writer LOGIN NOINHERIT NOSUPERUSER NOCREATEROLE NOCREATEDB
            NOREPLICATION NOBYPASSRLS PASSWORD '{password}';
        GRANT CONNECT ON DATABASE migo_stand TO migo_b3_writer;
        SET LOCAL ROLE migo_owner;
        {FIXTURE.read_text(encoding="utf-8")}
        COMMIT;
        """)

    def run_proof(mode, expected_message, timeout):
        result = subprocess.run(
            [dotnet, probe, mode, db.socket], cwd=ROOT, env=db.env, input=password + "\n",
            text=True, capture_output=True, timeout=timeout,
        )
        if result.returncode or expected_message not in result.stdout:
            # Дочерний режим выводит только безопасные коды, labels и типы ошибок.
            raise RuntimeError(f"Проба записи не прошла ({mode}): {result.stderr.strip()}")
        return result.stdout.strip()

    def require_snapshot(item_a1, item_b1):
        # Независимый наблюдатель сверяет весь снимок, а не только строки, видимые tenant.
        raw = db.bootstrap_sql("""
            SELECT json_build_object(
                'bookings', ARRAY(
                    SELECT json_build_array(tenant_id::text, venue_id::text, id, item_id)
                    FROM booking_write_probe.booking ORDER BY tenant_id, venue_id, id
                ),
                'items', ARRAY(
                    SELECT json_build_array(tenant_id::text, venue_id::text, id)
                    FROM booking_write_probe.item ORDER BY tenant_id, venue_id, id
                )
            );
            """)

        def keyed(rows):
            return [[f"10000000-0000-0000-0000-{tenant:012d}", f"20000000-0000-0000-0000-{venue:012d}", *tail]
                    for tenant, venue, *tail in rows]

        expected = {
            "bookings": keyed([(1, 1, 1, item_a1), (1, 1, 2, 1), (1, 2, 1, 3), (2, 1, 1, item_b1), (2, 1, 2, 4)]),
            "items": keyed([(1, 1, 1), (1, 1, 2), (1, 2, 1), (1, 2, 3), (2, 1, 1), (2, 1, 4)]),
        }
        if json.loads(raw) != expected:
            raise RuntimeError("Независимый полный снимок не совпал: откат или границы связи не доказаны.")

    try:
        b3 = run_proof("--booking-rls-write", "Booking RLS write 105-05B3: one restricted LOGIN/backend", 22)
        require_snapshot(2, 4)
        if with_lifecycle:
            b4 = run_proof("--booking-rls-write-lifecycle", "Booking RLS POST 105-05B4: revoked after real UPDATE", 38)
            require_snapshot(1, 1)
    finally:
        # Сначала закрыть новые подключения. Не полагаемся только на штатное завершение клиента.
        db.bootstrap_sql("""
            BEGIN;
            ALTER ROLE migo_b3_writer NOLOGIN PASSWORD NULL;
            REVOKE CONNECT ON DATABASE migo_stand FROM migo_b3_writer;
            COMMIT;
            """)
        if db.bootstrap_sql("""
            SELECT NOT rolcanlogin AND rolpassword IS NULL
                AND NOT has_database_privilege('migo_b3_writer', 'migo_stand', 'CONNECT')
                AND COALESCE((SELECT bool_and(pg_terminate_backend(pid, 500))
                              FROM pg_stat_activity
                              WHERE usename = 'migo_b3_writer' AND datname = 'migo_stand'), true)
            FROM pg_authid WHERE rolname = 'migo_b3_writer';
            """) != "t":
            raise RuntimeError("Не доказано закрытие доступа одноразовой роли B3.")
        db.bootstrap_sql("BEGIN; DROP SCHEMA booking_write_probe CASCADE; DROP ROLE migo_b3_writer; COMMIT;")
        if db.bootstrap_sql("""
            SELECT to_regnamespace('booking_write_probe') IS NULL
                AND to_regclass('booking_write_probe.booking') IS NULL
                AND to_regclass('booking_write_probe.item') IS NULL
                AND NOT EXISTS (SELECT FROM pg_roles WHERE rolname = 'migo_b3_writer')
                AND NOT EXISTS (SELECT FROM pg_stat_activity WHERE usename = 'migo_b3_writer');
            """) != "t":
            raise RuntimeError("Схема, таблицы, роль или соединение B3 ещё существуют.")
    print(b3, flush=True)
    if with_lifecycle:
        print(b4, flush=True)
        print("Booking RLS POST 105-05B4: independent exact state after known rollback/explicit retry and B COMMIT.",
              flush=True)
    print("Booking RLS write 105-05B3: full independent snapshot, NOLOGIN/CONNECT revoke and fixture/role removal verified.",
          flush=True)
