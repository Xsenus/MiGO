"""Private, synthetic LocalClub installations. Never attach to a shared server."""
from contextlib import contextmanager
import json
import os
from pathlib import Path
import re
import secrets
from uuid import uuid4

FORMAT = "local-club/3"
PASSWORDS = ("CLUB_PASSWORD", "CLUB_PLAY_PASSWORD", "CLUB_WORKER_PASSWORD",
             "CLUB_LOGIN_PASSWORD", "CLUB_RESTART_PASSWORD")


def private_file(path, content):
    fd = os.open(path, os.O_CREAT | os.O_EXCL | os.O_WRONLY, 0o600)
    with os.fdopen(fd, "w", encoding="utf-8") as file:
        file.write(content)
        file.flush()
        os.fsync(file.fileno())


def credentials(path, roster, codes, url, saved):
    note = "Для сохранённого клуба. Храните файл отдельно." if saved else "Только для этого запуска."
    lines = [f"MiGO · {url}\n{note} Сессия действует 30 минут.\n\n"]
    for (_, label, name), code in zip(roster, codes, strict=True):
        lines.append(f"{label} · {name}\n{code}\n\n")
    private_file(path, "".join(lines))


def reopen(root):
    marker = root / "state.json"
    db = root / "data"
    version = db / "PG_VERSION"
    for path in (root, marker, db, version, root / "launcher.lock", root / "postgres.log"):
        if path.is_symlink() or path.is_junction():
            raise ValueError("Linked LocalClub installation")
    if os.name != "nt" and (root.stat().st_mode & 0o077):
        raise ValueError("LocalClub directory must be private")
    if not marker.is_file() or not version.is_file() or version.read_text().strip() != "18":
        raise ValueError("Incomplete or unknown LocalClub installation")
    config = json.loads(marker.read_text(encoding="utf-8"))
    if not isinstance(config, dict) or set(config) != {*PASSWORDS, "CLUB_INSTALLATION", "format"} or (
            config["format"] not in (FORMAT, "local-club/2") or not re.fullmatch("[0-9a-f]{32}", str(config["CLUB_INSTALLATION"]))
            or any(not re.fullmatch("[0-9a-f]{64}", str(config[name])) for name in PASSWORDS)):
        raise ValueError("Unsupported LocalClub format")
    return config


@contextmanager
def installation(root, codes, repo):
    """Keep the lock until pg_ctl stop. A failed initialization is never silently retried."""
    if not root.is_absolute() or root.resolve().is_relative_to(repo) or root.is_symlink() or root.is_junction():
        raise ValueError("Choose a private absolute folder outside the repository")
    if codes and (root.exists() or codes.resolve().is_relative_to(root.resolve()) or not codes.parent.is_dir()):
        raise ValueError("New club requires a new directory and a separate private codes file")
    if codes:
        root.mkdir(mode=0o700)
        config = {name: secrets.token_hex(32) for name in PASSWORDS}
        config.update(CLUB_INSTALLATION=uuid4().hex, format=FORMAT)
        private_file(root / "launcher.lock", "1")
    else:
        config = reopen(root)
    with (root / "launcher.lock").open("r+b") as lock:
        if os.name == "nt":
            import msvcrt
            msvcrt.locking(lock.fileno(), msvcrt.LK_NBLCK, 1)
        else:
            import fcntl
            fcntl.flock(lock, fcntl.LOCK_EX | fcntl.LOCK_NB)
        yield config
