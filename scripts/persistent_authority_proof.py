"""Соединяет resolver A, мигрированный каталог и устойчивые auth-факты только в Stand."""

import secrets
import subprocess

from run_stand import ROOT
from persistent_move_proof import verify_persistent_move

RESOLVER = ROOT / "infra/stand/resolver-acl-proof.sql"
DDL = ROOT / "infra/stand/c1-persistent-read.sql"
DATA = ROOT / "infra/stand/c1-persistent-read-fixture.sql"


def verify_persistent_authority(db, dotnet, probe, *, with_move=False, with_receipt=False):
    if db.bootstrap_sql("""
        SELECT to_regnamespace('migo_resolver_gate') IS NULL
            AND to_regnamespace('migo_resolver_private') IS NULL
            AND to_regnamespace('migo_resolver_club_probe') IS NULL
            AND to_regnamespace('migo_c1_read') IS NULL
            AND NOT EXISTS (SELECT FROM pg_roles WHERE rolname IN
                ('migo_probe_route_owner','migo_probe_resolver','migo_c1_reader'));
        """) != "t":
        raise RuntimeError("C1 может использовать только свежие синтетические схемы и роли.")

    # A уже ограничивает effective grants resolver. Повторно используем ровно эту SQL-реализацию.
    db.bootstrap_sql(RESOLVER.read_text(encoding="utf-8"))
    created_read = False
    read_pass = secrets.token_hex(24)
    resolve_pass = secrets.token_hex(24)
    try:
        db.bootstrap_sql(f"""
            BEGIN;
            ALTER ROLE migo_probe_resolver LOGIN PASSWORD '{resolve_pass}';
            CREATE ROLE migo_c1_reader LOGIN NOINHERIT NOSUPERUSER NOBYPASSRLS
                NOCREATEDB NOCREATEROLE NOREPLICATION PASSWORD '{read_pass}';
            GRANT CONNECT ON DATABASE migo_stand TO migo_probe_resolver,migo_c1_reader;
            SET LOCAL ROLE migo_owner;
            {DDL.read_text(encoding="utf-8")}
            {DATA.read_text(encoding="utf-8")}
            COMMIT;
            """)
        created_read = True

        def run(mode, expected, secrets_on_stdin):
            observed = subprocess.run(
                [dotnet, probe, mode, db.socket], cwd=ROOT, env=db.env,
                input="\n".join(secrets_on_stdin) + "\n", text=True, capture_output=True, timeout=28,
            )
            if observed.returncode != 0 or expected not in observed.stdout:
                # Не выводим сырые драйверные/системные логи процесса, которому передан stdin.
                reason = next((line for line in observed.stderr.splitlines()
                               if line.startswith("Persistent read: ") and len(line) <= 180), "без безопасного сообщения")
                raise RuntimeError(f"C1 не подтверждён ({mode}, код {observed.returncode}): {reason}")
            return next(line for line in observed.stdout.splitlines() if line.startswith(expected))

        credentials = [resolve_pass, read_pass]
        live = run("--persistent-booking-read", "Persistent read 105-05C1: exact resolver", [*credentials, db.owner_password])
        # Второй процесс не получает credential bootstrap и начинает с новых data sources.
        restarted = run("--persistent-booking-reopened", "Persistent read 105-05C1: second process", credentials)
        if with_move:
            verify_persistent_move(db, dotnet, probe, resolve_pass, with_receipt=with_receipt)
    finally:
        if created_read:
            db.bootstrap_sql("""
                BEGIN;
                ALTER ROLE migo_c1_reader NOLOGIN PASSWORD NULL;
                REVOKE CONNECT ON DATABASE migo_stand FROM migo_c1_reader;
                COMMIT;
                """)
        db.bootstrap_sql("""
            BEGIN;
            ALTER ROLE migo_probe_resolver NOLOGIN PASSWORD NULL;
            REVOKE CONNECT ON DATABASE migo_stand FROM migo_probe_resolver;
            COMMIT;
            """)
        # Только созданные выше логины. read/resolve закрыты до DROP; никаких операций в иной базе.
        if db.bootstrap_sql("""
            SELECT NOT EXISTS (SELECT FROM pg_authid WHERE rolname IN ('migo_c1_reader','migo_probe_resolver')
                               AND (rolcanlogin OR rolpassword IS NOT NULL OR has_database_privilege(oid,'migo_stand','CONNECT')))
              AND COALESCE((SELECT bool_and(pg_terminate_backend(pid, 500)) FROM pg_stat_activity
                 WHERE usename IN ('migo_c1_reader','migo_probe_resolver') AND datname='migo_stand'), true);
            """) != "t":
            raise RuntimeError("C1 LOGIN не закрыты.")

        # Удаляются лишь перечисленные синтетические схемы и grants новых временных ролей.
        if created_read:
            db.bootstrap_sql("""
                BEGIN;
                DROP SCHEMA migo_c1_read CASCADE;
                DROP OWNED BY migo_c1_reader;
                DROP ROLE migo_c1_reader;
                COMMIT;
                """)
        db.bootstrap_sql("""
            BEGIN;
            DROP SCHEMA migo_resolver_gate,migo_resolver_private,migo_resolver_club_probe CASCADE;
            DROP OWNED BY migo_probe_route_owner,migo_probe_resolver;
            DROP ROLE migo_probe_resolver,migo_probe_route_owner;
            COMMIT;
            """)
        if db.bootstrap_sql("""
            SELECT to_regnamespace('migo_resolver_gate') IS NULL AND to_regnamespace('migo_c1_read') IS NULL
              AND to_regnamespace('migo_resolver_club_probe') IS NULL AND to_regnamespace('migo_resolver_private') IS NULL
              AND NOT EXISTS (SELECT FROM pg_roles WHERE rolname IN ('migo_c1_reader','migo_probe_resolver','migo_probe_route_owner'))
              AND NOT EXISTS (SELECT FROM pg_stat_activity WHERE usename IN ('migo_c1_reader','migo_probe_resolver'));
            """) != "t":
            raise RuntimeError("C1 временные роли/схемы ещё существуют.")
    print(live, flush=True)
    print(restarted, flush=True)
    print("Persistent read 105-05C1: fixture schemas and logins removed.", flush=True)
