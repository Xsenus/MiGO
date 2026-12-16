"""Локальный синтетический стенд: изолированный PostgreSQL 18, API и Next.js."""
import argparse
from contextlib import ExitStack, contextmanager
import json
import os
from pathlib import Path
import re
import secrets
import shutil
import signal
import stat
import subprocess
import tempfile
import time
from urllib.error import HTTPError, URLError
from urllib.request import ProxyHandler, build_opener

ROOT = Path(__file__).resolve().parents[1]
WEB = ROOT / "src/web"
OPENER = build_opener(ProxyHandler({}))
PG_BOOTSTRAP = ROOT / "infra/stand/bootstrap-roles.sql"
HTTP_TIMEOUT = 5
BASELINE_ID = "20261216000100_StandBaseline"


def clean_env():
    """Ни PGHOST/PGDATA, ни пользовательские overrides не переопределяют адрес стенда."""
    def allowed(key):
        normal = key.lower().removeprefix("aspnetcore_").removeprefix("dotnet_")
        return (
            not key.upper().startswith(("PG", "MIGO_", "NODE_OPTIONS"))
            and key.upper() not in {"HTTP_PROXY", "HTTPS_PROXY", "ALL_PROXY", "NODE_USE_ENV_PROXY"}
            and normal not in {"urls", "http_ports", "https_ports", "forwardedheaders_enabled"}
            and not normal.replace("__", ":").startswith("kestrel:endpoints")
        )

    return {key: value for key, value in os.environ.items() if allowed(key)}


def wait_for(predicate, description, processes=(), timeout=20):
    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        for process in processes:
            if process.poll() is not None:
                raise RuntimeError(f"Процесс завершился: {description} (код {process.returncode}).")
        try:
            value = predicate()
            if value:
                return value
        except (OSError, TimeoutError, URLError):
            pass
        time.sleep(0.1)
    raise RuntimeError(f"Не удалось дождаться: {description}.")


@contextmanager
def child(command, env, label, directory, log, exit_signal=signal.SIGTERM):
    with log.open("wb") as writer:
        proc = subprocess.Popen(command, cwd=directory, env=env, stdin=subprocess.DEVNULL,
                                stdout=writer, stderr=subprocess.STDOUT, start_new_session=True)
    try:
        yield proc
    finally:
        if proc.poll() is None:
            try:
                # PostgreSQL получает SIGINT от своего postmaster, HTTP-серверы — сигнал своей группе.
                if exit_signal == signal.SIGINT:
                    proc.send_signal(exit_signal)
                else:
                    os.killpg(proc.pid, exit_signal)
                proc.wait(timeout=12)
            except ProcessLookupError:
                proc.wait(timeout=2)
            except subprocess.TimeoutExpired:
                os.killpg(proc.pid, signal.SIGKILL)
                proc.wait(timeout=3)
                raise RuntimeError(f"{label} не завершился штатно.")


def private_socket_path(path):
    # libpq и postgres трактуют запятую в путях как разделитель списка. Не передаём им неоднозначный Host.
    full = str(path)
    if not re.fullmatch(r"/[A-Za-z0-9/._-]+", full) or len(full + "/.s.PGSQL.5432") >= 108:
        raise ValueError("Нужен однозначный абсолютный путь частного Unix-сокета (лимит Linux).")
    if path != path.resolve(strict=True):
        raise ValueError("Путь частного Unix-сокета не должен содержать симлинки.")
    metadata = path.stat()
    if not stat.S_ISDIR(metadata.st_mode) or metadata.st_uid != os.geteuid() or stat.S_IMODE(metadata.st_mode) != 0o700:
        raise ValueError("Каталог Unix-сокета должен принадлежать текущему пользователю и иметь режим 0700.")
    return path


