"""Start an isolated synthetic club. Never connects to a configured or shared database."""
import argparse
import contextlib
import getpass
import hashlib
import json
import os
from pathlib import Path
import secrets
import selectors
import socket
import subprocess
import sys
import tempfile
import warnings
import time
import urllib.request

from uuid import uuid4

from club_state import (CHANNEL_FORMAT, CHANNEL_FORMATS, CHANNEL_PASSWORDS, FORMAT, credentials,
                        installation, private_file, publish_links)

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


# One independent credential per synthetic person. No plaintext in the API, Web or logs.
STAFF = (
    ("owner", "Владелец", "Анна Белова"), ("owner", "Владелец", "Марк Елисеев"),
    ("admin", "Администратор", "Ирина Миронова"), ("admin", "Администратор", "Александр Александров-Рождественский"),
    ("coach", "Тренер", "Елена Соколова"), ("coach", "Тренер", "Павел Светлов"),
    ("finance", "Финансы", "Мария Орлова"), ("finance", "Финансы", "Лев Озеров"),
)


def staff_roster(config, *, adding=False):
    """Only roles explicitly grouped in a single entry share one personal code."""
    labels = {actor: label for actor, label, _ in STAFF}
    if not isinstance(config, dict) or set(config) - labels.keys() - {"people"}:
        raise ValueError("Provide staff by role or person")
    rows, seen = [], set()

    def add(name, roles):
        if not isinstance(name, str) or not name.isprintable() or not 1 <= len(name.strip()) <= 80:
            raise ValueError("Use a synthetic name of 1 to 80 printable characters")
        if not isinstance(roles, list) or not roles:
            raise ValueError("Provide at least one role per person")
        for role in roles:
            if not isinstance(role, str) or role not in labels:
                raise ValueError("Unknown staff role")
            key = role, name.strip().casefold()
            if key in seen:
                raise ValueError("Provide distinct labels for staff in the same role")
            seen.add(key)
        rows.append((roles[0] if len(roles) == 1 else tuple(roles),
                     " / ".join(labels[r] for r in roles), name.strip()))

    for role in labels:
        names = config.get(role, [])
        if not isinstance(names, list):
            raise ValueError("Each role must contain a list of synthetic names")
        for name in names:
            add(name, [role])
    people = config.get("people", [])
    if not isinstance(people, list):
        raise ValueError("Provide a list of people")
    for person in people:
        if not isinstance(person, dict) or set(person) != {"name", "roles"}:
            raise ValueError("Each person needs only a name and roles")
        add(person["name"], person["roles"])
    if not rows or not adding and not any(role == "owner" for role, _ in seen):
        raise ValueError("Provide staff, including an owner for a new club")
    return rows


def enrollment(roster, codes):
    rows = []
    for (roles, _, name), code in zip(roster, codes, strict=True):
        identity = uuid4().hex
        digest = hashlib.sha256(code.encode("ascii")).hexdigest()
        for role in (roles,) if isinstance(roles, str) else roles:
            rows.append(dict(identity=identity, actor=role, label=name, digest=digest))
    return rows


def link_inputs():
    if not all(stream.isatty() for stream in (sys.stdin, sys.stdout, sys.stderr)):
        raise ValueError("Use a private interactive console")
    with warnings.catch_warnings():
        warnings.simplefilter("error", getpass.GetPassWarning)
        return [getpass.getpass(label + ": ") for label in
                ("Код владельца", "Основной исходный код", "Второй исходный код")]


def confirm_links(summary, unlink):
    print("\n".join(summary))
    print("Оба кода снова будут действовать отдельно." if unlink else
          "Роли второго кода перейдут на основной. Сохраните второй код для разделения.")
    word = "UNLINK" if unlink else "LINK"
    return input(f"Введите {word} для подтверждения или нажмите Enter для отмены: ") == word


