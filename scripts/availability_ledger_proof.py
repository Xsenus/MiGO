"""Проверяет инварианты единой книги на TEMP-таблицах, без продуктовой записи."""
import json

from catalog_time_proof import check_evidence, run_sql, verify_links
from run_stand import ROOT

LEDGER_SQL = ROOT / "infra/stand/availability-ledger-proof.sql"


def verify_availability_ledger(db, *, club_a, club_b, site_a1, site_a2, court_a1, court_a2, coach):
    club_a_links = [[club_a, site_a1, court_a1, "court"], [club_a, site_a1, coach, "coach"],
                    [club_a, site_a2, court_a2, "court"], [club_a, site_a2, coach, "coach"]]
    club_b_links = [[club_b, site_a1, court_a1, "court"], [club_b, site_a1, coach, "coach"]]
    verify_links(db, club_a, club_a_links)
    verify_links(db, club_b, club_b_links)
    placements = [dict(zip(("tenant", "venue", "resource", "kind"), row, strict=True))
                  for row in club_a_links + club_b_links]
    lines = run_sql(db, "migo_bootstrap", "учебная единая книга", LEDGER_SQL.read_text(encoding="utf-8"),
        run=db.socket.name, placements=json.dumps(placements), club_a=club_a, club_b=club_b,
        site_a1=site_a1, site_a2=site_a2, court_a1=court_a1, court_a2=court_a2, coach=coach).splitlines()
    if len(lines) != 3 or lines[0] != "1" or lines[2] != "t":
        raise RuntimeError("Не подтверждены маркер своего кластера и rollback объектов учебной книги.")
    check_evidence(json.loads(lines[1]), {"ledger_a": [10, 11, 20, 21, 30, 31, 40], "ledger_b": [10, 11],
        "snapshots": 3, "closures": 3, "closure_targets": 3, "empty_headers": [5],
        "exact_pair_set": True, "exact_repair_set": True}, "точные результаты единой книги")
    print("Availability ledger: one TEMP exclusion for booking and closure; canonical coach overlap across venues denied.")
    print("Availability ledger: partial and extra active allocations rejected; exact booking/repair sets, empty header is not occupied; tenant/venue/snapshot/XOR rejected; no persistent objects.")
