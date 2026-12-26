"""Private, synthetic LocalClub installations. Never attach to a shared server."""
from contextlib import contextmanager
import hmac
import json
import os
from pathlib import Path
import re
import secrets
from uuid import uuid4

FORMAT = "local-club/3"
CHANNEL_FORMAT = "local-club/5"
CHANNEL_FORMATS = ("local-club/4", CHANNEL_FORMAT)
CHANNEL_PASSWORDS = ("CLUB_CONSENT_PASSWORD", "CLUB_WRITER_PASSWORD")
PASSWORDS = ("CLUB_PASSWORD", "CLUB_PLAY_PASSWORD", "CLUB_WORKER_PASSWORD",
             "CLUB_LOGIN_PASSWORD", "CLUB_RESTART_PASSWORD")


def private_file(path, content):
    fd = os.open(path, os.O_CREAT | os.O_EXCL | os.O_WRONLY, 0o600)
    try:
        with os.fdopen(fd, "w", encoding="utf-8") as file:
            file.write(content)
            file.flush()
            os.fsync(file.fileno())
    except BaseException:
        path.unlink(missing_ok=True)
        raise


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
    for path in (root, marker, db, version, root / "launcher.lock", root / "postgres.log", root / "staff-links.key"):
        if path.is_symlink() or path.is_junction():
            raise ValueError("Linked LocalClub installation")
    if os.name != "nt" and (root.stat().st_mode & 0o077):
        raise ValueError("LocalClub directory must be private")
    if not marker.is_file() or not version.is_file() or version.read_text().strip() != "18":
        raise ValueError("Incomplete or unknown LocalClub installation")
    config = json.loads(marker.read_text(encoding="utf-8"))
    required = PASSWORDS
    if isinstance(config, dict) and config.get("format") in CHANNEL_FORMATS:
        required += CHANNEL_PASSWORDS
    if not isinstance(config, dict) or set(config) - {"staff_links"} != {*required, "CLUB_INSTALLATION", "format"} or (
            config["format"] not in (FORMAT, *CHANNEL_FORMATS, "local-club/2") or not re.fullmatch("[0-9a-f]{32}", str(config["CLUB_INSTALLATION"]))
            or any(not re.fullmatch("[0-9a-f]{64}", str(config[name])) for name in required)):
        raise ValueError("Unsupported LocalClub format")
    if "staff_links" not in config and (root / "staff-links.key").exists():
        raise ValueError("Missing saved staff links. Restore the entire stopped club together")
    if "staff_links" in config:
        profile = config["staff_links"]
        if (not isinstance(profile, dict) or set(profile) != {"groups", "tag"}
                or not isinstance(profile["groups"], list) or not isinstance(profile["tag"], str)
                or not re.fullmatch("[0-9a-f]{64}", profile["tag"])
                or not hmac.compare_digest(profile["tag"], link_tag(root, config, profile["groups"]))):
            raise ValueError("Invalid staff links")
    return config


def link_tag(root, state, groups):
    key = root / "staff-links.key"
    if key.is_symlink() or key.is_junction() or not key.is_file():
        raise ValueError("Missing private staff link key")
    secret = key.read_text(encoding="ascii")
    if not re.fullmatch("[0-9a-f]{64}", secret):
        raise ValueError("Invalid private staff link key")
    data = json.dumps([state["CLUB_INSTALLATION"], state["format"], groups],
                      sort_keys=True, separators=(",", ":")).encode("ascii")
    return hmac.digest(bytes.fromhex(secret), data, "sha256").hex()


def publish_links(root, state, groups):
    """Caller holds the installation lock. Publish only a fully confirmed profile."""
    if not isinstance(groups, list) or reopen(root) != state:
        raise ValueError("Saved club changed")
    key = root / "staff-links.key"
    marker = root / "state.json"
    original = marker.read_bytes()
    created = not key.exists()
    if created:
        private_file(key, secrets.token_hex(32))
    try:
        profile = dict(groups=groups, tag=link_tag(root, state, groups))
        pending = root / ("state-" + uuid4().hex + ".tmp")
        private_file(pending, json.dumps(dict(state, staff_links=profile)))
        try:
            os.replace(pending, marker)
        finally:
            pending.unlink(missing_ok=True)
    except BaseException:
        # Keep the key if replacement already succeeded. An interrupted restore
        # of just the pre-link marker must never re-enable a retired code.
        if created and marker.read_bytes() == original:
            key.unlink()
        raise


@contextmanager
def installation(root, codes, repo, *, channels=False):
    """Keep the lock until pg_ctl stop. A failed initialization is never silently retried."""
    if not root.is_absolute() or root.resolve().is_relative_to(repo) or root.is_symlink() or root.is_junction():
        raise ValueError("Choose a private absolute folder outside the repository")
    if codes and (root.exists() or codes.resolve().is_relative_to(root.resolve()) or not codes.parent.is_dir()):
        raise ValueError("New club requires a new directory and a separate private codes file")
    if codes:
        root.mkdir(mode=0o700)
        config = {name: secrets.token_hex(32) for name in PASSWORDS}
        if channels:
            config.update({name: secrets.token_hex(32) for name in CHANNEL_PASSWORDS})
        config.update(CLUB_INSTALLATION=uuid4().hex, format=CHANNEL_FORMAT if channels else FORMAT)
        private_file(root / "launcher.lock", "1")
    else:
        reopen(root)  # Refuse linked paths before opening the lock.
    with (root / "launcher.lock").open("r+b") as lock:
        if os.name == "nt":
            import msvcrt
            msvcrt.locking(lock.fileno(), msvcrt.LK_NBLCK, 1)
        else:
            import fcntl
            fcntl.flock(lock, fcntl.LOCK_EX | fcntl.LOCK_NB)
        yield config if codes else reopen(root)