def change_links(setup, private, root, state, unlink):
    operation = "--unlink-staff" if unlink else "--link-staff"
    result = subprocess.run([*setup, operation], input=json.dumps(link_inputs()) + "\n",
                            cwd=ROOT, env=private, capture_output=True, encoding="utf-8")
    if result.returncode == 2:
        raise ValueError("The club, owner and both active staff codes must match")
    if result.returncode:
        raise ValueError("Staff check unavailable")
    proposal = json.loads(result.stdout)
    if not confirm_links(proposal["summary"], unlink):
        print("Отменено. Учётные записи не изменены.")
        return
    publish_links(root, state, proposal["groups"])
    print("Вход разделён." if unlink else "Вход объединён.")


@contextlib.contextmanager
def web_server(base, mode, settings, key, api_port, web_port, url):
    web_env = dict(base, CLUB_MODE=mode, CLUB_KEY=key, CLUB_API_PORT=str(api_port), CLUB_WEB_PORT=str(web_port),
                   NODE_ENV="production", NEXT_TELEMETRY_DISABLED="1")
    if settings:
        web_env["CLUB_CHANNEL_SETTINGS"] = "1"
    with process(["node", "node_modules/next/dist/bin/next", "start", "-H", HOST, "-p", str(web_port)],
                 WEB, web_env) as web:
        # Keep one deadline and the same early exit for a cold Next.js process on Windows.
        wait_ready(web, url, timeout=30 if os.name == "nt" else 10)
        yield web


def stop_database(control, base, *, observe_exit=None):
    """Keep the saved fixture locked until its postmaster has finished logging."""
    with contextlib.ExitStack() as stack:
        watcher = None
        try:
            if observe_exit is not None:
                # PG18 UnlinkLockFiles removes postmaster.pid before writing its
                # last log line. pg_ctl -w can return during that interval.
                with (observe_exit / "postmaster.pid").open("rb") as source:
                    pid = int(source.readline(32))
                descriptor = os.pidfd_open(pid)
                stack.callback(os.close, descriptor)
                watcher = stack.enter_context(selectors.DefaultSelector())
                watcher.register(descriptor, selectors.EVENT_READ)
        finally:
            # Observation failure must never skip normal shutdown.
            subprocess.run([*control, "-m", "fast", "stop"], env=base, check=True)
        if watcher is not None and not watcher.select(timeout=10):
            raise TimeoutError("LocalClub postmaster did not exit after pg_ctl stop")


def verify_inbox_restart(setup, private, base, control, start, db):
    """Keep the original worker alive across one shutdown of the disposable cluster."""
    with subprocess.Popen([*setup, "--notice-outage"], cwd=ROOT, env=private, bufsize=0,
                          stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.DEVNULL) as child:
        def expect(message, seconds):
            deadline = time.monotonic() + seconds
            with selectors.DefaultSelector() as selector:
                selector.register(child.stdout, selectors.EVENT_READ)
                while message:
                    remaining = deadline - time.monotonic()
                    if remaining <= 0 or not selector.select(timeout=remaining):
                        raise TimeoutError("Inbox outage check stalled")
                    data = os.read(child.stdout.fileno(), len(message))
                    if not data or not message.startswith(data):
                        raise RuntimeError("Unexpected inbox outage response")
                    message = message[len(data):]

        try:
            expect(b"inbox ready\n", 20)
            stop_database(control, base, observe_exit=db)
            try:
                child.stdin.write(b"stopped\n")
                child.stdin.close()
                expect(b"inbox offline\n", 32)
            finally:
                # Restore the original port and data directory even if the worker failed.
                subprocess.run(start, env=base, check=True)
            expect(b"inbox recovered\n", 16)
            expect(b"inbox independent\n", 14)
            if child.wait(timeout=5) or child.stdout.read(1):
                raise RuntimeError("Incomplete inbox recovery check")
        finally:
            if child.poll() is None:
                child.kill()
    print("Inbox restart: worker survived PG18 downtime beyond the 20s lease, 5 outages and recoveries, "
          "1 committed, 1 repeated, 1 exhausted, 3 untouched in B.", flush=True)
    print("Inbox independence: underfilled game paused while dispatch waited, one decision delivered, "
          "inbox progressed while play waited, B unchanged.", flush=True)


