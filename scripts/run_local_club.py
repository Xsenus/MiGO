"""Start a disposable local club. Never connects to a configured or shared database."""
import argparse
import contextlib
import hashlib
import json
import os
from pathlib import Path
import secrets
import socket
import subprocess
import tempfile
import time
import urllib.request

ROOT = Path(__file__).resolve().parents[1]
WEB = ROOT / "src/web"
HOST = "127.0.0.1"


def port():
    with socket.socket() as sock:
        sock.bind((HOST, 0))
        return sock.getsockname()[1]


class DirectOnly(urllib.request.HTTPRedirectHandler):
    def redirect_request(self, req, fp, code, msg, headers, newurl):
        return None


def wait_ready(child, request, timeout=10):
    deadline = time.monotonic() + timeout
    opener = urllib.request.build_opener(urllib.request.ProxyHandler({}), DirectOnly())
    while (remaining := deadline - time.monotonic()) > 0:
        if child.poll() is not None:
            raise RuntimeError("Local service exited")
        try:
            with opener.open(request, timeout=min(remaining, 2)) as response:
                if response.status == 200 and time.monotonic() < deadline and child.poll() is None:
                    return
        except (ConnectionError, TimeoutError):
            pass
        except urllib.error.URLError as exc:
            if isinstance(exc, urllib.error.HTTPError):
                raise
        if (remaining := deadline - time.monotonic()) > 0:
            time.sleep(min(remaining, 0.1))
    raise RuntimeError("Local service unavailable")


@contextlib.contextmanager
def process(args, cwd, env):
    with subprocess.Popen(args, cwd=cwd, env=env) as child:
        try:
            yield child
        finally:
            if child.poll() is None:
                child.terminate()
                try:
                    child.wait(timeout=5)
                except subprocess.TimeoutExpired:
                    child.kill()


# One independent credential per synthetic assignment. No plaintext in the API, Web or logs.
STAFF = (
    ("owner", "Владелец", "Анна Белова"), ("owner", "Владелец", "Марк Елисеев"),
    ("admin", "Администратор", "Ирина Миронова"), ("admin", "Администратор", "Александр Александров-Рождественский"),
    ("coach", "Тренер", "Елена Соколова"), ("coach", "Тренер", "Павел Светлов"),
    ("finance", "Финансы", "Мария Орлова"), ("finance", "Финансы", "Лев Озеров"),
)


def staff_roster(config):
    """Expand a synthetic, per-role roster. The resulting IDs live for this run only."""
    roles = {actor: label for actor, label, _ in STAFF}
    if not isinstance(config, dict) or set(config) - roles.keys() or not config.get("owner"):
        raise ValueError("Provide staff by role, including an owner")
    rows = []
    for role, label in roles.items():
        names = config.get(role, [])
        if not isinstance(names, list):
            raise ValueError("Each role must contain a list of synthetic names")
        for name in names:
            if not isinstance(name, str) or not name.isprintable() or not 1 <= len(name.strip()) <= 80:
                raise ValueError("Use a synthetic name of 1 to 80 printable characters")
            rows.append((role, label, name.strip()))
    if len({(role, name.casefold()) for role, _, name in rows}) != len(rows):
        raise ValueError("Provide distinct labels for staff in the same role")
    return rows


