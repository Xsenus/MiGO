"""Reconcile refund balances on a disposable copy of a trusted, stopped synthetic LocalClub."""
import argparse
from pathlib import Path
import re
import subprocess
import sys
from typing import NamedTuple

from inspect_stopped_club import inspect_stopped, read_report
from upgrade_local_club import SQL, report_definition


class Totals(NamedTuple):
    orders: int
    matched: int
    balance: int
    events: int
    payment: int
    parts: int
    pending: int
    unknown: int
    confirmed: int
    declined: int
    sales: int
    reserved: int
    returned: int
    remainder: int


def parse_totals(output):
    marker = b'migo_refund_complete = "ok"'
    row = re.search(rb'migo_refund_totals = "([0-9]+(?:\|[0-9]+){13})"', output)
    if (not row or output.count(b'migo_refund_totals = ') != 1 or output.count(marker) != 1
            or row.end() > output.index(marker)):
        raise ValueError("Incomplete refund snapshot")
    totals = Totals(*map(int, row[1].split(b"|")))
    if (totals.orders != sum(totals[1:5]) or totals.parts != sum(totals[6:10])
            or totals.sales != totals.reserved + totals.returned + totals.remainder
            or totals.parts < totals.orders - totals.balance or totals.sales < totals.matched
            or (not totals.matched and totals.sales) or (not totals.orders and totals.parts)
            or (totals.pending + totals.unknown == 0 and totals.reserved)
            or (not totals.confirmed and totals.returned)):
        raise ValueError("Inconsistent refund snapshot")
    return totals


def inspect_copy(db, state, clean):
    sql = (SQL / "refund-history.sql").read_text(encoding="utf-8")
    # Use the packaged SELECT only. Earlier installations need no new functions or grants.
    source = (SQL / "refunds.sql").read_text(encoding="utf-8")
    proof = report_definition(source, "refund_ledger_ok", paged=True).split("$$")[1].strip()
    if not proof.startswith("SELECT ") or ";" in proof or sql.count("-- include refund-ledger-check.sql") != 1:
        raise ValueError("Unknown refund proof")
    return parse_totals(read_report(db, state, clean, sql.replace("-- include refund-ledger-check.sql", proof)))


def inspect_refunds(source):
    return inspect_stopped(source, inspect_copy, prefix=".migo-refunds-")


def report(totals):
    def money(amount):
        rubles = f"{amount // 100:,}".replace(",", " ")
        return f"{rubles},{amount % 100:02d} ₽"

    return "\n".join((
        "Возвраты учебного клуба на основной площадке",
        f"Заказов с частями возврата или ненулевым счётчиком — {totals.orders}. Сошлись — {totals.matched}.",
        f"Расходятся суммы — {totals.balance}. Не подтверждена история частей — {totals.events}.",
        f"Требуется сверка исходного платежа — {totals.payment}.",
        f"Всего частей — {totals.parts}. В ожидании — {totals.pending}. Ответ неизвестен — {totals.unknown}.",
        f"Подтверждено — {totals.confirmed}. Отклонено — {totals.declined}.",
        "Суммы только по сошедшимся заказам",
        f"Оплачено {money(totals.sales)}. В резерве {money(totals.reserved)}.",
        f"Возвращено {money(totals.returned)}. Остаток {money(totals.remainder)}.",
        "Сверка не создаёт возвратов и не подтверждает право на выплату.",
    ))


def main():
    parser = argparse.ArgumentParser(description=__doc__, allow_abbrev=False)
    parser.add_argument("--state-dir", required=True, type=Path, help="Trusted, stopped LocalClub 3 or 5")
    args = parser.parse_args()
    try:
        totals = inspect_refunds(args.state_dir)
    except (OSError, ValueError, subprocess.SubprocessError, RuntimeError):
        print("Сверка не завершена. Проверьте остановку клуба, формат 3 или 5, журнал возвратов, "
              "PostgreSQL 18 и место для копии.", file=sys.stderr)
        return 1
    print(report(totals))
    return 0


if __name__ == "__main__":
    sys.exit(main())