class Database:
    """Не использует pg_ctl/PGDATA чужой установки; жизненный цикл только своего процесса."""

    def __init__(self, binary_directory, temp, env):
        self.bin = binary_directory
        self.socket = private_socket_path(temp)
        self.data = self.socket / "pg"
        self.env = env
        self.owner_password = secrets.token_hex(24)
        self.app_password = secrets.token_hex(24)

    def initialize(self):
        version = subprocess.check_output([self.bin / "postgres", "--version"], env=self.env, text=True)
        if not version.startswith("postgres (PostgreSQL) 18."):
            raise RuntimeError("Нужны серверные бинарники PostgreSQL 18.")
        secret = self.socket / "bootstrap-auth"
        try:
            with os.fdopen(os.open(secret, os.O_WRONLY | os.O_CREAT | os.O_EXCL, 0o600), "w") as file:
                file.write(self.owner_password + "\n")
            subprocess.run(
                [self.bin / "initdb", "-D", self.data, "-U", "migo_bootstrap",
                 "--no-locale", "--encoding=UTF8", "--auth-host=reject", "--auth-local=scram-sha-256",
                 "--no-instructions", "--pwfile", secret],
                env=self.env, stdout=subprocess.DEVNULL, stdin=subprocess.DEVNULL, check=True, timeout=30,
            )
        finally:
            secret.unlink(missing_ok=True)

    @contextmanager
    def start(self, *, booking_race=False):
        # Один временный режим для 100 новых backend и наблюдателя; остальные прогоны не меняются.
        extra = ["-c", "max_connections=110"] if booking_race else []
        with child([self.bin / "postgres", "-D", self.data, "-h", "", "-p", "5432", "-k", self.socket,
                    "-c", "unix_socket_permissions=0700", "-c", "log_min_error_statement=panic",
                    "-c", f"migo.stand_run={self.socket.name}", *extra],
                   self.env, "PostgreSQL", ROOT, self.socket / "postgres.log", signal.SIGINT) as process:
            def ready():
                return self.psql("migo_bootstrap", "postgres", "-c", "SELECT 1").returncode == 0

            wait_for(ready, "PostgreSQL на собственном Unix-сокете", (process,))
            yield process

    def psql(self, role, database, *args, sql=None, timeout=4):
        # Пароли конфигурации не передаются в argv и не выводятся, в том числе при ошибке bootstrap.
        var = {"PGPASSWORD": self.owner_password} if role == "migo_bootstrap" else {"PGPASSWORD": self.app_password}
        if role == "migo_bootstrap":
            var["MIGO_STAND_APP_PASSWORD"] = self.app_password
        return subprocess.run(
            [self.bin / "psql", "-X", "-q", "-A", "-t", "-w", "-v", "ON_ERROR_STOP=1", "-v", "VERBOSITY=verbose",
             "--host", self.socket, "--port", "5432", "--username", role, "--dbname", database, *args],
            env={**self.env, **var, "PGCONNECT_TIMEOUT": "2"}, text=True, capture_output=True,
            timeout=timeout, **({"input": sql} if sql is not None else {"stdin": subprocess.DEVNULL}),
        )

    def bootstrap(self):
        result = self.psql("migo_bootstrap", "postgres", "-f", PG_BOOTSTRAP)
        if result.returncode != 0:
            raise RuntimeError("Не удалось создать синтетические роли и чистую БД. Bootstrap отменён.")

    def bootstrap_sql(self, sql):
        result = self.psql("migo_bootstrap", "migo_stand", sql=sql)
        if result.returncode != 0:
            raise RuntimeError("Операция подготовки миграционной роли не выполнена.")
        return result.stdout.strip()

    @contextmanager
    def migrator_lease(self):
        password = secrets.token_hex(24)
        try:
            # Одноразовый hex формируем сами, передаём в psql по stdin, а не в argv/env.
            self.bootstrap_sql(
                "BEGIN; "
                f"ALTER ROLE migo_migrator LOGIN PASSWORD '{password}'; "
                "GRANT CONNECT ON DATABASE migo_stand TO migo_migrator; COMMIT;"
            )
            yield password
        finally:
            # NOLOGIN сам по себе не отзывает уже открытые соединения.
            self.bootstrap_sql(
                "ALTER ROLE migo_migrator NOLOGIN PASSWORD NULL; "
                "REVOKE CONNECT ON DATABASE migo_stand FROM migo_migrator; "
                "SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE usename = 'migo_migrator';"
            )

    def assert_migrator_revoked(self):
        if self.bootstrap_sql("""
            SELECT NOT rolcanlogin AND rolpassword IS NULL
               AND NOT has_database_privilege('migo_migrator', 'migo_stand', 'CONNECT')
               AND NOT EXISTS (SELECT 1 FROM pg_stat_activity WHERE usename = 'migo_migrator')
            FROM pg_authid WHERE rolname = 'migo_migrator';
            """) != "t":
            raise RuntimeError("Одноразовый миграционный доступ не отозван.")

    def migrate(self, dotnet, assembly, prove_failure):
        def invoke(password):
            # Только stdin короткоживущего процесса; в окружение API/Web пароль не попадает.
            return subprocess.run(
                [dotnet, assembly, self.socket], input=password + "\n", env=self.env,
                text=True, capture_output=True, timeout=15, cwd=ROOT,
            )

        if prove_failure:
            with self.migrator_lease() as password:
                self.bootstrap_sql("REVOKE migo_owner FROM migo_migrator;")
                try:
                    rejected = invoke(password)
                    if rejected.returncode == 0 or "этап «переключение на владельца»" not in rejected.stderr:
                        raise RuntimeError("Испытание не доказало отказ мигратора без SET.")
                finally:
                    self.bootstrap_sql(
                        "GRANT migo_owner TO migo_migrator WITH INHERIT FALSE, SET TRUE, ADMIN FALSE;"
                    )
            self.assert_migrator_revoked()
            if self.bootstrap_sql(
                """SELECT to_regclass('migo_meta."__EFMigrationsHistory"') IS NULL;"""
            ) != "t":
                raise RuntimeError("После отказа неожиданно появилась служебная таблица.")

        with self.migrator_lease() as password:
            for _ in range(2):
                applied = invoke(password)
                if applied.returncode != 0:
                    # CLI сообщает только номер результата и название этапа, не строку подключения.
                    stage = re.search(r"этап «[^»]+»", applied.stderr)
                    suffix = f" ({stage.group(0)})" if stage else ""
                    raise RuntimeError(f"Не пройдена техническая миграция EF{suffix}.")

        self.assert_migrator_revoked()
        history = self.bootstrap_sql('SELECT "MigrationId" FROM migo_meta."__EFMigrationsHistory";')
        if history != BASELINE_ID:
            raise RuntimeError("После двух запусков ожидается ровно одна версия технической baseline.")
        if self.bootstrap_sql("""
            SELECT pg_get_userbyid(n.nspowner) = 'migo_owner'
               AND pg_get_userbyid(c.relowner) = 'migo_owner'
               AND NOT has_schema_privilege('migo_api', 'migo_meta', 'USAGE')
               AND NOT has_schema_privilege('migo_api', 'migo_meta', 'CREATE')
               AND NOT has_table_privilege('migo_api', c.oid, 'SELECT,INSERT,UPDATE,DELETE')
            FROM pg_namespace n JOIN pg_class c ON c.relnamespace = n.oid
            WHERE n.nspname = 'migo_meta' AND c.relname = '__EFMigrationsHistory';
            """) != "t":
            raise RuntimeError("Владельцы или ACL технической истории не соответствуют контракту.")
        print("EF baseline: ровно одна версия при двух применениях; миграционная роль отозвана.", flush=True)

    def assert_role(self):
        result = self.psql("migo_api", "migo_stand", "-c", "SELECT current_user")
        if result.returncode != 0 or result.stdout.strip() != "migo_api":
            raise RuntimeError("Положительная проверка app LOGIN не прошла.")
        for operation in ("CREATE SCHEMA migo_probe", "CREATE TABLE public.migo_probe (id integer)",
                          "CREATE TEMP TABLE migo_probe (id integer)", "SET ROLE migo_owner",
                          "SET ROLE migo_migrator", 'SELECT * FROM migo_meta."__EFMigrationsHistory"'):
            result = self.psql("migo_api", "migo_stand", "-c", f"BEGIN; {operation}; ROLLBACK;")
            if result.returncode == 0 or "42501" not in result.stderr:
                raise RuntimeError("Ожидаемый отказ DDL/TEMP/SET ROLE под migo_api не получен.")
        unrelated = self.psql("migo_api", "postgres", "-c", "SELECT 1")
        if unrelated.returncode == 0:
            raise RuntimeError("App LOGIN неожиданно допущен к базе bootstrap.")
        objects = self.bootstrap_sql("""
            SELECT schemaname || '.' || tablename FROM pg_tables
            WHERE schemaname NOT IN ('pg_catalog','information_schema')
            ORDER BY schemaname, tablename;
            """)
        if objects != "migo_meta.__EFMigrationsHistory":
            raise RuntimeError("Разрешена только техническая EF-история. Первый продуктовый DDL запрещён.")
        network = self.psql("migo_bootstrap", "migo_stand", "-c", "SHOW listen_addresses")
        if network.returncode != 0 or network.stdout.strip():
            raise RuntimeError("PostgreSQL должен быть доступен только через Unix-сокет.")


