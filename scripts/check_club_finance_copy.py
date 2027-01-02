"""Exercise finance updates on fresh synthetic clubs made by an earlier trusted Release build."""
import argparse
from pathlib import Path
import re
import shutil
from tempfile import TemporaryDirectory
import time
from unittest.mock import patch

import run_local_club as launcher
from check_club_staff import staff_client
from check_club_upgrade import snapshot
from check_coach_statement import offline
from check_coach_upgrade import original, run
from check_local_club import Club, command, find, require
from club_state import reopen
from upgrade_local_club import FinanceCopyRefused, finance_definition, upgrade


def evidence(folder, clean, extra=()):
    # Compare every field, including private replay keys, without printing any row.
    tables = ("entry", "receipt", "payment_order", "payment_event", "refund_ack", "tariff_log",
              "coach_calendar", "staff_assignment", "staff_identity", "coach_policy", "coach_accrual") + extra
    statements = [f"""SELECT encode(sha256(convert_to(coalesce(jsonb_agg(to_jsonb(t) ORDER BY to_jsonb(t))::text,
                          '[]'),'UTF8')),'hex') AS digest FROM club.{table} t;""" for table in tables]
    sql = "BEGIN READ ONLY;\nSET LOCAL TIME ZONE 'UTC';\n" + "\n".join(statements) + "\nCOMMIT;"
    rows = re.findall(rb'digest = "([0-9a-f]{64})"', offline(folder, clean, sql.encode("ascii")))
    require(len(rows) == len(tables), "Incomplete financial evidence")
    return dict(zip(tables, rows, strict=True))


def refuse(folder, version):
    before = snapshot(folder)
    destination = folder.parent / "refused"
    try:
        upgrade(folder, destination, finance_format=version)
    except FinanceCopyRefused:
        require(not destination.exists() and not list(folder.parent.glob(".migo-copy-*")), "Partial publication")
        require(before == snapshot(folder), "Refused source changed")
    else:
        raise AssertionError("Unexpected finance copy")


def verify(folder, clean, own, other, *, cancel=False, mismatch=False, classified=False):
    def check(port, key):
        api = Club(port, key)
        post, login = staff_client(api, own["codes"])
        post("/staff", dict(action="current"), own["owner"], 403)
        post("/staff", dict(action="login", code=other["codes"][0]), expected=403)
        require(login(4)["roles"] == ["coach", "finance"], "Lost linked assignments")
        finance = login(7)
        if cancel:
            owner = login(0)
            if not classified:
                require(post("/report", dict(actor="owner", discrepancySummary=True), owner, 409) ==
                        {"error": "unsupported"}, "Saved club must not return zero discrepancies")
            require(post("/report", dict(actor="owner"), owner)["rows"], "Lost owner court report")
        request = dict(actor="finance", date=own["day"])
        post("/report", request, login(2), 403)
        bookings = api.read("player")
        require(api.post("player", own["move"], lookup=True)["result"] == own["receipt"], "Lost move")
        require(api.post("player", other["move"], lookup=True)["result"] is None, "Foreign move")
        moved = find(bookings, own["receipt"])
        sibling, = [b for b in bookings["bookings"] if b["id"] != moved["id"]]

        def report(after):
            result = post("/report", request, finance)
            rows = {r["number"]: r for r in result["rows"]}
            csv = result["csv"].splitlines()[1:]
            require(len(rows) == len(result["rows"]) == len(csv) == 2, "Booking lost or duplicated")
            for booking in (moved, sibling):
                row = rows[booking["number"]]
                bad = mismatch and booking == moved
                payment = "paid" if not after else "requested" if bad else "refunded"
                require(row["price"] == booking["price"] and row["provider"] == "local"
                        and row["matched"] is not bad and row["payment"] == payment, "Wrong finance row")
                status = "Отменена" if after else "Подтверждена"
                label = {"paid": "Оплачено", "requested": "Запрошен возврат", "refunded": "Возвращено"}[payment]
                match = "Расхождение" if bad else "Совпадает"
                require(f'{row["number"]};{own["day"]};{booking["start"]};{booking["price"]};'
                        f'{status};{label};{match};Не выпускался;Симулятор клуба' in csv, "CSV changed")
            require(result["total"]["discrepancies"] == int(mismatch), "Wrong discrepancy count")
            if cancel:
                details = post("/report", dict(request, discrepanciesOnly=True), finance)
                cause = "payment_receipt" if classified else "unclassified"
                require(details["total"] == dict(checkedRows=2, discrepancies=int(mismatch),
                        byReason={cause: 1} if mismatch else {}), "Wrong legacy discrepancy cause")
                if classified:
                    summary = post("/report", dict(actor="owner", date=own["day"], discrepancySummary=True), owner)
                    require(summary["rows"] == ([dict(reason=cause, bookings=1, seats=0)] if mismatch else []),
                            "Owner summary differs from finance after the second upgrade")
                require([r["number"] for r in details["rows"]] == ([moved["number"]] if mismatch else []),
                        "Legacy details lost the original discrepancy")

        report(False)
        if cancel:
            api.write("player", command("cancel", moved))
            receipt = api.write("player", command("cancel", sibling))
            deadline = time.monotonic() + 32
            while find(api.read("player"), receipt)["payment"] != "refunded":
                require(time.monotonic() < deadline, "Missing local refund")
                time.sleep(0.5)
            report(True)

    run(folder, clean, check)


