"""Count last attempts and dead letters on a private scratch copy of a stopped synthetic LocalClub."""
import argparse
import os
from pathlib import Path
import re
import shutil
import subprocess
import sys
from tempfile import TemporaryDirectory
from uuid import UUID

from club_state import installation, reopen
from run_local_club import ROOT, clean_environment
from upgrade_local_club import SQL, check_cluster, check_private_path, check_settings, plain

PHASES = {
    "dead": "Исчерпаны попытки",
    "elapsed": "Истекла последняя аренда",
    "active": "Последняя аренда ещё действует",
    "inconsistent": "Необычное сочетание статуса и числа попыток",
}
RESULTS = {
    "absent": "Записи в ящике нет",
    "different": "Содержимое записи в ящике отличается",
    "sequence": "Запись совпадает, нарушен порядок попыток канала",
    "unrouted": "Запись совпадает, данных о канале нет",
    "unknown": "Запись совпадает, результат канала неизвестен",
    "confirmed": "Запись совпадает, имитатор подтвердил доставку",
    "skipped": "Запись совпадает, имитатор пропустил отправку",
    "first_failed": "Запись совпадает, первый канал отказал, второй не зафиксирован",
    "both_failed": "Запись совпадает, оба канала отказали",
}


def parse_counts(output):
    """Never present a failed, partial or repeated query as an empty queue."""
    if output.count(b'migo_notice_complete = "ok"') != 1 or output.count(b'migo_notice_counts = ') != 1:
        raise ValueError("Incomplete report")
    match = re.search(rb'migo_notice_counts = "(\d+)\|([a-z0-9_:,]*)"', output)
    if not match or match.end() > output.index(b'migo_notice_complete = "ok"'):
        raise ValueError("Invalid report")
    counts = {}
    if match[2]:
        for group in match[2].decode("ascii").split(","):
            phase, result, n = group.split(":")
            if phase not in PHASES or result not in RESULTS or (phase, result) in counts or int(n) <= 0:
                raise ValueError("Invalid count")
            counts[phase, result] = int(n)
    if sum(counts.values()) != int(match[1]):
        raise ValueError("Inconsistent report")
    return counts


def inspect_copy(db, state, clean):
    sql = (SQL / "notice-history.sql").read_text(encoding="utf-8")
    sql = sql.replace("@installation@", str(UUID(state["CLUB_INSTALLATION"])))
    sql = sql.replace("@format@", str({"local-club/3": 3, "local-club/5": 5}[state["format"]]))
    # --single -j ends a command on a blank line after a semicolon. Keep the
    # completion marker in the same block so PostgreSQL stops before it on error.
    block = "\n".join(line for line in sql.splitlines() if line.strip()) + "\n\n"
    process = subprocess.run(
        ["postgres", "--single", "-D", db, "-j", "-c", "default_transaction_read_only=on",
         "-c", "exit_on_error=on", "-c", "log_statement=none", "-c", "log_min_error_statement=panic", "postgres"],
        input=block.encode("utf-8"), cwd=db.parent, env=clean, capture_output=True, timeout=30, check=True)
    return parse_counts(process.stdout)


def inspect_history(source):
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
        with TemporaryDirectory(dir=source.parent, prefix=".migo-notices-") as stage:
            db = Path(stage) / "data"
            shutil.copytree(source / "data", db, symlinks=True)
            check_cluster(db)
            check_settings(db)
            counts = inspect_copy(db, state, clean)
            if reopen(source) != state:
                raise ValueError("Installation changed during inspection")
        return counts


def report(counts):
    lines = ["Уведомления учебного клуба · основная площадка",
             f"Заданий с ошибкой или на последней попытке — {sum(counts.values())}"]
    for phase, label in PHASES.items():
        total = sum(n for (key, _), n in counts.items() if key == phase)
        lines.append(f"{label} — {total}")
        for result, description in RESULTS.items():
            if (phase, result) in counts:
                lines.append(f"  {description} — {counts[phase, result]}")
    lines.append("Повторная отправка не выполнялась. Одного статуса ошибки для повтора недостаточно.")
    return "\n".join(lines)


def main():
    parser = argparse.ArgumentParser(description=__doc__, allow_abbrev=False)
    parser.add_argument("--state-dir", required=True, type=Path, help="Trusted, stopped LocalClub 3 or 5")
    args = parser.parse_args()
    try:
        counts = inspect_history(args.state_dir)
    except (OSError, ValueError, subprocess.SubprocessError, RuntimeError):
        print("Сверка не завершена. Проверьте остановку клуба, каталог, формат 3 или 5, "
              "PostgreSQL 18 и место для копии.", file=sys.stderr)
        return 1
    print(report(counts))
    return 0


if __name__ == "__main__":
    sys.exit(main())
