"""MIGO-101-05: TEMP seed и планы чтения только в собственном одноразовом PostgreSQL 18."""
import argparse
import json
import math
import os
from pathlib import Path
import platform
import re
import signal
import statistics
import subprocess
import tempfile

from run_stand import Database, ROOT, clean_env
from seed_fixture import DEFAULT_SEED, PROFILES, VERSION, build_dataset, query_shapes

INFRA = ROOT / "infra/stand"
FIELDS = "id,org,site,resource,person,starts,ends,happened,due,active,queued,provider,reference"
PLAN = re.compile(r"MIGO_PLAN ([a-z_]+) (\d+)\Z")
DATABASE = "postgres"  # bootstrap DB одноразового initdb; не migo_stand и не DB приложения.


def measurement_sql(dataset, queries, run, repeats):
    if not re.fullmatch(r"migo-stand-[a-z0-9_]+", run) or not 3 <= repeats <= 40:
        raise ValueError("Ожидается метка собственного временного кластера и 3–40 измерений.")
    # Проверка кластера, роли и транспорта до TEMP DDL, вдобавок к точному Unix-сокету psql.
    yield f"""
BEGIN;
SET LOCAL search_path = pg_catalog, pg_temp;
SET LOCAL timezone = 'UTC';
SET LOCAL statement_timeout = '30s';
SET LOCAL lock_timeout = '2s';
SET LOCAL jit = off;
SET LOCAL max_parallel_workers_per_gather = 0;
SELECT 1 / CASE WHEN current_database() = '{DATABASE}'
     AND session_user = 'migo_bootstrap' AND current_user = session_user
     AND current_setting('migo.stand_run', true) = '{run}'
     AND current_setting('listen_addresses') = '' AND inet_server_addr() IS NULL
     AND current_setting('server_version_num')::integer / 10000 = 18
     AND NOT EXISTS (SELECT 1 FROM pg_tables
                     WHERE schemaname NOT IN ('pg_catalog','information_schema'))
     THEN 1 ELSE 0 END;
"""
    yield (INFRA / "seed-fixture.sql").read_text(encoding="utf-8")
    yield f"COPY pg_temp.migo_seed_fact ({FIELDS}) FROM STDIN WITH (FORMAT csv);\n"
    yield dataset.payload
    yield "\\.\n"
    yield f"""
SELECT 'MIGO_MANIFEST ' || json_build_object(
  'facts', count(*),
  'sha256', encode(sha256(convert_to(string_agg(concat_ws(',',{FIELDS}) || chr(10),''
                          ORDER BY id), 'UTF8')), 'hex'),
  'by_site', (SELECT json_object_agg(site,n) FROM
              (SELECT site,count(*) AS n FROM pg_temp.migo_seed_fact GROUP BY site) counts),
  'by_org', (SELECT json_object_agg(org,n) FROM
             (SELECT org,count(*) AS n FROM pg_temp.migo_seed_fact GROUP BY org) counts)
)::text FROM pg_temp.migo_seed_fact;
"""
    yield (INFRA / "seed-indexes.sql").read_text(encoding="utf-8")
    for name, query in queries.items():
        for iteration in range(repeats + 1):
            yield f"\\echo MIGO_PLAN {name} {iteration}\n"
            yield f"EXPLAIN (ANALYZE, BUFFERS, SETTINGS, FORMAT JSON) {query.sql};\n"
            yield "\\echo MIGO_END\n"
        yield f"SELECT 'MIGO_RESULT {name} ' || to_json(ARRAY({query.sql}))::text;\n"
    yield "ROLLBACK;\n"


def decode_output(output, manifest, queries, repeats):
    """Отсутствующий, повторный или повреждённый кадр ведёт к отказу, а не к неполному успеху."""
    frames, rows, actual = {}, {}, None
    current, block = None, []
    for line in output.splitlines():
        if current is not None:
            if line == "MIGO_END":
                parts = json.loads("\n".join(block))
                if not isinstance(parts, list) or len(parts) != 1 or "Plan" not in parts[0]:
                    raise ValueError("Неверная форма EXPLAIN JSON.")
                frames[current] = parts[0]
                current, block = None, []
            else:
                block.append(line)
        elif match := PLAN.fullmatch(line):
            current = match[1], int(match[2])
            if current in frames:
                raise ValueError("Дублированный замер.")
        elif line.startswith("MIGO_MANIFEST "):
            if actual is not None:
                raise ValueError("Дублированный манифест PostgreSQL.")
            actual = json.loads(line.removeprefix("MIGO_MANIFEST "))
        elif line.startswith("MIGO_RESULT "):
            _, name, payload = line.split(" ", 2)
            if name in rows:
                raise ValueError("Дублированная выборка.")
            rows[name] = json.loads(payload)
    expected = json.loads(json.dumps({key: manifest[key] for key in ("facts", "sha256", "by_site", "by_org")}))
    if actual != expected:
        raise ValueError("Данные PostgreSQL отличаются от независимого манифеста Python.")
    if rows != {name: query.expected for name, query in queries.items()}:
        raise ValueError("Результаты запросов отличаются от независимого эталона Python.")
    if current is not None or set(frames) != {(name, rep) for name in queries for rep in range(repeats + 1)}:
        raise ValueError("Не все планы запроса получены.")
    if any(plan["Plan"].get("Actual Rows") != len(rows[name]) for (name, _), plan in frames.items()):
        raise ValueError("Число строк EXPLAIN не совпадает с эталоном.")
    return {name: [frames[name, idx] for idx in range(repeats + 1)] for name in queries}