def run(args, base, directory, *, directory_checks=False, report_limit=False, tariffs=False, tariff_sites=False,
        cutover=False, staff_check=False, state=None, verify=None, verify_upgrade=False, recovery_fixture=None,
        recovery_restart=None, finance_pressure=None, receipt_read=False, notice_outage=False):
    db = Path(directory).resolve() / "data"
    if notice_outage and (sys.platform != "linux" or not db.parent.name.startswith("migo-outage-")
                          or any(db.parent.iterdir()) or not args.database_only or state is not None
                          or args.staff_codes or args.append_staff or getattr(args, "staff_roster", None)
                          or getattr(args, "state_dir", None) or getattr(args, "channel_links", False)
                          or directory_checks or report_limit or tariffs or tariff_sites or staff_check or cutover
                          or verify or verify_upgrade or recovery_fixture or recovery_restart or receipt_read
                          or finance_pressure is not None):
        raise ValueError("Inbox outage requires its own empty disposable directory")
    init = secrets.token_hex(32)
    private = dict(base, CLUB_PORT=str(port()), CLUB_PASSWORD=secrets.token_hex(32),
                   CLUB_OWNER_SESSION=secrets.token_hex(16), CLUB_ADMIN_SESSION=secrets.token_hex(16),
                   CLUB_PLAY_PASSWORD=secrets.token_hex(32), CLUB_WORKER_PASSWORD=secrets.token_hex(32))
    adding = bool(args.append_staff)
    resume = state is not None and (adding or not args.staff_codes)
    if state:
        private.update({k: v for k, v in state.items() if k.startswith("CLUB_")})
        if "staff_links" in state:
            private["CLUB_STAFF_LINKS"] = json.dumps(state["staff_links"]["groups"], separators=(",", ":"))
    staff = bool(state) or staff_check or args.staff_codes is not None
    private["CLUB_MODE"] = "staff" if staff else "demo"
    private["CLUB_FORMAT"] = state["format"] if state else FORMAT
    if not state and getattr(args, "channel_links", False):
        private.update({name: secrets.token_hex(32) for name in CHANNEL_PASSWORDS})
        private["CLUB_FORMAT"] = CHANNEL_FORMAT
    if finance_pressure is not None and (
            finance_pressure not in ("quiet", "export", "bounded") or not args.database_only or state is not None
            or staff or adding or getattr(args, "channel_links", False) or db.exists()
            or getattr(args, "state_dir", None) or directory_checks or report_limit or tariffs or tariff_sites
            or cutover or verify or verify_upgrade or recovery_fixture or recovery_restart):
        raise ValueError("Finance pressure requires a new disposable database only")
    if receipt_read and (not args.database_only or state is not None or db.exists() or staff or adding
                         or getattr(args, "state_dir", None) or getattr(args, "channel_links", False)
                         or finance_pressure is not None or directory_checks or report_limit or tariffs or tariff_sites
                         or cutover or verify or verify_upgrade or recovery_fixture or recovery_restart):
        raise ValueError("Receipt timing requires a new disposable database only")
    if recovery_restart is not None:
        if (state is None or recovery_fixture is not None or not verify or verify_upgrade or adding
                or private["CLUB_FORMAT"] != CHANNEL_FORMAT or getattr(args, "state_dir", None)
                or args.database_only or not (args.recovery_check or args.channel_check or args.check)):
            raise ValueError("Recovery restart requires an isolated test installation")
        recovery_restart.check(db.parent, state["CLUB_INSTALLATION"], resume)
        if not resume:
            recovery_fixture = recovery_restart.configure
    sign_in = getattr(args, "staff_channel_login", None)
    if sign_in:
        if not staff or private["CLUB_FORMAT"] != CHANNEL_FORMAT or adding:
            raise ValueError("Staff channel login requires a version 5 club")
        if len(set(entry.rsplit("/", 1)[0] for entry in sign_in)) != len(sign_in):
            raise ValueError("Only one login rule per channel and role")
    codes = []
    if staff and (not resume or adding):
        private.setdefault("CLUB_LOGIN_PASSWORD", secrets.token_hex(32))
        path = args.append_staff or args.staff_roster
        roster = staff_roster(json.loads(path.read_text(encoding="utf-8-sig")), adding=adding) if path else STAFF
        if private["CLUB_FORMAT"] not in (FORMAT, *CHANNEL_FORMATS) and any(isinstance(row[0], tuple) for row in roster):
            raise ValueError("Multiple assignments require a new version 3 club")
        codes = [secrets.token_hex(12) for _ in roster]
        private["CLUB_ROSTER"] = json.dumps(enrollment(roster, codes))
    if not resume:
        password_file = db.parent / "initial"
        private_file(password_file, init + "\n")
        try:
            subprocess.run(["initdb", "-D", db, "-U", "init_" + init[:16], "--pwfile", password_file,
                            "--auth=scram-sha-256", "--locale=C", "-E", "UTF8", *([] if state else ["--no-sync"])],
                           env=base, check=True, stdout=subprocess.DEVNULL)
        finally:
            password_file.unlink()
    control = ["pg_ctl", "-D", db, "-w"]
    opts = f"-h {HOST} -p {private['CLUB_PORT']} -c log_statement=none -c log_min_error_statement=panic"
    if os.name != "nt":
        opts += " -c unix_socket_directories=''"
    start = [*control, "-l", db.parent / "postgres.log", "-o", opts, "start"]
    subprocess.run(start, env=base, check=True)
    try:
        setup = ["dotnet", "tests/local-club/bin/Release/net10.0/MiGO.LocalClub.dll"]
        if notice_outage:
            verify_inbox_restart(setup, dict(private, CLUB_INIT=init, CLUB_PRIVATE_PATH=db.as_posix()),
                                 base, control, start, db)
            return
        if resume:
            setup.append("--resume")
            if verify_upgrade:
                setup.append("--verify-upgrade")
        if getattr(args, "link_staff", False) or getattr(args, "unlink_staff", False):
            if not resume or adding:
                raise ValueError("Use a saved club without enrollment")
            change_links(setup, private, db.parent, state, args.unlink_staff)
            return
        if adding:
            # Write once before activation, so interruption cannot commit an inaccessible account.
            credentials(args.staff_codes, roster, codes, f"http://{HOST}:{args.port}/club/staff", True)
        if finance_pressure is not None:
            setup.extend(["--finance-pressure", finance_pressure])
        if receipt_read:
            setup.append("--receipt-read")
        if tariff_sites:
            setup.append("--tariff-sites")
        if report_limit:
            setup.append("--report-limit")
        if recovery_fixture is not None:
            if ((state is not None and recovery_restart is None) or not verify or not staff
                    or private["CLUB_FORMAT"] != CHANNEL_FORMAT or len(setup) != 2):
                raise ValueError("Independent approvals require an isolated channel check")
            setup.append("--recovery-fixture")
            if recovery_restart is not None:
                setup.append("--temporary-installation")
        prepared = subprocess.run(setup, cwd=ROOT, env=dict(private, CLUB_INIT=init, CLUB_PRIVATE_PATH=db.as_posix()),
                                  capture_output=verify_upgrade or recovery_fixture is not None, check=True)
        if args.database_only or tariff_sites:
            return
        key = secrets.token_hex(32)
        api_port = port()
        api_url = f"http://{HOST}:{api_port}"
        api_env = dict(private, DOTNET_ENVIRONMENT="LocalClub", ASPNETCORE_ENVIRONMENT="LocalClub",
                       ASPNETCORE_URLS=api_url, CLUB_KEY=key, Logging__LogLevel__Default="Warning")
        api_env.pop("CLUB_NOTICE_WAIT_MINUTES", None)
        api_env.update(notice_watch(args))
        if recovery_fixture is not None:
            prefix = b"Recovery fixture "
            registration, = [line[len(prefix):] for line in prepared.stdout.splitlines() if line.startswith(prefix)]
            api_env["CLUB_RECOVERY_CHANNELS"] = recovery_fixture(json.loads(registration))
        elif recovery_restart is not None:
            api_env["CLUB_RECOVERY_CHANNELS"] = recovery_restart.registration
        if sign_in:
            api_env["CLUB_CHANNEL_SIGNIN"] = json.dumps(sign_in)
        for name in ("CLUB_ROSTER", "CLUB_RESTART_PASSWORD", "CLUB_INSTALLATION"):
            api_env.pop(name, None)
        with process(["dotnet", "bin/Release/net10.0/MiGO.Api.dll"], ROOT / "src/api", api_env) as api:
            # A saved club can require a code before any calendar read.
            wait_ready(api, urllib.request.Request(api_url + "/local/club/options",
                                                  b'{"actor":"player","action":"read"}',
                                                  {"Content-Type": "application/json", "X-Club-Key": key}))
            url = f"http://{HOST}:{args.port}/club" + ("/staff" if staff else "")

            def publish():
                if staff and not resume:
                    credentials(args.staff_codes, roster, codes, url, bool(state))
                    if state:
                        private_file(db.parent / "state.json", json.dumps(state))

            if verify:
                publish()
                if getattr(args, "channel_lab", False):
                    verify(api_port, key, api.poll)
                else:
                    verify(api_port, key)
                return
            if staff_check:
                from check_club_staff import check_staff
                def change_access(action, attempt=None):
                    if action == "pending-attendance" and attempt is not None:
                        with subprocess.Popen([*setup, "--staff-fixture", action], cwd=ROOT, stdout=subprocess.PIPE,
                                              env=dict(private, CLUB_INIT=init, CLUB_PRIVATE_PATH=db.as_posix())) as held:
                            try:
                                if held.stdout.readline().strip() != b"attendance pending":
                                    raise RuntimeError("Attendance fixture failed")
                                attempt()
                                rest, _ = held.communicate(timeout=10)
                                if held.returncode or rest.strip() != b"posting blocked":
                                    raise RuntimeError("Owner did not wait for attendance")
                            finally:
                                if held.poll() is None:
                                    held.kill()
                        return
                    subprocess.run([*setup, "--staff-fixture", action], cwd=ROOT, check=True,
                                   env=dict(private, CLUB_INIT=init, CLUB_PRIVATE_PATH=db.as_posix()))

                check_staff(api_port, key, codes, roster, change_access)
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
            with web_server(base, private["CLUB_MODE"], staff and private["CLUB_FORMAT"] == CHANNEL_FORMAT,
                            key, api_port, args.port, url) as web:
                publish()
                print("MiGO · " + url + " · Ctrl+C to stop" + ("" if state else " and discard synthetic data"), flush=True)
                while api.poll() is None and web.poll() is None:
                    if args.stop_file and args.stop_file.exists():
                        return
                    time.sleep(0.5)
                raise RuntimeError("A local service stopped")
    finally:
        # Linux verification takes a byte-for-byte snapshot immediately on return.
        observe = sys.platform == "linux" and state is not None and verify is not None
        stop_database(control, base, observe_exit=db if observe else None)


