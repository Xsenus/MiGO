"""Copy a trusted, stopped synthetic LocalClub 4 to a new private LocalClub 5 folder."""
import argparse
import hmac
import json
import os
from pathlib import Path
import shutil
import stat
import subprocess
import tempfile
from types import SimpleNamespace
from uuid import UUID

from club_state import CHANNEL_FORMAT, installation, link_tag, private_file, reopen
from run_local_club import ROOT, clean_environment, run

SQL = ROOT / "infra/local-club"


def plain(path):
    info = path.lstat()
    if (getattr(info, "st_file_attributes", 0) & stat.FILE_ATTRIBUTE_REPARSE_POINT
            or not (stat.S_ISDIR(info.st_mode) or stat.S_ISREG(info.st_mode) and info.st_nlink == 1)):
        raise ValueError("Expected private files and folders without links")


def check_paths(source, destination):
    for path in (source, destination):
        if not path.is_absolute() or ".." in path.parts or path.resolve().is_relative_to(ROOT):
            raise ValueError("Use private absolute paths outside this repository")
        for parent in reversed(path.parents):
            plain(parent)
            if (parent / ".git").exists():
                raise ValueError("Keep the club outside version control")
    plain(source)
    if os.path.lexists(destination) or destination.resolve().is_relative_to(source.resolve()):
        raise ValueError("Choose a new folder outside the source")


def check_cluster(db):
    plain(db)
    plain(db / "pg_tblspc")
    if any(os.path.lexists(db / name) for name in (
            "postmaster.pid", "standby.signal", "recovery.signal", "backup_label", "tablespace_map"
    )) or any((db / "pg_tblspc").iterdir()):
        raise ValueError("Only a stopped, standalone PostgreSQL cluster is supported")
    for folder, dirs, files in os.walk(db, onerror=raise_walk_error):
        for name in dirs + files:
            plain(Path(folder) / name)


def raise_walk_error(error):
    raise error


def check_settings(db):
    # Only use a trusted installation with stock initdb files. In particular
    # never follow a data_directory setting back to the original installation.
    def settings(name):
        return [s.strip() for s in (db / name).read_text(encoding="utf-8").splitlines()
                if s.strip() and not s.lstrip().startswith("#")]

    defaults = {"max_connections", "shared_buffers", "dynamic_shared_memory_type", "max_wal_size",
                "min_wal_size", "log_file_mode", "log_timezone", "autovacuum_worker_slots",
                "datestyle", "timezone", "lc_messages", "lc_monetary", "lc_numeric", "lc_time",
                "default_text_search_config", "unix_socket_directories", "port"}
    rules = [line.split() for line in settings("pg_hba.conf")]
    if (settings("postgresql.auto.conf") or not rules
            or any(line.split("=")[0].strip() not in defaults for line in settings("postgresql.conf"))
            or any(parts[0] not in ("host", "local") or parts[-1] != "scram-sha-256"
                   or len(parts) != (5 if parts[0] == "host" else 4) for parts in rules)):
        raise ValueError("Expected unmodified launcher configuration")


def migrate(db, identity, clean):
    sql = (SQL / "upgrade-4.sql").read_text(encoding="utf-8")
    sql = sql.replace("@installation@", str(UUID(identity)))
    for name in ("link-reader.sql", "channel-removal.sql"):
        sql = sql.replace("-- include " + name, (SQL / name).read_text(encoding="utf-8"))
    # In single-user -j mode a semicolon followed by a blank line ends input.
    # Submit one block: an error must prevent the post-COMMIT result row.
    block = "\n".join(line for line in sql.splitlines() if line.strip()) + "\n\n"
    result = subprocess.run(
        ["postgres", "--single", "-D", db, "-j", "-c", "log_statement=none",
         "-c", "log_min_error_statement=panic", "postgres"],
        input=block.encode("utf-8"), cwd=db.parent, env=clean, capture_output=True, timeout=30, check=True)
    if result.stdout.count(b'migo_upgrade_complete = "ok"') != 1:
        raise ValueError("PostgreSQL did not confirm the upgrade")


def upgrade(source, destination):
    check_paths(source, destination)
    for name in ("state.json", "launcher.lock", "staff-links.key"):
        if os.path.lexists(source / name):
            plain(source / name)
    with installation(source, None, ROOT) as state:
        if (state["format"] != "local-club/4" or CHANNEL_FORMAT != "local-club/5"
                or any(not isinstance(value, str) for name, value in state.items() if name.startswith("CLUB_"))):
            raise ValueError("Expected a LocalClub 4 source")
        check_cluster(source / "data")
        clean = clean_environment()
        if not subprocess.check_output(["postgres", "--version"], env=clean).startswith(b"postgres (PostgreSQL) 18."):
            raise ValueError("PostgreSQL 18 required")
        stage = Path(tempfile.mkdtemp(dir=destination.parent, prefix=".migo-copy-"))
        db = stage / "data"
        try:
            shutil.copytree(source / "data", db, symlinks=True)
            check_cluster(db)
            check_settings(db)
            migrate(db, state["CLUB_INSTALLATION"], clean)
            updated = dict(state, format=CHANNEL_FORMAT)
            if "staff_links" in state:
                groups = state["staff_links"]["groups"]
                private_file(stage / "staff-links.key", (source / "staff-links.key").read_text(encoding="ascii"))
                if not hmac.compare_digest(link_tag(stage, state, groups), state["staff_links"]["tag"]):
                    raise ValueError("Staff links changed during copy")
                updated["staff_links"] = dict(groups=groups, tag=link_tag(stage, updated, groups))
            # Normal restricted restart, including prior device revocation. No HTTP.
            args = SimpleNamespace(append_staff=None, staff_codes=None, database_only=True)
            run(args, clean, stage, state=updated, verify_upgrade=True)
            check_cluster(db)
            subprocess.run(["initdb", "--sync-only", "-D", db], env=clean, capture_output=True, check=True)
            (stage / "postgres.log").unlink(missing_ok=True)
            private_file(stage / "launcher.lock", "1")
            private_file(stage / "state.json", json.dumps(updated))
            if reopen(stage) != updated or reopen(source) != state:
                raise ValueError("Installation changed during copy")
            check_paths(source, destination)
            stage.rename(destination)
        except BaseException:
            # Never remove the files of a possibly still running server.
            if stage.exists() and not (db / "postmaster.pid").exists():
                shutil.rmtree(stage)
            raise


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__, allow_abbrev=False)
    parser.add_argument("--source", type=Path, required=True)
    parser.add_argument("--destination", type=Path, required=True)
    options = parser.parse_args()
    try:
        upgrade(options.source, options.destination)
    except (OSError, ValueError, subprocess.SubprocessError, KeyboardInterrupt):
        raise SystemExit("Copy not published. Check stopped LocalClub 4, PG18, Release build and private folders.") from None
    print("LocalClub 5 copy verified. Use the original separate codes file. Keep the stopped source for rollback.")
