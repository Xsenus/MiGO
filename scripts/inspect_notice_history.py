"""Reconcile pending, exhausted and completed notices on a private copy of a stopped synthetic LocalClub."""
import argparse
from pathlib import Path
import re
import subprocess
import sys
from typing import NamedTuple

from inspect_stopped_club import inspect_stopped, read_report
from upgrade_local_club import SQL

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


class Recovery(NamedTuple):
    owner: int
    admin: int
    disputed: int


class Completed(NamedTuple):
    matching: int
    different: int
    absent: int
    expired_absent: int


class Snapshot(NamedTuple):
    counts: dict[tuple[str, str], int]
    waiting: tuple[int, int, int]
    minutes: int = 0
    recovery: Recovery | None = None
    final_overdue: int = 0
    completed: Completed = Completed(0, 0, 0, 0)
    invalid_sequences: int = 0


def parse_snapshot(output, minutes):
    counts = parse_counts(output)
    match = re.search(rb'migo_notice_waiting = "(\d+)\|(\d+)\|(\d+),(\d+),(\d+)\|(\d+)"', output)
    if (not match or output.count(b'migo_notice_waiting = ') != 1
            or match.start() < output.index(b'migo_notice_counts = ')
            or match.end() > output.index(b'migo_notice_complete = "ok"')):
        raise ValueError("Missing or repeated waiting totals")
    threshold, total, first, retry, expired, final_overdue = map(int, match.groups())
    if threshold != minutes or total != first + retry + expired:
        raise ValueError("Inconsistent waiting totals")
    elapsed = sum(n for (phase, _), n in counts.items() if phase == "elapsed")
    if final_overdue > elapsed or (minutes == 0 and final_overdue != elapsed):
        raise ValueError("Inconsistent final lease totals")
    review = re.search(rb'migo_notice_review = "(legacy|(\d+)\|(\d+),(\d+),(\d+))"', output)
    if (not review or output.count(b'migo_notice_review = ') != 1 or review.start() < match.end()
            or review.end() > output.index(b'migo_notice_complete = "ok"')):
        raise ValueError("Missing or repeated recovery totals")
    recovery = None
    if review[1] != b"legacy":
        recorded, owner, admin, disputed = map(int, review.groups()[1:])
        matching = sum(n for (phase, result), n in counts.items()
                       if phase == "dead" and result not in ("absent", "different"))
        if recorded != owner + admin + disputed or owner + admin > matching:
            raise ValueError("Inconsistent recovery totals")
        recovery = Recovery(owner, admin, disputed)
    done = re.search(rb'migo_notice_done = "(\d+)\|(\d+),(\d+),(\d+),(\d+)\|(\d+)"', output)
    if (not done or output.count(b'migo_notice_done = ') != 1 or done.start() < review.end()
            or done.end() > output.index(b'migo_notice_complete = "ok"')):
        raise ValueError("Missing or repeated completed totals")
    completed = Completed(*map(int, done.groups()[1:5]))
    invalid_sequences = int(done[6])
    if sum(completed) != int(done[1]) or invalid_sequences > completed.matching:
        raise ValueError("Inconsistent completed totals")
    return Snapshot(counts, (first, retry, expired), minutes, recovery, final_overdue, completed, invalid_sequences)


def waiting_minutes(value):
    minutes = int(value)
    if not 0 <= minutes <= 2_147_483_647:
        raise ValueError("Expected non-negative PostgreSQL integer minutes")
    return minutes


def inspect_copy(db, state, clean, minutes=0):
    sql = (SQL / "notice-history.sql").read_text(encoding="utf-8")
    sql = sql.replace("@waiting_minutes@", str(waiting_minutes(minutes)))
    return parse_snapshot(read_report(db, state, clean, sql), minutes)


def inspect_history(source, minutes=0):
    return inspect_stopped(source, lambda db, state, clean: inspect_copy(db, state, clean, minutes),
                           prefix=".migo-notices-")


def report(snapshot):
    counts, waiting, minutes, recovery, final_overdue, completed, invalid_sequences = snapshot
    lines = ["Уведомления учебного клуба · основная площадка",
             f"Заданий с ошибкой или на последней попытке — {sum(counts.values())}"]
    for phase, label in PHASES.items():
        total = sum(n for (key, _), n in counts.items() if key == phase)
        lines.append(f"{label} — {total}")
        if phase == "elapsed" and minutes:
            lines.append(f"  Из них ждут передачи в разбор не менее {minutes} мин — {final_overdue}")
        for result, description in RESULTS.items():
            if (phase, result) in counts:
                lines.append(f"  {description} — {counts[phase, result]}")
    if recovery is None:
        lines.append("В этой версии клуба нет журнала ручного восстановления.")
    else:
        lines.extend([f"Из заданий с исчерпанными попытками восстановлено вручную — {recovery.owner + recovery.admin}",
                      f"  Владельцем — {recovery.owner}",
                      f"  Администратором — {recovery.admin}",
                      f"Расхождения в журнале восстановления — {recovery.disputed}",
                      "Восстановление в ящике не подтверждает доставку через мессенджер."])
    lines.extend([f"Завершённые задания — {sum(completed)}",
                  f"  Запись в ящике совпадает — {completed.matching}",
                  f"    Из них нарушен порядок попыток канала — {invalid_sequences}",
                  f"  Содержимое записи в ящике отличается — {completed.different}",
                  f"  Записи нет, срок не задан или ещё действует — {completed.absent}",
                  f"  Записи нет, срок истёк к моменту сверки — {completed.expired_absent}"])
    label = f"Ожидают обработки не менее {minutes} мин" if minutes else "Ожидают обработки сейчас"
    first, retry, expired = waiting
    lines.extend([f"{label} — {sum(waiting)}",
                  f"  Первая попытка — {first}",
                  f"  Повтор после отказа — {retry}",
                  f"  Истекла аренда до последней попытки — {expired}",
                  "Ожидание учитывает время остановки клуба."])
    lines.append("При сверке сообщения не отправлялись. Одного статуса ошибки для повтора недостаточно.")
    return "\n".join(lines)


def main():
    parser = argparse.ArgumentParser(description=__doc__, allow_abbrev=False)
    parser.add_argument("--state-dir", required=True, type=Path, help="Trusted, stopped LocalClub 3 or 5")
    parser.add_argument("--waiting-minutes", type=waiting_minutes, default=0,
                        help="Minimum minutes since delivery became due or the final lease expired (default: all)")
    args = parser.parse_args()
    try:
        snapshot = inspect_history(args.state_dir, args.waiting_minutes)
    except (OSError, ValueError, subprocess.SubprocessError, RuntimeError):
        print("Сверка не завершена. Проверьте остановку клуба, каталог, формат 3 или 5, "
              "PostgreSQL 18 и место для копии.", file=sys.stderr)
        return 1
    print(report(snapshot))
    return 0


if __name__ == "__main__":
    sys.exit(main())
