"""Exercise signed channel links on a fresh synthetic PG18. No existing database input."""
import json
import os
from pathlib import Path
import secrets
import socket
import subprocess
import tempfile
import time

ROOT = Path(__file__).resolve().parents[1]
APP = ROOT / "tests/schedule-read/bin/Release/net10.0/MiGO.Schedule.ReadProbe.dll"


def check():
    clean = {k: v for k, v in os.environ.items() if not k.upper().startswith(("PG", "MIGO_", "CLUB_"))}
    if not APP.is_file() or not subprocess.check_output(["initdb", "--version"], env=clean).startswith(
            b"initdb (PostgreSQL) 18."):
        raise RuntimeError("Need PG18 and Release build")
    with tempfile.TemporaryDirectory(prefix="migo-channel-") as home:
        root = Path(home).resolve()
        data = root / "data"
        password = root / "setup"
        args = dict(Setup=secrets.token_hex(32), Writer=secrets.token_hex(32), Consent=secrets.token_hex(32), Data=data.as_posix(),
                    First=secrets.token_hex(32), Second=secrets.token_hex(32), Other=secrets.token_hex(32))
        with password.open("x", encoding="ascii") as f:
            f.write(args["Setup"] + "\n")
        subprocess.run(["initdb", "-D", data, "-U", "channel_setup", "--pwfile", password,
                        "--auth=scram-sha-256", "--locale=C", "-E", "UTF8"],
                       env=clean, stdout=subprocess.DEVNULL, check=True)
        password.unlink()
        args.update(Seconds=int(time.time()) - 2)
        control = ["pg_ctl", "-D", data, "-w"]
        for resume in (False, True):
            with socket.socket() as sock:
                sock.bind(("127.0.0.1", 0))
                args.update(Port=sock.getsockname()[1], Resume=resume)
            opts = f"-p {args['Port']} -c log_statement=none -c log_min_error_statement=panic"
            if os.name == "nt":
                opts += " -h 127.0.0.1"
            else:
                if not all(c.isascii() and (c.isalnum() or c in "/._-") for c in str(root)):
                    raise ValueError("Choose a simple private temporary path")
                opts += f" -h '' -k {root}"
            subprocess.run([*control, "-l", root / "pg.log", "-o", opts, "start"], env=clean, check=True)
            try:
                subprocess.run(["dotnet", APP, "--channel-d2"], cwd=ROOT, env=clean,
                               input=json.dumps(args) + "\n", encoding="utf-8", check=True, timeout=60)
            finally:
                subprocess.run([*control, "-m", "fast", "stop"], env=clean, check=True)


if __name__ == "__main__":
    check()
