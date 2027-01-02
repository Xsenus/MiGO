"""Compare owner court hours with evidence on a private copy of a stopped synthetic LocalClub."""
import argparse
from datetime import date, timedelta
from pathlib import Path
import re
import subprocess
import sys
from typing import NamedTuple

from inspect_stopped_club import inspect_stopped, read_report
from upgrade_local_club import SQL


class Usage(NamedTuple):
    entries: int
    booked: int
    attended: int
    maintenance: int
    cancelled: int
    released_repairs: int
    games: int
    missing_evidence: int
    game_conflicts: int
    cell_conflicts: int

    @property
    def consistent(self):
        return not (self.missing_evidence or self.game_conflicts or self.cell_conflicts)


def parse_usage(output, start, days):
    marker = b'migo_usage_complete = "ok"'
    match = re.search(rb'migo_usage_counts = "([0-9-]+)\|([17])\|([0-9]+(?:\|[0-9]+){9})"', output)
    if (not match or output.count(b'migo_usage_counts = ') != 1
            or output.count(b'migo_usage_complete = ') != 1 or marker not in output
            or match.end() > output.index(marker)
            or match[1].decode("ascii") != start or int(match[2]) != days):
        raise ValueError("Incomplete court report")
    u = Usage(*map(int, match[3].split(b"|")))
    if (u.entries != u.booked + u.maintenance + u.cancelled + u.released_repairs
            or u.attended > u.booked or u.booked + u.maintenance > 36 * days
            or u.games > u.booked - u.attended + u.cancelled
            or u.missing_evidence > u.entries - u.games):
        raise ValueError("Impossible court totals")
    return u


def inspect_usage(source, start, days=1):
    if not re.fullmatch(r"[0-9]{4}-[0-9]{2}-[0-9]{2}", start) or type(days) is not int or days not in (1, 7):
        raise ValueError("Invalid period")
    first = date.fromisoformat(start)
    if first > date.max - timedelta(days=days):
        raise ValueError("Invalid end date")

    def inspect_copy(db, state, clean):
        sql = (SQL / "court-usage-audit.sql").read_text(encoding="utf-8")
        sql = sql.replace("@start@", first.isoformat()).replace("@days@", str(days))
        return parse_usage(read_report(db, state, clean, sql), start, days)

    return inspect_stopped(source, inspect_copy, prefix=".migo-court-usage-")


def report(u, start, days):
    last = date.fromisoformat(start) + timedelta(days=days-1)
    period = start if days == 1 else f"{start} — {last}"
    header = f"Загрузка кортов · основная площадка учебного клуба · Новосибирск · {period}"
    if not u.consistent:
        return "\n".join((
            header,
            "Итоги не подтверждены. Проверьте первичные записи.",
            f"Брони и ремонты с неполной историей — {u.missing_evidence}.",
            f"Расхождения по открытым играм — {u.game_conflicts}.",
            f"Расхождения отчёта по дню и корту — {u.cell_conflicts}.",
        ))
    return "\n".join((
        header,
        f"Проверено записей — {u.entries}, из них открытых игр — {u.games}.",
        f"Часов брони — {u.booked} из {36 * days - u.maintenance}. Посещений — {u.attended}.",
        f"Отмен брони и игр — {u.cancelled}.",
        f"Часов ремонта — {u.maintenance}. Снято ремонтов — {u.released_repairs}.",
    ))


def main():
    parser = argparse.ArgumentParser(description=__doc__, allow_abbrev=False)
    parser.add_argument("--state-dir", required=True, type=Path, help="Stopped synthetic LocalClub 3 or 5")
    parser.add_argument("--date", required=True, help="First club date, YYYY-MM-DD")
    parser.add_argument("--week", action="store_true", help="Check seven days starting on the given date")
    args = parser.parse_args()
    days = 7 if args.week else 1
    try:
        totals = inspect_usage(args.state_dir, args.date, days)
    except (OSError, ValueError, subprocess.SubprocessError, RuntimeError):
        print("Сверка не завершена. Проверьте дату, остановку клуба, формат 3 или 5, доступность отчёта, "
              "PostgreSQL 18 и место для копии.", file=sys.stderr)
        return 1
    print(report(totals, args.date, days))
    return 0 if totals.consistent else 3


if __name__ == "__main__":
    sys.exit(main())
