"""105-05A: узкий resolver на своём одноразовом PostgreSQL 18, без сети и API."""
import argparse
from contextlib import contextmanager
import os
from pathlib import Path
import re
import secrets
import signal
import subprocess
import tempfile

from run_stand import Database, ROOT, clean_env

FIXTURE = ROOT / "infra/stand/resolver-acl-proof.sql"
ASSERTIONS = ROOT / "infra/stand/resolver-acl-assertions.sql"
RESOLVER = "migo_probe_resolver"
OWNER = "migo_probe_route_owner"
DATABASE = "migo_stand"
A = "10000000-0000-0000-0000-000000000001"
B = "10000000-0000-0000-0000-000000000002"
GUARD_QUERY = """
SELECT session_user::text || '|' || current_user::text || '|' ||
       CASE WHEN inet_server_addr() IS NULL THEN 'unix' ELSE 'tcp' END || '|' ||
       coalesce(current_setting('migo.stand_run',true),'');
"""
WANTED_ACL = (
    "database-connect-only", "future-type-default-closed", "identity-flags", "locked-definer", "narrow-schema-only",
    "no-grants-on-fixture-tables", "no-membership-path", "one-function-no-grant-option", "public-and-default-closed",
)
SQLSTATE = re.compile(r"\b(?:ERROR|FATAL):\s+([0-9A-Z]{5}):")


def require(condition, label):
    if not condition:
        raise RuntimeError(label)


def require_stand_marker(observed, expected_run, expected_role):
    # Несовпадение, пустая метка, чужой effective role или TCP не разрешают продолжать.
    # Метка — контроль wiring стенда, сама по себе не заменяет создание собственного socket/data/секрета.
    require(isinstance(expected_run, str) and re.fullmatch(r"migo-stand-[A-Za-z0-9_-]+", expected_run) and
            observed == f"{expected_role}|{expected_role}|unix|{expected_run}",
            "Не подтверждён частный стендовый backend. Проверка остановлена.")


def state_code(result):
    found = SQLSTATE.search(result.stderr)
    return found.group(1) if found else "не получен"


def sql_result(result, label, expected_failure=None):
    if expected_failure is not None:
        require(result.returncode != 0 and state_code(result) == expected_failure,
                f"Не доказан отказ {expected_failure}: {label}.")
    elif result.returncode != 0:
        raise RuntimeError(f"Не пройден этап «{label}» (SQLSTATE {state_code(result)}).")
    return result.stdout.strip()


def bootstrap(db, label, sql, *, database=DATABASE):
    return sql_result(db.psql("migo_bootstrap", database, sql=sql, timeout=12), label)


@contextmanager
def resolver_lease(db):
    # Только собственный Unix-сокет. Hex создан в процессе; ни argv, ни stdout не содержат пароль.
    password = secrets.token_hex(24)
    secret = db.socket / "resolver.pgpass"
    try:
        with os.fdopen(os.open(secret, os.O_WRONLY | os.O_CREAT | os.O_EXCL, 0o600), "w") as file:
            file.write(f"{db.socket}:5432:{DATABASE}:{RESOLVER}:{password}\n")
        bootstrap(db, "выдача одноразового resolver LOGIN", f"""
            BEGIN; ALTER ROLE {RESOLVER} LOGIN PASSWORD '{password}';
            GRANT CONNECT ON DATABASE {DATABASE} TO {RESOLVER}; COMMIT;
        """)
        yield secret
    finally:
        secret.unlink(missing_ok=True)
        bootstrap(db, "отзыв одноразового resolver LOGIN", f"""
            BEGIN; ALTER ROLE {RESOLVER} NOLOGIN PASSWORD NULL;
            REVOKE CONNECT ON DATABASE {DATABASE} FROM {RESOLVER}; COMMIT;
            SELECT pg_catalog.pg_terminate_backend(pid) FROM pg_catalog.pg_stat_activity WHERE usename='{RESOLVER}';
        """)
        require(bootstrap(db, "проверка отзыва resolver", f"""
            SELECT NOT rolcanlogin AND rolpassword IS NULL
                AND NOT pg_catalog.has_database_privilege('{RESOLVER}','{DATABASE}','CONNECT')
                AND NOT EXISTS (SELECT FROM pg_catalog.pg_stat_activity WHERE usename='{RESOLVER}')
            FROM pg_catalog.pg_authid WHERE rolname='{RESOLVER}';
        """) == "t", "Resolver LOGIN или соединение осталось после отзыва.")