def summarize(plans):
    first, *warm = plans
    times = sorted(float(plan["Execution Time"]) for plan in warm)
    if not times or not all(math.isfinite(value) and value >= 0 for value in times):
        raise ValueError("Некорректные времена EXPLAIN.")
    def percentile(fraction):
        return times[math.ceil(fraction * len(times)) - 1]

    return {
        "first_ms": first["Execution Time"],
        "warm_samples": len(times),
        "warm_p50_ms": statistics.median(times),
        "warm_p95_ms": percentile(.95),
        "warm_p99_ms": percentile(.99),
        "warm_local_hit_blocks_total": sum(plan["Plan"].get("Local Hit Blocks", 0) for plan in warm),
    }


def run_benchmark(names, seed, repeats, pg_bin):
    if os.name != "posix" or os.uname().sysname != "Linux" or os.geteuid() == 0:
        raise RuntimeError("Нужен непривилегированный Linux-пользователь.")
    env = clean_env()
    report = {"generator": VERSION, "seed": seed, "warm_repeats": repeats, "machine": platform.machine(),
              "cpu_count": os.cpu_count(), "results": []}
    report["git_sha"] = subprocess.check_output(["git", "rev-parse", "HEAD"], cwd=ROOT, text=True).strip()
    report["git_dirty"] = bool(subprocess.check_output(["git", "status", "--porcelain"], cwd=ROOT, text=True).strip())
    report["psql"] = subprocess.check_output([pg_bin / "psql", "--version"], env=env, text=True).strip()
    with tempfile.TemporaryDirectory(prefix="migo-stand-") as folder:
        temp = Path(folder)
        database = Database(pg_bin, temp, env)
        database.initialize()
        with database.start():
            server = database.psql("migo_bootstrap", DATABASE, "-c", "SHOW server_version")
            if server.returncode or not server.stdout.startswith("18."):
                raise RuntimeError("Не подтверждена версия собственного PostgreSQL 18.")
            report["postgres"] = server.stdout.strip()
            print(json.dumps({key: value for key, value in report.items() if key != "results"}, sort_keys=True), flush=True)
            for name in names:
                dataset = build_dataset(name, seed)
                queries = query_shapes(dataset)
                result = database.psql("migo_bootstrap", DATABASE, sql="".join(
                    measurement_sql(dataset, queries, temp.name, repeats)), timeout=70)
                if result.returncode:
                    raise RuntimeError(f"Профиль {name} завершился ошибкой PostgreSQL: {result.stderr.strip()}")
                plans = decode_output(result.stdout, dataset.manifest, queries, repeats)
                existence = database.psql("migo_bootstrap", DATABASE, "-c", "SELECT NOT EXISTS "
                    "(SELECT 1 FROM pg_tables WHERE schemaname NOT IN ('pg_catalog','information_schema'));")
                if existence.returncode or existence.stdout.strip() != "t":
                    raise RuntimeError("После прогона неожиданно остались пользовательские таблицы.")
                result_queries = {key: {"rows": len(queries[key].expected), "sql": queries[key].sql,
                                        "measurements": summarize(value), "plans": value}
                                  for key, value in plans.items()}
                report["results"].append({"manifest": dataset.manifest, "queries": result_queries})
                print(json.dumps({"profile": name, "facts": dataset.manifest["facts"],
                    "sha256": dataset.manifest["sha256"], "site_1": dataset.manifest["by_site"][1],
                    "queries": {key: {"rows": value["rows"], **value["measurements"]}
                                for key, value in result_queries.items()}}, sort_keys=True), flush=True)
    if temp.exists():
        raise RuntimeError("Кластер бенчмарка не удалён.")
    return report


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--profiles", nargs="+", choices=PROFILES, default=list(PROFILES))
    parser.add_argument("--seed", type=int, default=DEFAULT_SEED)
    parser.add_argument("--warm-repeats", type=int, choices=range(3, 41), default=20)
    parser.add_argument("--pg-bin", type=Path, default=Path("/usr/lib/postgresql/18/bin"))
    parser.add_argument("--report", type=Path)
    parser.add_argument("--manifest-only", action="store_true")
    args = parser.parse_args()
    if args.manifest_only and args.report:
        parser.error("--report имеет смысл только с PostgreSQL")
    if len(set(args.profiles)) != len(args.profiles):
        parser.error("Профили нельзя повторять в одной команде.")

    def interrupted(_signal, _frame):
        raise KeyboardInterrupt

    signal.signal(signal.SIGTERM, interrupted)
    try:
        if args.manifest_only:
            print(json.dumps([build_dataset(name, args.seed).manifest for name in args.profiles], indent=2))
            return
        report = run_benchmark(args.profiles, args.seed, args.warm_repeats, args.pg_bin.resolve())
        if args.report:
            args.report.write_text(json.dumps(report, indent=2), encoding="utf-8")
        print("Seed benchmark: TEMP проекции, эталон всех выборок, удалённый PG-кластер; не продуктовые измерения.")
    except KeyboardInterrupt:
        raise SystemExit(130) from None
    except (OSError, ValueError, RuntimeError, subprocess.SubprocessError) as error:
        raise SystemExit(str(error)) from None


if __name__ == "__main__":
    main()
