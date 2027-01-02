"""Read a trusted, stopped synthetic LocalClub on a private disposable copy."""

import os
from pathlib import Path
import shutil
import subprocess
from tempfile import TemporaryDirectory
from uuid import UUID

from club_state import installation, reopen
from run_local_club import ROOT, clean_environment
from upgrade_local_club import check_cluster, check_private_path, check_settings, plain


def read_report(db, state, clean, sql):
    sql = sql.replace("@installation@", str(UUID(state["CLUB_INSTALLATION"])))
    sql = sql.replace("@format@", str({"local-club/3": 3, "local-club/5": 5}[state["format"]]))
    # --single -j ends a command on a blank line after a semicolon. Keep the
    # completion marker in the same block so PostgreSQL stops before it on error.
    block = "\n".join(line for line in sql.splitlines() if line.strip()) + "\n\n"
    process = subprocess.run(
        ["postgres", "--single", "-D", db, "-j", "-c", "default_transaction_read_only=on",
         "-c", "exit_on_error=on", "-c", "log_statement=none", "-c", "log_min_error_statement=panic", "postgres"],
        input=block.encode("utf-8"), cwd=db.parent, env=clean, capture_output=True, timeout=30, check=True)
    return process.stdout


def inspect_stopped(source, inspect, *, prefix):
    check_private_path(source)
    plain(source)
    if os.path.lexists(source / ".git"):
        raise ValueError("Keep the club outside version control")
    for name in ("state.json", "launcher.lock", "staff-links.key"):
        if os.path.lexists(source / name):
            plain(source / name)
    with installation(source, None, ROOT) as state:
        if state["format"] not in ("local-club/3", "local-club/5") or any(
                not isinstance(value, str) for name, value in state.items() if name.startswith("CLUB_")):
            raise ValueError("Expected LocalClub format 3 or 5")
        check_cluster(source / "data")
        clean = clean_environment()
        if not subprocess.check_output(["postgres", "--version"], env=clean, stderr=subprocess.PIPE,
                                       timeout=10).startswith(b"postgres (PostgreSQL) 18."):
            raise ValueError("PostgreSQL 18 required")
        # No launcher, staff file, API, listening server or delivery worker on the copy.
        with TemporaryDirectory(dir=source.parent, prefix=prefix) as stage:
            db = Path(stage) / "data"
            shutil.copytree(source / "data", db, symlinks=True)
            check_cluster(db)
            check_settings(db)
            snapshot = inspect(db, state, clean)
            if reopen(source) != state:
                raise ValueError("Installation changed during inspection")
        return snapshot