def clean_environment():
    return {k: v for k, v in os.environ.items() if not k.upper().startswith(
        ("PG", "CLUB_", "ASPNETCORE_", "KESTREL__", "CONNECTIONSTRINGS__", "DOTNET_ENVIRONMENT"))}


def notice_watch(options):
    minutes = getattr(options, "notice_waiting_minutes", None)
    if minutes is None:
        return {}
    if not 1 <= minutes <= 2_147_483_647:
        raise ValueError("--notice-waiting-minutes requires a positive 32-bit integer")
    if any(getattr(options, mode, False) for mode in (
            "database_only", "link_staff", "unlink_staff", "tariff_sites", "tariffs", "report_limit",
            "check", "state_check", "staff_check", "channel_lab", "channel_check", "recovery_check",
            "recovery_web_check", "recovery_client_web_check")):
        raise ValueError("Use --notice-waiting-minutes only when starting an interactive club")
    return {"CLUB_NOTICE_WAIT_MINUTES": str(minutes)}


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__, allow_abbrev=False)
    parser.add_argument("--channel-lab", action="store_true", help="Start a disposable club and interactive test client")
    parser.add_argument("--channel-links", action="store_true", help="Enable synthetic Telegram/MAX consent on creation")
    parser.add_argument("--staff-channel-login", action="append", metavar="CHANNEL/ROLE/MODE",
                        choices=[f"{p}/{r}/{m}" for p in ("Telegram", "Max")
                                 for r in ("coach", "admin", "finance", "owner") for m in ("code", "linked")],
                        help="Opt in for this LocalClub v5 run only. Repeat per channel and role")
    parser.add_argument("--staff-roster", type=Path, help="Optional JSON with synthetic names for each role")
    parser.add_argument("--staff-codes", type=Path, help="Require a personal code. Write to a new file outside the repo")
    parser.add_argument("--state-dir", type=Path, help="Private saved club outside the repository. Supply codes only on creation")
    parser.add_argument("--state-check", action="store_true", help="Exercise saved staff and calendars across restarts")
    links = parser.add_mutually_exclusive_group()
    links.add_argument("--link-staff", action="store_true", help="Confirm two existing staff codes for one login")
    links.add_argument("--unlink-staff", action="store_true", help="Restore separate sign-in using both original codes")
    parser.add_argument("--append-staff", type=Path, help="Append synthetic staff to an existing saved club")
    parser.add_argument("--staff-check", action="store_true", help="Run the isolated staff sign-in and authorization test")
    parser.add_argument("--check", action="store_true")
    parser.add_argument("--receipt-read", action="store_true", help="Compare receipt plans on fresh synthetic history")
    parser.add_argument("--report-limit", action="store_true", help="Run the isolated mixed report limit test only")
    parser.add_argument("--tariff-sites", action="store_true", help="Run the isolated three-site tariff test only")
    parser.add_argument("--tariffs", action="store_true", help="Run the isolated tariff checks only")
    parser.add_argument("--database-only", action="store_true")
    parser.add_argument("--port", type=int, default=3137)
    parser.add_argument("--stop-file", type=Path)
    parser.add_argument("--notice-waiting-minutes", type=int,
                        help="Warn locally when inbox work is overdue by this many minutes (off by default)")
    parser.add_argument("--channel-check", action="store_true", help="Run the synthetic staff messenger check alone")
    parser.add_argument("--recovery-check", action="store_true", help="Check separate synthetic channel approvals")
    parser.add_argument("--recovery-web-check", action="store_true", help="Exercise two browsers and a separate test client")
    parser.add_argument("--recovery-client-web-check", action="store_true", help="Verify recovery after signing out")
    options = parser.parse_args()
    if options.receipt_read and len(sys.argv) != 2:
        parser.error("--receipt-read runs separately or as part of --check")
    try:
        notice_watch(options)
    except ValueError as error:
        parser.error(str(error))
    if options.channel_lab and len(sys.argv) != 2:
        parser.error("--channel-lab runs separately")
    if options.recovery_client_web_check and len(sys.argv) != 2:
        parser.error("--recovery-client-web-check runs separately")
    if options.recovery_web_check and len(sys.argv) != 2:
        parser.error("--recovery-web-check runs separately")
    if options.recovery_check and len(sys.argv) != 2:
        parser.error("--recovery-check runs separately")
    if options.staff_channel_login and (not (options.state_dir or options.channel_links)
            or options.link_staff or options.unlink_staff or options.append_staff):
        parser.error("Use --staff-channel-login only with a version 5 club or --channel-links")
    if options.channel_check and len(sys.argv) != 2:
        parser.error("--channel-check runs separately")
    if (options.link_staff or options.unlink_staff) and (
            not options.state_dir or options.staff_codes or options.staff_roster or options.append_staff
            or options.state_check or options.stop_file):
        parser.error("Use --link-staff or --unlink-staff with only --state-dir")
    if options.append_staff:
        if not options.state_dir or not options.staff_codes or options.staff_roster:
            parser.error("--append-staff requires --state-dir and --staff-codes, without --staff-roster")
        if options.staff_codes.resolve().is_relative_to(options.state_dir.resolve()):
            parser.error("Choose a separate private codes file")
    if options.state_dir or options.state_check:
        if (options.state_check and (options.state_dir or options.staff_codes)) or any((
                options.tariff_sites, options.tariffs, options.report_limit, options.check, options.database_only,
                options.staff_check)):
            parser.error("Use a separate run for saved staff")
    if options.channel_links and (not options.staff_codes or options.append_staff):
        parser.error("--channel-links requires a new club with --staff-codes")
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
    clean = clean_environment()
    if not subprocess.check_output(["initdb", "--version"], env=clean).startswith(b"initdb (PostgreSQL) 18."):
        raise RuntimeError("PostgreSQL 18 required")
    try:
        if options.receipt_read or (options.check and not options.database_only):
            with tempfile.TemporaryDirectory(prefix="migo-receipt-read-") as temp:
                # Never inherit a saved installation, staff configuration or HTTP options.
                profile = argparse.Namespace(database_only=True, staff_codes=None, staff_roster=None, append_staff=None)
                run(profile, clean, temp, receipt_read=True)
            if options.receipt_read:
                raise SystemExit(0)
            if sys.platform == "linux":
                with tempfile.TemporaryDirectory(prefix="migo-outage-") as temp:
                    run(profile, clean, temp, notice_outage=True)
        if options.channel_lab:
            from channel_lab import run_lab
            run_lab(run, options, clean, ROOT, web_server, port(), staff_roster)
            raise SystemExit(0)
        if options.recovery_web_check or options.recovery_client_web_check:
            from check_recovery_web import check_web
            check_web(run, options, clean, ROOT, web_server, port())
            raise SystemExit(0)
        if options.recovery_check or options.channel_check or options.check and not options.database_only:
            from check_channel_client import check_client_login
            from check_channel_lab import check_lab
            from check_recovery_approvals import check_approvals
            from check_recovery_restart import check_restart
            check_lab(run, options, clean, ROOT, staff_roster)
            check_client_login(run, options, clean, ROOT)
            check_approvals(run, options, clean)
            check_restart(run, options, clean, ROOT)
            if options.recovery_check:
                raise SystemExit(0)
            from check_club_links import check_links
            from check_club_recovery import check_recovery
            check_recovery(run, options, clean, ROOT)
            from check_club_reissue import check_reissue
            check_reissue(run, options, clean, ROOT)
            check_links(run, options, clean, ROOT)
            if options.channel_check:
                raise SystemExit(0)
        if options.state_dir:
            with installation(options.state_dir, None if options.append_staff else options.staff_codes,
                              ROOT, channels=options.channel_links) as state:
                try:
                    run(options, clean, options.state_dir, state=state)
                except (ValueError, EOFError, getpass.GetPassWarning):
                    if not (options.link_staff or options.unlink_staff):
                        raise
                    raise SystemExit("Подтверждение отклонено. Учётные записи не изменены.") from None
            raise SystemExit(0)
        if options.state_check or (options.check and not options.database_only):
            from check_club_state import check_state
            check_state(run, options, clean, ROOT)
            if options.state_check:
                raise SystemExit(0)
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
