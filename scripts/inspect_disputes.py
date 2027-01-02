"""Reconcile the decision journal on a disposable copy of a trusted, stopped synthetic LocalClub."""
import argparse
from pathlib import Path
import re
import subprocess
import sys
from typing import NamedTuple

from inspect_stopped_club import inspect_stopped, read_report
from upgrade_local_club import SQL


class Totals(NamedTuple):
    policies: int
    invalid_policies: int
    bookings: int
    seats: int
    decisions: int
    owner: int
    finance: int
    history: int
    target: int
    author: int
    permission: int

    @property
    def unresolved(self):
        return self.decisions - self.owner - self.finance


def parse_totals(output):
    marker = b'migo_dispute_complete = "ok"'
    row = re.search(rb'migo_dispute_totals = "([0-9]+(?:\|[0-9]+){10})"', output)
    if (not row or output.count(b'migo_dispute_totals = ') != 1
            or output.count(b'migo_dispute_complete = ') != 1 or marker not in output
            or row.end() > output.index(marker)):
        raise ValueError("Incomplete decision audit")
    totals = Totals(*map(int, row[1].split(b"|")))
    records = totals.bookings + totals.seats
    if (totals.invalid_policies > totals.policies or totals.decisions != sum(totals[5:])
            or records > totals.decisions or (not records and totals.decisions)
            or (totals.finance and totals.policies == totals.invalid_policies)):
        raise ValueError("Inconsistent decision audit")
    return totals


def inspect_copy(db, state, clean):
    sql = (SQL / "dispute-history.sql").read_text(encoding="utf-8")
    return parse_totals(read_report(db, state, clean, sql))


def inspect_disputes(source):
    return inspect_stopped(source, inspect_copy, prefix=".migo-disputes-")


def report(totals):
    return "\n".join((
        "Журнал решений по расхождениям · основная площадка учебного клуба",
        f"Изменений правила клуба — {totals.policies}. Требуют проверки — {totals.invalid_policies}.",
        f"Броней в журнале — {totals.bookings}. Мест в играх — {totals.seats}.",
        f"Всего решений за всю историю — {totals.decisions}.",
        f"Прошли сверку у владельцев — {totals.owner}, у финансистов — {totals.finance}.",
        f"Требуют проверки — {totals.unresolved}. Из них",
        f"  Нарушен порядок записей в истории — {totals.history}",
        f"  Не найдена бронь или место — {totals.target}",
        f"  Не подтверждены автор или сеанс — {totals.author}",
        f"  Не подтверждено разрешение на дату решения — {totals.permission}",
        "Текущее состояние платежей и расхождений проверяйте отдельно в кабинете.",
    ))


def main():
    parser = argparse.ArgumentParser(description=__doc__, allow_abbrev=False)
    parser.add_argument("--state-dir", required=True, type=Path, help="Stopped LocalClub 3 or 5 with a decision journal")
    args = parser.parse_args()
    try:
        totals = inspect_disputes(args.state_dir)
    except (OSError, ValueError, subprocess.SubprocessError, RuntimeError):
        print("Сверка не завершена. Проверьте остановку клуба, формат 3 или 5, наличие журнала решений, "
              "PostgreSQL 18 и место для копии.", file=sys.stderr)
        return 1
    print(report(totals))
    return 3 if totals.invalid_policies or totals.unresolved else 0


if __name__ == "__main__":
    sys.exit(main())