def resolver_sql(db, secret, label, sql, *, expected_failure=None):
    result = subprocess.run(
        [db.bin / "psql", "-X", "-q", "-A", "-t", "-w", "-v", "ON_ERROR_STOP=1", "-v", "VERBOSITY=verbose",
         "--host", db.socket, "--port", "5432", "--username", RESOLVER, "--dbname", DATABASE],
        env={**db.env, "PGPASSFILE": str(secret), "PGCONNECT_TIMEOUT": "2"},
        input=sql, text=True, capture_output=True, timeout=12,
    )
    return sql_result(result, label, expected_failure)


def verify_resolver(db, secret):
    observed = resolver_sql(db, secret, "resolver действительно подключён своим LOGIN", GUARD_QUERY)
    require_stand_marker(observed, db.socket.name, RESOLVER)
    # Только параметры заранее известных фикстур. Результат — один UUID или SQL NULL, без профиля.
    selected = resolver_sql(db, secret, "точный параметризованный resolver", """
        BEGIN READ ONLY;
        PREPARE lookup_fixture(text,text,text,text) AS
            SELECT coalesce(migo_resolver_gate.resolve_tenant($1,$2,$3,$4)::text,'denied');
        EXECUTE lookup_fixture('public_id','','','fixture-a');
        EXECUTE lookup_fixture('public_id','','','fixture-b');
        EXECUTE lookup_fixture('public_id','','','fixture-rotation');
        EXECUTE lookup_fixture('public_id','','','fixture-disabled');
        EXECUTE lookup_fixture('public_id','','','fixture-conflict');
        EXECUTE lookup_fixture('public_id','','','fixture-missing');
        EXECUTE lookup_fixture('public_id','','','fixture');
        EXECUTE lookup_fixture('public_id','','','FIXTURE-A');
        EXECUTE lookup_fixture('channel_installation','telegram','','fixture-installation');
        EXECUTE lookup_fixture('channel_installation','max','','fixture-installation');
        EXECUTE lookup_fixture('channel_installation','telegram','fixture-env-a','fixture-installation');
        EXECUTE lookup_fixture('merchant','fixture-psp-a','fixture-env-a','fixture-account');
        EXECUTE lookup_fixture('merchant','fixture-psp-a','fixture-env-b','fixture-account');
        EXECUTE lookup_fixture('merchant','fixture-psp-b','fixture-env-a','fixture-account');
        EXECUTE lookup_fixture('merchant','fixture-psp-a','','fixture-account');
        EXECUTE lookup_fixture('merchant','fixture-psp-a','fixture-env-other','fixture-account');
        EXECUTE lookup_fixture('unknown','','','fixture-a');
        EXECUTE lookup_fixture(NULL,'','','fixture-a');
        EXECUTE lookup_fixture('public_id','','',NULL);
        SELECT current_setting('migo.tenant_id',true) IS NULL;
        ROLLBACK;
    """).splitlines()
    require(selected == [A, B, B, "denied", "denied", "denied", "denied", "denied",
                         A, B, "denied", A, B, B, "denied", "denied", "denied", "denied", "denied", "t"],
            "Resolver не доказал точные совпадения и одинаковый отказ без tenant-контекста.")

    # Только проверка эффективного отказа на собственных fixture-объектах; даже неожиданный успех откатывается.
    for label, statement in (
        ("прямое чтение реестра", "SELECT count(*) FROM migo_resolver_private.route_key"),
        ("чтение клубной таблицы", "SELECT count(*) FROM migo_resolver_club_probe.marker"),
        ("новый закрытый объект во входной схеме", "SELECT count(*) FROM migo_resolver_gate.default_table_probe"),
        ("вторая функция во входной схеме", "SELECT migo_resolver_gate.default_function_probe()"),
        ("создание таблицы в схеме входа", "CREATE TABLE migo_resolver_gate.forbidden_fixture(id integer)"),
        ("создание временной таблицы", "CREATE TEMP TABLE resolver_forbidden_fixture(id integer)"),
        ("изменение штатной таблицы", "TRUNCATE migo_resolver_gate.default_table_probe"),
        ("переключение в владельца resolver", f"SET ROLE {OWNER}"),
        ("переключение в API", "SET ROLE migo_api"),
        ("переключение в владельца данных", "SET ROLE migo_owner"),
        ("переключение в мигратора", "SET ROLE migo_migrator"),
    ):
        resolver_sql(db, secret, label, f"BEGIN; {statement}; ROLLBACK;", expected_failure="42501")


