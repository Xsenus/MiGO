"""Границы времени и диапазоны на синтетическом каталоге; не API или продуктовый resolver."""
import json

from run_stand import ROOT

TIME_SQL = ROOT / "infra/stand/catalog-time-zones.sql"
RANGE_SQL = ROOT / "infra/stand/catalog-time-ranges.sql"


def day(start, end, minutes):
    return {"start": start + "Z", "end": end + "Z", "minutes": minutes, "edges": True}


def wall(offsets, utc=None):
    return {"offsets": offsets, "utc": utc + "Z" if utc else None}


# Фиксированные UTC-эталоны, не вычисленные тем же алгоритмом, что запрос.
BERLIN_DAYS = {
    "2025-03-30": day("2025-03-29T23:00:00", "2025-03-30T22:00:00", 1380),
    "2025-10-26": day("2025-10-25T22:00:00", "2025-10-26T23:00:00", 1500),
}
BERLIN_WALLS = (
    ("spring-before", "2025-03-30T01:59:00", None, wall([60], "2025-03-30T00:59:00")),
    ("spring-gap", "2025-03-30T02:30:00", None, wall([])),
    ("spring-gap-with-offset", "2025-03-30T02:30:00", 120, wall([])),
    ("spring-after", "2025-03-30T03:00:00", None, wall([120], "2025-03-30T01:00:00")),
    ("fall-unspecified", "2025-10-26T02:30:00", None, wall([60, 120])),
    ("fall-first", "2025-10-26T02:30:00", 120, wall([60, 120], "2025-10-26T00:30:00")),
    ("fall-second", "2025-10-26T02:30:00", 60, wall([60, 120], "2025-10-26T01:30:00")),
    ("fall-invalid-offset", "2025-10-26T02:30:00", 180, wall([60, 120])),
)
NOVOSIBIRSK_DAYS = {"2025-03-30": day("2025-03-29T17:00:00", "2025-03-30T17:00:00", 1440)}
UTC_DAYS = {"2025-03-30": day("2025-03-30T00:00:00", "2025-03-31T00:00:00", 1440)}


def run_sql(db, role, label, statement, **values):
    options = [part for key, value in values.items() for part in ("-v", f"{key}={value}")]
    result = db.psql(role, "migo_stand", *options, sql=statement, timeout=12)
    if result.returncode != 0:
        raise RuntimeError(f"Не прошла временная проба «{label}»: {result.stderr.strip()}")
    return result.stdout.strip()


def check_evidence(actual, expected, label):
    if actual != expected:
        raise RuntimeError(f"Расхождение времени/ресурса «{label}»: {actual!r} != {expected!r}")


def verify_zone(db, club, venue, name, days, walls=()):
    evidence = json.loads(run_sql(db, "migo_api", name, TIME_SQL.read_text(encoding="utf-8"),
        club=club, venue=venue, day_inputs=json.dumps([{"day": value} for value in days]),
        wall_inputs=json.dumps([{"probe": probe, "wall": stamp, "offset_minutes": offset}
                                for probe, stamp, offset, _ in walls])))
    check_evidence(evidence, {"zone": name, "days": days, "wall": {probe: expected for probe, _, _, expected in walls}}, name)
    return evidence


def verify_links(db, club, rows):
    result = json.loads(run_sql(db, "migo_api", "канонический ресурс площадки", """
        BEGIN READ ONLY;
        SET LOCAL migo.tenant_id = :'club';
        SELECT to_json(ARRAY(
            SELECT json_build_array(rv.tenant_id,rv.venue_id,rv.resource_id,rv.kind)
            FROM migo_catalog.resource_venue rv
            JOIN json_to_recordset(:'targets'::json) AS target(venue_id uuid,resource_id uuid)
              ON target.venue_id = rv.venue_id AND target.resource_id = rv.resource_id
            ORDER BY rv.tenant_id,rv.venue_id,rv.resource_id
        ));
        ROLLBACK;
    """, club=club, targets=json.dumps([{"venue_id": row[1], "resource_id": row[2]} for row in rows])))
    check_evidence(result, rows, "точные составные привязки ресурса")


def verify_catalog_time(db, *, club_a, club_b, site_a1, site_a2, trainer, court_a2):
    berlin = verify_zone(db, club_a, site_a1, "Europe/Berlin", BERLIN_DAYS, BERLIN_WALLS)
    novosibirsk = verify_zone(db, club_a, site_a2, "Asia/Novosibirsk", NOVOSIBIRSK_DAYS)
    utc = verify_zone(db, club_b, site_a1, "UTC", UTC_DAYS)
    print("Catalog time evidence: " + json.dumps([berlin, novosibirsk, utc], sort_keys=True))
    print("Catalog time: IANA from catalog under app LOGIN; local days 23/25/24 h and half-open UTC boundaries verified.")
    print("Catalog time: spring gap rejected even with offset; repeated minute requires +02:00/+01:00 and distinct UTC instants.")

    verify_links(db, club_a, [[club_a, site_a1, trainer, "coach"],
                              [club_a, site_a2, court_a2, "court"], [club_a, site_a2, trainer, "coach"]])
    verify_links(db, club_b, [[club_b, site_a1, trainer, "coach"]])

    # Временный EXCLUDE не запускается ролью API и не становится объектом приложения.
    early, late = (berlin["wall"][probe]["utc"] for probe in ("fall-first", "fall-second"))
    lines = run_sql(db, "migo_bootstrap", "временные ограничения диапазонов", RANGE_SQL.read_text(encoding="utf-8"),
        club_a=club_a, club_b=club_b, site_a1=site_a1, site_a2=site_a2,
        trainer=trainer, court_a2=court_a2, early=early, late=late, run=db.socket.name).splitlines()
    if len(lines) != 3 or lines[0] != "1" or lines[2] != "t":
        raise RuntimeError("Не доказано удаление временной таблицы и extension после rollback.")
    check_evidence(json.loads(lines[1]), {
        "survivors": ["a1", "a1_before", "a2", "a2_court", "b1"],
        "a1_adjacency": True, "shared_trainer_adjacency": True,
    }, "учебная смежность и конфликт по одному ресурсу")
    print("Catalog time: [) adjacency accepted; actual same-site/cross-site overlap rejected by 23P01; distinct resource/club accepted; TEMP and btree_gist rolled back.")
