"""Exercise reporting with the same paid, refunded and resold bookings as the calendar."""
import csv
from http.client import HTTPConnection
from io import StringIO
import json


def read_report(api, actor, expected=200, **options):
    from check_local_club import require

    client = HTTPConnection("127.0.0.1", api.port, timeout=5)
    try:
        client.request("POST", "/local/club/report", json.dumps(dict(actor=actor, **options)), api.headers)
        res = client.getresponse()
        raw = res.read().decode()
        require(res.status == expected and "no-store" in res.getheader("Cache-Control", ""),
                f"Unexpected response for {actor} ({res.status})")
        data = json.loads(raw)
        if expected != 200:
            require(set(data) == {"error"}, "Report leaked on error")
            if expected == 413:
                require(data == {"error": "limit"}, "Wrong overflow response")
            return
        if options.get("discrepancySummary"):
            fields = {"actor", "date", "days", "total", "rows"}
            if data.get("complete") is True and options.get("completeSummary"):
                fields.add("complete")
            require(set(data) == fields and data["actor"] == "owner",
                    "Unexpected owner summary fields")
            return data
        if options.get("discrepanciesOnly"):
            require(set(data) == {"actor", "date", "days", "total", "rows"} and data["actor"] == "finance",
                    "Unexpected discrepancy fields")
            return data
        exported = list(csv.reader(StringIO(data["csv"]), delimiter=";"))
        require(len(exported) == len(data["rows"]) + 1 and all(len(r) == len(exported[0]) for r in exported),
                "CSV and on-screen report disagree")
        return data, exported[1:]
    finally:
        client.close()


def check_reports(api, day, cancelled, replacement):
    from check_local_club import command, require

    def read(actor, expected=200, **options):
        result = read_report(api, actor, expected, **options)
        if result is not None:
            raw = json.dumps(result[0], ensure_ascii=False)
            require("Саша" not in raw and "Женя" not in raw and cancelled["id"] not in raw,
                    "Unexpected personal or internal fields")
        return result

    for actor in ("player", "guest", "coach", "admin", "unknown"):
        read(actor, 403)
    for actor in ("owner", "admin", "player", "guest", "coach", "unknown"):
        read_report(api, actor, 403, discrepanciesOnly=True)
    for actor in ("finance", "admin", "player", "guest", "coach", "unknown"):
        read_report(api, actor, 403, discrepancySummary=True)
    for invalid in (dict(tenant=2), dict(venue=2), dict(date="2001-01-01"), dict(action="close")):
        read_report(api, "finance", 400, discrepanciesOnly=True, **invalid)
    for actor in ("owner", "finance"):
        read(actor, 400, tenant=2)
        read(actor, 400, date="2001-01-01")
        api.denied(actor, command("cancel", replacement))
    usage, _ = read("owner", date=day)
    require(len(usage["rows"]) == 3 and usage["total"] == {
        "booked": 2, "cancelled": 1, "attended": 0, "maintenance": 0, "capacity": 36,
    }, "Owner summary counts repairs, cancellations or resales incorrectly")
    require("MG-" not in json.dumps(usage) and "price" not in json.dumps(usage), "Owner saw payment data")
    finance, exported = read("finance", date=day)
    require(len(exported) == 3 and {row[0] for row in exported} == {item["number"] for item in finance["rows"]},
            "Financial CSV mixed in a repair or lost a booking")
    require(sum(int(row[3]) for row in exported if row[5] == "Возвращено") == cancelled["price"],
            "Exported refund disagrees with booking")
    require(finance["total"] == {"collected": cancelled["price"], "refunded": cancelled["price"],
                                 "review": 0, "requested": 0, "net": 0, "discrepancies": 0}, "Payment did not reconcile")
    require(all(b["matched"] for b in finance["rows"]), "Missing event evidence")
    week, _ = read("owner")
    require(week["total"]["capacity"] == 252 and len(week["rows"]) == 21, "Seven-day capacity")
    empty, _ = read("finance", date=week["days"][-1])
    require(not empty["rows"] and not any(empty["total"].values()), "Nonempty report for unused day")
    details = read_report(api, "finance", discrepanciesOnly=True, date=day)
    require(details == dict(actor="finance", date=day, days=week["days"], rows=[],
                            total=dict(checkedRows=3, discrepancies=0, byReason={})), "Unexpected reasons")
    print("LocalClub reports: RLS profiles, court capacity, refund, replacement, CSV and empty periods OK.")