def verify_api_boundary(db):
    result = db.psql("migo_api", DATABASE, sql=GUARD_QUERY)
    require_stand_marker(sql_result(result, "отдельный app LOGIN"), db.socket.name, "migo_api")
    for label, statement in (
        ("API не вызывает resolver", "SELECT migo_resolver_gate.resolve_tenant('public_id','','','fixture-a')"),
        ("API не читает реестр напрямую", "SELECT count(*) FROM migo_resolver_private.route_key"),
        ("API не читает отдельную колонку реестра", "SELECT tenant_id FROM migo_resolver_private.route_key"),
        ("API не принимает роль resolver", f"SET ROLE {RESOLVER}"),
    ):
        result = db.psql("migo_api", DATABASE, sql=f"BEGIN; {statement}; ROLLBACK;")
        sql_result(result, label, "42501")


def verify_acl(db):
    matched = bootstrap(db, "инвентарь эффективных ACL и владельцев", ASSERTIONS.read_text(encoding="utf-8")).splitlines()
    if matched != [f"{label}=ok" for label in WANTED_ACL]:
        failed = [label for label in WANTED_ACL if f"{label}=ok" not in matched]
        raise RuntimeError("Не совпал ACL-инвентарь: " + ", ".join(failed or ["неожиданный набор проверок"]))


def verify(db):
    observed = bootstrap(db, "маркер и тип транспорта до записи", GUARD_QUERY, database="postgres")
    require_stand_marker(observed, db.socket.name, "migo_bootstrap")
    db.bootstrap()
    bootstrap(db, "установка учебной схемы в одной транзакции", FIXTURE.read_text(encoding="utf-8"))
    try:
        with resolver_lease(db) as secret:
            verify_acl(db)
            verify_resolver(db, secret)
            verify_api_boundary(db)
    finally:
        bootstrap(db, "удаление одноразовых схем и ролей", f"""
            BEGIN;
            DROP SCHEMA migo_resolver_gate, migo_resolver_private, migo_resolver_club_probe CASCADE;
            DROP OWNED BY {RESOLVER}, {OWNER};
            DROP ROLE {RESOLVER}, {OWNER};
            COMMIT;
        """)
        require(bootstrap(db, "проверка отсутствия остатков пробы", f"""
            SELECT NOT EXISTS (
                SELECT FROM pg_catalog.pg_namespace WHERE nspname IN
                    ('migo_resolver_gate','migo_resolver_private','migo_resolver_club_probe')
            ) AND NOT EXISTS (SELECT FROM pg_catalog.pg_roles WHERE rolname IN ('{RESOLVER}','{OWNER}'));
        """) == "t", "Остались объекты или роли одноразового resolver.")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--pg-bin", type=Path, default=Path("/usr/lib/postgresql/18/bin"))
    args = parser.parse_args()
    if os.name != "posix" or os.uname().sysname != "Linux" or os.geteuid() == 0:
        parser.error("Нужны непривилегированный Linux и PostgreSQL 18.")

    def interrupted(_signum, _frame):
        raise KeyboardInterrupt

    signal.signal(signal.SIGTERM, interrupted)
    try:
        with tempfile.TemporaryDirectory(prefix="migo-stand-") as folder:
            location = Path(folder)
            db = Database(args.pg_bin.resolve(), location, clean_env())
            db.initialize()
            with db.start():
                verify(db)
        require(not location.exists(), "Одноразовый кластер resolver не удалён.")
    except KeyboardInterrupt:
        raise SystemExit(130) from None
    except RuntimeError as error:
        raise SystemExit(str(error)) from None
    except (OSError, ValueError, subprocess.SubprocessError):
        raise SystemExit("Не удалось запустить или завершить частную resolver-пробу PG18.") from None
    print("Resolver 105-05A: scoped UUID-or-null, 19 route cases, direct LOGIN distinct from API; "
          "effective/default ACL allowed and refused as expected; synthetic roles, schemas and cluster removed.")


if __name__ == "__main__":
    main()
