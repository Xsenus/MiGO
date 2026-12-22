"""Exercise reporting with the same paid, refunded and resold bookings as the calendar."""
import csv
from http.client import HTTPConnection
from io import StringIO
import json


def check_reports(api, day, cancelled, replacement):
    from check_local_club import command, require

    def read(actor, expected=200, **options):
        with_connection = HTTPConnection("127.0.0.1", api.port, timeout=5)
        try:
            with_connection.request("POST", "/local/club/report", json.dumps(dict(actor=actor, **options)), api.headers)
            res = with_connection.getresponse()
            raw = res.read().decode()
            require(res.status == expected and "no-store" in res.getheader("Cache-Control", ""),
                    f"Unexpected response for {actor} ({res.status})")
            data = json.loads(raw)
            if expected != 200:
                require(set(data) == {"error"}, "Report leaked on error")
                return
            require("Саша" not in raw and "Женя" not in raw and cancelled["id"] not in raw,
                    "Unexpected personal or internal fields")
            exported = list(csv.reader(StringIO(data["csv"]), delimiter=";"))
            require(len(exported) == len(data["rows"]) + 1 and all(len(r) == len(exported[0]) for r in exported),
                    "CSV and on-screen report disagree")
            return data, exported[1:]
        finally:
            with_connection.close()

    for actor in ("player", "guest", "coach", "admin", "unknown"):
        read(actor, 403)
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
    print("LocalClub reports: RLS profiles, court capacity, refund, replacement, CSV and empty periods OK.")