def check_report_limit(port, key):
    """Cross the shared limit by one real seat purchase. The other two scopes must not count."""
    from check_local_club import Club, command, require

    api = Club(port, key)

    def play(actor, cmd=None):
        client = HTTPConnection("127.0.0.1", port, timeout=5)
        try:
            client.request("POST", "/local/club/play", json.dumps(
                dict(actor=actor, run=api.run, command=cmd)), api.headers)
            response = client.getresponse()
            require(response.status == 200, f"Report fixture game failed ({response.status})")
            result = json.loads(response.read())
            require(result["key"] == (cmd and cmd["key"]) and api.run in (None, result["run"]),
                    "Unexpected club or command")
            api.run = result["run"]
            return result
        finally:
            client.close()

    def verify(bookings, seats, paid_seats, **filters):
        data, csv_rows = read_report(api, "finance", **filters)
        rows = data["rows"]
        require(len(rows) == bookings + seats == len({row["number"] for row in rows})
                and sum(row["seat"] for row in rows) == seats, "Missing, duplicate or foreign reference")
        paid = (120000 if bookings else 0) + paid_seats * 45000
        require(data["total"] == dict(collected=paid, refunded=0, review=0, requested=0, net=paid, discrepancies=0),
                "Unexpected totals near report limit")
        for row, cells in zip(rows, csv_rows, strict=True):
            seat = row["seat"]
            active = row["status"] == "confirmed"
            charged = row["payment"] == "paid"
            status = (("Место подтверждено" if active else "Место отменено") if seat
                      else ("Подтверждена" if active else "Отменена"))
            payment = "Оплачено" if charged else ("Бесплатно" if seat else "Без оплаты")
            require(row["matched"] and row["number"].startswith("OP-" if seat else "MG-")
                    and row["provider"] == ("local" if charged else None)
                    and row["price"] == ((45000 if charged else 0) if seat else 120000)
                    and cells == [row["number"], row["date"], row["start"], str(row["price"]), status, payment,
                                  "Совпадает", "Не выпускался", "Симулятор клуба" if charged else ""],
                    "JSON and CSV row disagree at the combined limit")
        require(sum(r["price"] for r in rows if r["payment"] == "paid") == paid, "Wrong individual payments")
        details = read_report(api, "finance", discrepanciesOnly=True, **filters)
        require(not details["rows"] and details["total"] == dict(checkedRows=len(rows), discrepancies=0, byReason={}),
                "Wrong discrepancy limit")
        summary = read_report(api, "owner", discrepancySummary=True, **filters)
        require(read_report(api, "owner", discrepancySummary=True, completeSummary=True, **filters) == summary,
                "Complete mode changed a small report")
        require(not summary["rows"] and summary["total"] == dict(checkedBookings=bookings, checkedSeats=seats,
                bookingDiscrepancies=0, seatDiscrepancies=0), "Owner summary counts or filter changed")
        return rows

    initial = verify(250, 249, 0)
    booking_day, seat_day = initial[0]["date"], initial[-1]["date"]
    require(booking_day != seat_day, "Expected two report dates")
    play("admin")
    created = play("admin", command("create", date=seat_day, start="14:00", court=1, coach=False, terms=dict(
        minimum=1, capacity=2, cutoffMinutes=60, fee=45000, seats=dict(order="fifo", minutes=10, rejoin=True))))
    game = next(g for g in created["board"] if g["id"] == created["changed"])
    first = command("join", id=game["id"], revision=game["revision"], fee=45000)
    joined = play("player", first)
    full = verify(250, 250, 1)
    require(full[:499] == initial, "Existing rows changed at 500")
    play("player", first)
    require(verify(250, 250, 1) == full, "Replayed purchase changed the report")
    updated = next(g for g in joined["board"] if g["id"] == game["id"])
    second = command("join", id=game["id"], revision=updated["revision"], fee=45000)
    for _ in range(2):
        play("guest", second)
        read_report(api, "finance", 413)
        read_report(api, "finance", 413, discrepanciesOnly=True)
        read_report(api, "owner", 413, discrepancySummary=True)
        large = read_report(api, "owner", discrepancySummary=True, completeSummary=True)
        require(large["complete"] is True and not large["rows"] and large["total"] == dict(
            checkedBookings=250, checkedSeats=251, bookingDiscrepancies=0, seatDiscrepancies=0),
            "Wrong complete summary at exactly 501")
    read_report(api, "guest", 403)
    read_report(api, "finance", 400, tenant=2)
    combined = verify(250, 0, 0, date=booking_day) + verify(0, 251, 2, date=seat_day)
    require(combined[:500] == full and combined[500]["number"] not in {r["number"] for r in full},
            "Day filters lost, reordered or duplicated entries after overflow")
    read_report(api, "finance", 413)
    print("Combined report: 499, 250+250 with CSV, 250+251 rejected, filtered recovery, replay and scopes OK.")