def listening_url(log, process):
    def parse():
        match = re.search(r"http://127\.0\.0\.1:(\d+)", log.read_text(encoding="utf-8", errors="replace"))
        return match.group(0) if match and int(match.group(1)) > 0 else None

    return wait_for(parse, "loopback-порт HTTP", (process,))


def request(url, path):
    try:
        response = OPENER.open(url + path, timeout=HTTP_TIMEOUT)
    except HTTPError as error:
        response = error
    with response:
        return response.status, response.headers.get_content_type(), response.read().decode("utf-8")


def api_status(url, path, code, property_name, value):
    status, media, body = request(url, path)
    return (
        status == code and media == ("application/problem+json" if code >= 400 else "application/json")
        and json.loads(body).get(property_name) == value
    )


def web_status(url, state):
    status, media, body = request(url, "/")
    expected = "Стенд готов" if state == "ready" else "Стенд недоступен"
    shows_fixtures = "Готовый учебный сценарий" in body and "Пустой учебный сценарий" in body
    return (status == 200 and media == "text/html" and f'data-state="{state}"' in body and expected in body
            and shows_fixtures == (state == "ready"))


def verify_smoke(database, api, web, processes):
    wait_for(lambda: web_status(web, "ready"), "Next.js SSR с двумя учебными состояниями", processes)
    fixture = request(api, "/api/v1/stand/scenarios/empty")
    if fixture[:2] != (200, "application/json") or json.loads(fixture[2]) != {
        "id": "empty", "state": "empty", "mode": "synthetic",
    }:
        raise RuntimeError("Учебный seed не прочитан через версионированный API.")
    database.assert_role()


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--mode", choices=("serve", "smoke"), default="serve")
    parser.add_argument("--dotnet", default="dotnet")
    parser.add_argument("--node", default="node")
    parser.add_argument("--pg-bin", type=Path, help="Каталог серверных бинарников PostgreSQL 18")
    args = parser.parse_args()
    if os.name != "posix" or os.uname().sysname != "Linux" or os.geteuid() == 0:
        parser.error("Нужен обычный, непривилегированный пользователь Linux.")
    initdb = shutil.which("initdb")
    candidates = (args.pg_bin,) if args.pg_bin else (
        Path(initdb).parent if initdb else None, Path("/usr/lib/postgresql/18/bin"),
    )
    pg_bin = next((candidate.resolve() for candidate in candidates if candidate and
                   all((candidate / program).is_file() for program in ("postgres", "psql", "initdb"))), None)
    assembly = ROOT / "src/api/bin/Release/net10.0/MiGO.Api.dll"
    migrations = ROOT / "src/migrations/bin/Release/net10.0/MiGO.Stand.Migrations.dll"
    next_cli = WEB / "node_modules/next/dist/bin/next"
    if (pg_bin is None or not assembly.is_file() or not migrations.is_file() or
            not next_cli.is_file() or not (WEB / ".next/BUILD_ID").is_file()):
        parser.error("Сначала подготовьте PostgreSQL 18, .NET Release и Next.js production build (docs/INTERNAL_STAND.md).")
    env = clean_env()

    # SIGTERM от CI идёт тем же путём очистки, что Ctrl+C.
    def interrupted(_signal, _frame):
        raise KeyboardInterrupt()

    signal.signal(signal.SIGTERM, interrupted)
    temp_path = None
    try:
        with tempfile.TemporaryDirectory(prefix="migo-stand-") as folder, ExitStack() as apps:
            temp_path = Path(folder)
            database = Database(pg_bin, temp_path, env)
            database.initialize()
            active = ExitStack()
            apps.callback(active.close)
            active.enter_context(database.start())
            database.bootstrap()
            database.migrate(args.dotnet, migrations, prove_failure=args.mode == "smoke")

            api_log = temp_path / "api.log"
            api_env = {
                **env, "DOTNET_ENVIRONMENT": "InternalStand", "ASPNETCORE_ENVIRONMENT": "InternalStand",
                "MiGO__Stand__SocketDirectory": str(temp_path),
                "MiGO__Stand__DatabasePassword": database.app_password,
                "Logging__LogLevel__Microsoft.Hosting.Lifetime": "Information",
            }
            api_process = apps.enter_context(child([args.dotnet, assembly, "--urls", "http://127.0.0.1:0"],
                                                    api_env, "API", ROOT, api_log))
            api = listening_url(api_log, api_process)
            wait_for(lambda: api_status(api, "/health/ready", 200, "status", "ready"),
                     "готовность API с app ролью", (api_process,))

            web_log = temp_path / "web.log"
            web_process = apps.enter_context(child([args.node, next_cli, "start", "--hostname", "127.0.0.1",
                                                    "--port", "0"],
                                                    {**env, "MIGO_STAND_API_URL": api, "NEXT_TELEMETRY_DISABLED": "1"},
                                                    "Next.js", WEB, web_log))
            web = listening_url(web_log, web_process)
            processes = (api_process, web_process)
            if args.mode == "serve":
                wait_for(lambda: web_status(web, "ready"), "готовность Web", processes)
                print(f"Синтетический стенд: Web {web}; API {api}. Остановка и очистка: Ctrl+C.", flush=True)
                while all(process.poll() is None for process in processes):
                    time.sleep(0.3)
                raise RuntimeError("Один из HTTP-процессов завершился.")
            else:
                verify_smoke(database, api, web, processes)
                active.close()
                wait_for(lambda: api_status(api, "/health/ready", 503, "code", "stand_not_ready"),
                         "явный readiness 503 после остановки БД", processes)
                wait_for(lambda: api_status(api, "/health/live", 200, "status", "alive"),
                         "liveness API без БД", processes)
                wait_for(lambda: web_status(web, "unavailable"), "Web без ложной готовности", processes)
                active.enter_context(database.start())
                wait_for(lambda: api_status(api, "/health/ready", 200, "status", "ready"),
                         "восстановление readiness без перезапуска API", processes)
                wait_for(lambda: web_status(web, "ready"), "SSR после восстановления БД", processes)
    except KeyboardInterrupt:
        if args.mode == "smoke":
            raise SystemExit(130)
    except (OSError, ValueError, RuntimeError, subprocess.SubprocessError) as error:
        raise SystemExit(str(error)) from None

    if temp_path is None or temp_path.exists():
        raise SystemExit("Временный каталог стенда не удалён.")
    if args.mode == "smoke":
        print("PostgreSQL 18 private socket + API + Next.js: ready → DB stop → ready 503 / live 200 / Web unavailable "
              "→ DB restart → ready 200 / Web ready, без перезапуска API/Web. "
              "DDL/TEMP/SET ROLE/чтение истории denied, продуктовых таблиц нет, окружение удалено.")
    else:
        print("Синтетический стенд остановлен, временная БД удалена.")


if __name__ == "__main__":
    main()