def round_trip(old, clean, source, own, other):
    version = own["version"]
    before = snapshot(source)
    with TemporaryDirectory(prefix="round-trip-", dir=source.parent) as temp:
        base = Path(temp)
        rollback, target = base / "rollback", base / "updated"
        shutil.copytree(source, rollback)
        expected = evidence(rollback, clean)
        require(upgrade(source, target, finance_format=version) == version, "Format changed")
        require(reopen(target) == reopen(source), "Saved configuration changed")
        require(expected == evidence(target, clean), "History changed")
        refuse(target, version)
        verify(target, clean, own, other, cancel=True)
        with patch.object(launcher, "ROOT", old):
            verify(rollback, clean, own, other)
        print(f"Finance copy {version}: history, payment, move, CSV, refund, repeat refusal and rollback OK.", flush=True)
    require(before == snapshot(source), "Original club changed")


def negative(clean, source, own, other):
    version = own["version"]
    before = snapshot(source)
    with TemporaryDirectory(prefix="negative-", dir=source.parent) as temp:
        base = Path(temp)
        # All mutations are confined to newly generated disposable test fixtures.
        broken = base / "broken"
        shutil.copytree(source, broken)
        changed = offline(broken, clean, b"""WITH changed AS (
            UPDATE club.receipt SET snapshot=jsonb_set(snapshot,'{pricing,amounts,court}',
                to_jsonb((snapshot#>>'{pricing,amounts,court}')::int+1))
            WHERE action='book' AND snapshot->>'court'='2' AND snapshot ? 'pricing'
            RETURNING entry_id)
            SELECT count(*) AS changed FROM changed;""")
        require(b'changed = "1"' in changed, "Expected a single divergent quote")
        expected = evidence(broken, clean)
        target = base / "updated"
        upgrade(broken, target, finance_format=version)
        require(expected == evidence(target, clean), "Copy rewrote the bad quote")
        # A second opt-in upgrade on a separate stopped copy must classify the bad
        # receipt without changing either payment or how the simulator handles it.
        classified = base / "classified"
        unchanged = snapshot(target)
        require(upgrade(target, classified, legacy_format=version) == version, "Format changed")
        require(unchanged == snapshot(target), "Intermediate copy changed")
        require(expected == evidence(classified, clean), "Legacy reports rewrote the bad quote")
        verify(classified, clean, own, other, cancel=True, mismatch=True, classified=True)
        verify(target, clean, own, other, cancel=True, mismatch=True)
        # Replace just the report. Depending on the old build, the resulting
        # pair is either mixed or already current. Neither should be eligible.
        partial = base / "partial"
        shutil.copytree(source, partial)
        offline(partial, clean, finance_definition("reports.sql", "reconciliation").encode("utf-8"))
        refuse(partial, version)
        drift = base / "drift"
        shutil.copytree(source, drift)
        offline(drift, clean, b"ALTER FUNCTION club.simulate_refunds(int,int) STRICT;")
        refuse(drift, version)
        print(f"Finance copy {version}: both copies preserve quote, no ACK, valid neighbor refunded, drift refused.",
              flush=True)
    require(before == snapshot(source), "Original club changed")


def check(old):
    clean = launcher.clean_environment()
    with TemporaryDirectory(prefix="migo-finance-copy-") as temp:
        base = Path(temp).resolve()
        one, two = base / "one", base / "two"
        left = original(old, clean, one, 3)
        right = original(old, clean, two, 5)
        for folder, own, other in ((one, left, right), (two, right, left)):
            round_trip(old, clean, folder, own, other)
            negative(clean, folder, own, other)
        print("Two original PG18 directories unchanged, all files compared.")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__, allow_abbrev=False)
    parser.add_argument("--old-root", type=Path, required=True)
    check(parser.parse_args().old_root.resolve(strict=True))