def run(args, base, directory, *, directory_checks=False, report_limit=False, tariffs=False, tariff_sites=False,
        cutover=False, staff_check=False):
    db = Path(directory).resolve() / "data"
    init = secrets.token_hex(32)
    private = dict(base, CLUB_PORT=str(port()), CLUB_PASSWORD=secrets.token_hex(32),
                   CLUB_OWNER_SESSION=secrets.token_hex(16), CLUB_ADMIN_SESSION=secrets.token_hex(16),
                   CLUB_PLAY_PASSWORD=secrets.token_hex(32), CLUB_WORKER_PASSWORD=secrets.token_hex(32))
    staff = staff_check or args.staff_codes is not None
    private["CLUB_MODE"] = "staff" if staff else "demo"
    codes = []
    if staff:
        private["CLUB_LOGIN_PASSWORD"] = secrets.token_hex(32)
        roster = staff_roster(json.loads(args.staff_roster.read_text(encoding="utf-8-sig"))) if args.staff_roster else STAFF
        codes = [secrets.token_hex(12) for _ in roster]
        private["CLUB_ROSTER"] = json.dumps([
            dict(id=i, actor=role, label=name) for i, (role, _, name) in enumerate(roster, 1)])
    password_file = db.parent / "initial"
    password_file.write_text(init + "\n", encoding="ascii")
    try:
        subprocess.run(["initdb", "-D", db, "-U", "init_" + init[:16], "--pwfile", password_file,
                        "--auth=scram-sha-256", "--locale=C", "-E", "UTF8", "--no-sync"],
                       env=base, check=True, stdout=subprocess.DEVNULL)
    finally:
        password_file.unlink()
    control = ["pg_ctl", "-D", db, "-w"]
    opts = f"-h {HOST} -p {private['CLUB_PORT']} -c log_statement=none -c log_min_error_statement=panic"
    if os.name != "nt":
        opts += " -c unix_socket_directories=''"
    subprocess.run([*control, "-l", db.parent / "postgres.log", "-o", opts, "start"],
                   env=base, check=True)
    try:
        setup = ["dotnet", "tests/local-club/bin/Release/net10.0/MiGO.LocalClub.dll"]
        if tariff_sites:
            setup.append("--tariff-sites")
        if report_limit:
            setup.append("--report-limit")
        subprocess.run(setup,
                       cwd=ROOT, env=dict(private, CLUB_INIT=init, CLUB_PRIVATE_PATH=db.as_posix()), check=True)
        if args.database_only or tariff_sites:
            return
        key = secrets.token_hex(32)
        api_port = port()
        api_url = f"http://{HOST}:{api_port}"
        api_env = dict(private, DOTNET_ENVIRONMENT="LocalClub", ASPNETCORE_ENVIRONMENT="LocalClub",
                       ASPNETCORE_URLS=api_url, CLUB_KEY=key, Logging__LogLevel__Default="Warning")
        if staff:
            api_env.pop("CLUB_ROSTER")
            api_env["CLUB_LOGINS"] = json.dumps([
                dict(Id=i+1, Actor=role, Digest=hashlib.sha256(codes[i].encode("ascii")).hexdigest())
                for i, (role, _, _) in enumerate(roster)])
        with process(["dotnet", "bin/Release/net10.0/MiGO.Api.dll"], ROOT / "src/api", api_env) as api:
            wait_ready(api, urllib.request.Request(api_url + "/local/club", b'{"actor":"player"}',
                                                  {"Content-Type": "application/json", "X-Club-Key": key}))
            if staff_check:
                from check_club_staff import check_staff
                check_staff(api_port, key, codes, roster)
                return
            if report_limit:
                from check_club_reports import check_report_limit
                check_report_limit(api_port, key)
                return
            if cutover:
                from check_club_tariffs import check_tariffs
                ids = check_tariffs(api_port, key, cutover=True)
                subprocess.run([*setup,"--cutover-receipts",*ids],cwd=ROOT,
                               env=dict(private,CLUB_INIT=init,CLUB_PRIVATE_PATH=db.as_posix()),check=True)
                return
            if tariffs:
                from check_club_tariffs import check_tariffs
                check_tariffs(api_port, key)
                return
            if directory_checks:
                from check_club_people import check_people
                check_people(api_port, key)
                return
            if args.check:
                from check_local_club import check, check_race
                check(api_port, key)
                check_race(api_port, key)
                from check_club_options import check_options
                check_options(api_port, key)
                return
            url = f"http://{HOST}:{args.port}/club"
            web_env = dict(base, CLUB_MODE=private["CLUB_MODE"], CLUB_KEY=key, CLUB_API_PORT=str(api_port), CLUB_WEB_PORT=str(args.port),
                           NODE_ENV="production", NEXT_TELEMETRY_DISABLED="1")
            with process(["node", "node_modules/next/dist/bin/next", "start", "-H", HOST, "-p", str(args.port)],
                         WEB, web_env) as web:
                if staff:
                    url += "/staff"
                wait_ready(web, url)
                if staff:
                    fd = os.open(args.staff_codes, os.O_CREAT | os.O_EXCL | os.O_WRONLY, 0o600)
                    with os.fdopen(fd, "w", encoding="utf-8") as file:
                        file.write(f"MiGO · {url}\nТолько для этого запуска. Сессия действует 30 минут.\n\n")
                        for (_, label, name), code in zip(roster, codes, strict=True):
                            file.write(f"{label} · {name}\n{code}\n\n")
                print("MiGO · " + url + " · Ctrl+C to stop and discard synthetic data", flush=True)
                while api.poll() is None and web.poll() is None:
                    if args.stop_file and args.stop_file.exists():
                        return
                    time.sleep(0.5)
                raise RuntimeError("A local service stopped")
    finally:
        subprocess.run([*control, "-m", "fast", "stop"], env=base, check=True)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--staff-roster", type=Path, help="Optional JSON with synthetic names for each role")
    parser.add_argument("--staff-codes", type=Path, help="Require a personal code. Write to a new file outside the repo")
    parser.add_argument("--staff-check", action="store_true", help="Run the isolated staff sign-in and authorization test")
    parser.add_argument("--check", action="store_true")
    parser.add_argument("--report-limit", action="store_true", help="Run the isolated mixed report limit test only")
    parser.add_argument("--tariff-sites", action="store_true", help="Run the isolated three-site tariff test only")
    parser.add_argument("--tariffs", action="store_true", help="Run the isolated tariff checks only")
    parser.add_argument("--database-only", action="store_true")
    parser.add_argument("--port", type=int, default=3137)
    parser.add_argument("--stop-file", type=Path)
    options = parser.parse_args()
    if options.staff_roster and not options.staff_codes:
        parser.error("--staff-roster requires --staff-codes")
    if options.staff_codes or options.staff_check:
        if options.staff_codes and options.staff_check or any((
                options.tariff_sites, options.tariffs, options.report_limit, options.check, options.database_only)):
            parser.error("Use a separate run for staff")
        if options.staff_codes and (options.staff_codes.exists() or options.staff_codes.resolve().is_relative_to(ROOT)):
            parser.error("Choose a new private file outside the repository")
    if options.tariff_sites and (options.tariffs or options.report_limit or options.check or options.database_only):
        parser.error("--tariff-sites runs separately or as part of --check")
    if options.tariffs and (options.report_limit or options.check or options.database_only):
        parser.error("--tariffs runs separately or as part of --check")
    if options.report_limit and (options.check or options.database_only):
        parser.error("--report-limit runs separately or as part of --check")
    clean = {k: v for k, v in os.environ.items() if not k.upper().startswith(
        ("PG", "CLUB_", "ASPNETCORE_", "KESTREL__", "CONNECTIONSTRINGS__", "DOTNET_ENVIRONMENT"))}
    if not subprocess.check_output(["initdb", "--version"], env=clean).startswith(b"initdb (PostgreSQL) 18."):
        raise RuntimeError("PostgreSQL 18 required")
    try:
        with tempfile.TemporaryDirectory(prefix="migo-club-") as temp:
            run(options, clean, temp, report_limit=options.report_limit, tariffs=options.tariffs,
                tariff_sites=options.tariff_sites, staff_check=options.staff_check)
        # Keep each suite's starting state and journals in its own cluster.
        if (options.tariffs or options.check) and not options.database_only:
            with tempfile.TemporaryDirectory(prefix="migo-cutover-") as temp:
                run(options, clean, temp, cutover=True)
        if options.check and not options.database_only:
            with tempfile.TemporaryDirectory(prefix="migo-staff-") as temp:
                run(options, clean, temp, staff_check=True)
            with tempfile.TemporaryDirectory(prefix="migo-directory-") as temp:
                run(options, clean, temp, directory_checks=True)
            with tempfile.TemporaryDirectory(prefix="migo-reports-") as temp:
                run(options, clean, temp, report_limit=True)
            with tempfile.TemporaryDirectory(prefix="migo-tariffs-") as temp:
                run(options, clean, temp, tariffs=True)
            with tempfile.TemporaryDirectory(prefix="migo-tariff-sites-") as temp:
                run(options, clean, temp, tariff_sites=True)
    except KeyboardInterrupt:
        pass
