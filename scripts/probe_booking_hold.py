"""D6A: PostgreSQL holds and one-way expiry on the canonical ledger, only on a disposable Stand."""
import argparse
import json
import os
from pathlib import Path
import secrets
import signal
import subprocess
import tempfile

from check_catalog import BOOKING_RACE_PROBE, MIGRATOR, apply_catalog, fixtures
from persistent_move_restore_proof import cluster_marker, quoted_roles
from probe_booking_ledger import HISTORY as D3_HISTORY, VERSION as D3_VERSION, install_extension, migrate as apply_ledger
from probe_joined_session import metadata
from probe_resolver_acl import bootstrap, require
from probe_session_store import apply_sessions, fixture_roles
from run_stand import Database, ROOT, clean_env

VERSION = "20261217000400_BookingHoldBaseline"
HISTORY = 'migo_meta."__BookingHoldMigrationsHistory"'
ACTORS = ("migo_d6_hold_a", "migo_d6_hold_b")
SCHEMA = ROOT / "infra/stand/d6-hold-writer.sql"
MANIFEST = ROOT / "infra/stand/d6-hold-permissions-v1.json"


def migrate(db, dotnet, *, reject=False):
    with db.migrator_lease() as secret:
        got = subprocess.run([dotnet, MIGRATOR, "--booking-hold", db.socket], cwd=ROOT, env=db.env,
                             input=secret+"\n", text=True, capture_output=True, timeout=18)
    db.assert_migrator_revoked()
    require(got.returncode != 0 and "применение внутреннего удержания" in got.stderr and "SQLSTATE 23514" in got.stderr
            if reject else got.returncode == 0 and "Внутренняя версия удержания подтверждена." in got.stdout,
            "Opt-in EF миграция D6A вернула неожиданный результат.")


def closed_migration(db):
    return bootstrap(db, "проверка отсутствия runtime grants и точной D6A версии", f"""
      SELECT (SELECT array_agg("MigrationId") FROM {HISTORY})=ARRAY['{VERSION}']::varchar[]
         AND (SELECT array_agg("MigrationId") FROM {D3_HISTORY})=ARRAY['{D3_VERSION}']::varchar[]
         AND (SELECT count(*)=4 AND bool_and(relrowsecurity AND relforcerowsecurity AND relowner='migo_owner'::regrole)
              FROM pg_class WHERE relkind='r' AND relnamespace='migo_booking'::regnamespace)
         AND (SELECT condeferred AND condeferrable AND convalidated FROM pg_constraint
              WHERE conrelid='migo_booking.allocation'::regclass AND conname='d6_allocation_follows_booking')
         AND NOT has_schema_privilege('migo_api','migo_booking','USAGE,CREATE')
         AND NOT EXISTS(SELECT FROM pg_namespace n
            CROSS JOIN LATERAL aclexplode(COALESCE(n.nspacl,acldefault('n',n.nspowner))) a
            WHERE n.nspname='migo_booking' AND a.grantee=0)
         AND NOT EXISTS(SELECT FROM pg_proc p
            CROSS JOIN LATERAL aclexplode(COALESCE(p.proacl,acldefault('f',p.proowner))) a
            WHERE p.pronamespace='migo_booking'::regnamespace AND a.grantee=0);
    """)=="t"


def fixture_contract(db, *, drift=""):
    manifest=json.loads(MANIFEST.read_text(encoding="utf-8"))
    require(manifest["version"]==1 and manifest["standOnly"] and tuple(manifest["roles"])==ACTORS,
            "Неизвестный manifest D6A.")
    expected={(role,k.upper(),item,"") for role in ACTORS for k in ("execute","usage") for item in manifest[k]}
    expected.update((role,k.upper(),table,col) for role in ACTORS for k in ("select","insert","update")
                    for table,cols in manifest[k].items() for col in cols.split())
    actual=json.loads(bootstrap(db,"матрица D6A LOGIN без активности",f"""
        BEGIN; {drift} {metadata(quoted_roles(ACTORS))} ROLLBACK;
    """))
    return (set(map(tuple,actual["rights"]))==expected and actual["actors"]==dict.fromkeys(ACTORS,True)
            and not actual["memberships"] and actual["owners"] and actual["databaseOwner"]=="migo_owner"
            and bootstrap(db,"scope helper закрыт", """
                SELECT NOT has_schema_privilege('migo_api','migo_d6_fixture','USAGE,CREATE')
                   AND (SELECT NOT prosecdef AND proowner='migo_owner'::regrole
                               AND proconfig=ARRAY['search_path=pg_catalog, pg_temp']
                               AND NOT EXISTS(SELECT FROM aclexplode(COALESCE(proacl,acldefault('f',proowner))) a WHERE a.grantee=0)
                        FROM pg_proc WHERE oid='migo_d6_fixture.allowed_tenant()'::regprocedure);
            """)=="t")


def run_probe(db, dotnet):
    secrets_by_actor={actor:secrets.token_hex(24) for actor in ACTORS}
    try:
        bootstrap(db,"одноразовые D6A LOGIN","BEGIN;"+"".join(
            f"ALTER ROLE {actor} LOGIN PASSWORD '{secret}'; GRANT CONNECT ON DATABASE migo_stand TO {actor};"
            for actor,secret in secrets_by_actor.items())+"COMMIT;")
        got=subprocess.run([dotnet,BOOKING_RACE_PROBE,"--booking-hold",db.socket],cwd=ROOT,env=db.env,
                           input="\n".join([*secrets_by_actor.values(),db.owner_password])+"\n",
                           text=True,capture_output=True,timeout=22)
        facts=[line for line in got.stdout.splitlines() if line.startswith("Booking hold D6A: ")]
        info=next((line for line in got.stderr.splitlines()
                   if line.startswith("Booking hold D6A runtime:") and len(line)<=250),"без безопасного сообщения")
        require(got.returncode==0 and len(facts)==2,f"D6A runtime не подтверждён (код {got.returncode}): {info}")
        print("\n".join(facts),flush=True)
    finally:
        bootstrap(db,"отозвать D6A LOGIN","BEGIN;"+"".join(
            f"ALTER ROLE {actor} NOLOGIN PASSWORD NULL; REVOKE CONNECT ON DATABASE migo_stand FROM {actor};"
            for actor in ACTORS)+"COMMIT;")
        require(bootstrap(db,"закрыты все временные D6A backend", f"""
          SELECT NOT EXISTS(SELECT FROM pg_stat_activity WHERE usename IN ({quoted_roles(ACTORS)}));
        """)=="t" and fixture_contract(db),"Остались открытые D6A LOGIN, backend или ACL drift.")


# Одна ранее подтверждённая D3 запись, созданная ДО Up для проверки аддитивной миграции.
ORIGINAL = """
INSERT INTO migo_booking.booking(tenant_id,id,current_snapshot_id,state)
VALUES ('10000000-0000-0000-0000-000000000001','40000000-0000-0000-0000-000000000099','50000000-0000-0000-0000-000000000099','confirmed');
INSERT INTO migo_booking.booking_snapshot(tenant_id,booking_id,id,version,venue_id,game,coach_required)
VALUES ('10000000-0000-0000-0000-000000000001','40000000-0000-0000-0000-000000000099','50000000-0000-0000-0000-000000000099',1,
    '20000000-0000-0000-0000-000000000001',tstzrange('2044-02-01 12:00Z','2044-02-01 13:00Z','[)'),false);
WITH req AS (
INSERT INTO migo_booking.snapshot_requirement(tenant_id,booking_id,snapshot_id,id,venue_id,kind,game,buffer_before_seconds,buffer_after_seconds)
SELECT tenant_id,booking_id,id,'60000000-0000-0000-0000-000000000099',venue_id,'court',game,0,0
FROM migo_booking.booking_snapshot WHERE id='50000000-0000-0000-0000-000000000099' RETURNING *
)
INSERT INTO migo_booking.allocation(tenant_id,id,venue_id,resource_id,kind,during,state,booking_id,snapshot_id,requirement_id)
SELECT tenant_id,'70000000-0000-0000-0000-000000000099',venue_id,'30000000-0000-0000-0000-000000000001',
       kind,during,'confirmed',booking_id,snapshot_id,id FROM req;
"""
ORIGINAL_IMAGE = """
SELECT jsonb_build_array(
    (SELECT jsonb_agg(to_jsonb(b)-'allocation_state'-'expires_at'-'expired_at') FROM migo_booking.booking b),
    (SELECT jsonb_agg(to_jsonb(s)) FROM migo_booking.booking_snapshot s),
    (SELECT jsonb_agg(to_jsonb(r)) FROM migo_booking.snapshot_requirement r),
    (SELECT jsonb_agg(to_jsonb(a)) FROM migo_booking.allocation a),
    (SELECT pg_get_constraintdef(oid) FROM pg_constraint WHERE conrelid='migo_booking.allocation'::regclass AND conname='d3_no_overlap')
);
"""


def main():
    parser=argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--pg-bin",type=Path,default=Path("/usr/lib/postgresql/18/bin"))
    parser.add_argument("--dotnet",default="dotnet")
    args=parser.parse_args()
    if (os.name!="posix" or os.uname().sysname!="Linux" or os.geteuid()==0 or not MIGRATOR.is_file()
        or not BOOKING_RACE_PROBE.is_file()):
        parser.error("Нужны непривилегированный Linux, PG18 и Release мигратора/пробы.")

    def interrupted(_signal,_frame):
        raise KeyboardInterrupt
    signal.signal(signal.SIGTERM,interrupted)
    try:
        with tempfile.TemporaryDirectory(prefix="migo-stand-") as folder:
            location=Path(folder)
            db=Database(args.pg_bin.resolve(),location,clean_env())
            db.initialize()
            with db.start():
                cluster_marker(db)
                db.bootstrap()
                db.migrate(args.dotnet,MIGRATOR,prove_failure=False)
                apply_catalog(db,args.dotnet)
                fixtures(db)
                migrate(db,args.dotnet,reject=True)
                require(bootstrap(db,"отказ до схемы без D3","SELECT to_regnamespace('migo_booking') IS NULL;")=="t",
                        "Схема книги появилась без D3 prerequisite.")
                install_extension(db)
                apply_ledger(db,args.dotnet)
                bootstrap(db,"исходная D3 запись", "BEGIN; SET LOCAL ROLE migo_owner; "
                          "SET LOCAL migo.tenant_id='10000000-0000-0000-0000-000000000001';"+ORIGINAL+"COMMIT;")
                original=bootstrap(db,"снимок исходной D3 книги",ORIGINAL_IMAGE)
                # Проба D6A остаётся на непересекающихся окнах (D3 witness в другом дне).
                bootstrap(db,"late history rollback D6A",f"""
                    SET ROLE migo_owner;
                    CREATE TABLE IF NOT EXISTS {HISTORY} ("MigrationId" varchar(150) PRIMARY KEY,"ProductVersion" varchar(32) NOT NULL);
                    ALTER TABLE {HISTORY} ADD CONSTRAINT reject_d6_version CHECK ("MigrationId"<>'{VERSION}');
                    RESET ROLE;
                """)
                migrate(db,args.dotnet,reject=True)
                require(bootstrap(db,"проверка отката D6A",f"""
                      SELECT NOT EXISTS(SELECT FROM {HISTORY})
                        AND NOT EXISTS(SELECT FROM pg_attribute WHERE attrelid='migo_booking.booking'::regclass AND attname='expires_at')
                        AND NOT EXISTS(SELECT FROM pg_proc WHERE pronamespace='migo_booking'::regnamespace AND proname='guard_hold_booking');
                    """)=="t" and bootstrap(db,"D3 после отката",ORIGINAL_IMAGE)==original,"D6A оставила частичную схему.")
                bootstrap(db,"убрать только fixture отказ",f"ALTER TABLE {HISTORY} DROP CONSTRAINT reject_d6_version;")
                migrate(db,args.dotnet)
                migrate(db,args.dotnet)
                require(closed_migration(db) and bootstrap(db,"D3 после upgrade",ORIGINAL_IMAGE)==original
                    and bootstrap(db,"confirmed не получил hold expiry", """
                        SELECT count(*)=1 AND bool_and(state='confirmed' AND allocation_state='confirmed'
                          AND expires_at IS NULL AND expired_at IS NULL) FROM migo_booking.booking;
                    """)=="t","Опциональный Up изменил подтверждённую запись, GiST, историю или grants.")
                print("Booking hold D6A: D3 required, late EF rollback preserved existing ledger/index; idempotent explicit Up and no runtime grants.",
                      flush=True)
                bootstrap(db,"изолированные D6A роли","".join(
                    f"CREATE ROLE {role} NOLOGIN NOINHERIT NOSUPERUSER NOBYPASSRLS NOCREATEDB NOCREATEROLE NOREPLICATION;"
                    for role in ACTORS),database="postgres")
                bootstrap(db,"точные fixture grants","BEGIN; SET LOCAL ROLE migo_owner;"+SCHEMA.read_text(encoding="utf-8")+"COMMIT;")
                require(fixture_contract(db) and not fixture_contract(db,drift=
                    "GRANT UPDATE (expires_at) ON migo_booking.booking TO migo_d6_hold_a;") and fixture_contract(db),
                    "Матрица D6A не совпала или не обнаруживает реальный ACL drift.")
                run_probe(db,args.dotnet)
                # D6 применился без D4 и D1. Теперь удовлетворяем все прежние D4 prerequisite, но порядок остаётся запрещён.
                fixture_roles(db)
                apply_sessions(db,args.dotnet)
                with db.migrator_lease() as password:
                    reversed_up=subprocess.run([args.dotnet,MIGRATOR,"--booking-confirm",db.socket],cwd=ROOT,env=db.env,
                                               input=password+"\n",text=True,capture_output=True,timeout=18)
                db.assert_migrator_revoked()
                require(reversed_up.returncode != 0 and "проверка порядка D4/D6" in reversed_up.stderr and closed_migration(db)
                    and bootstrap(db,"обратный порядок не оставил D4 DDL/history", """
                      SELECT to_regnamespace('migo_d4_confirm') IS NULL
                         AND to_regclass('migo_meta."__ConfirmLedgerMigrationsHistory"') IS NULL;
                    """)=="t","Неподдержанный порядок D6 → D4 оставил схему или историю.")
                print("Booking hold D6A: standalone D3/D6 works; reversed D6-before-D4 opt-in is denied before D4 history/DDL.",flush=True)
        require(not location.exists(),"Не удалён кластер D6A.")
        print("Booking hold D6A: temporary roles/backends and disposable cluster removed.",flush=True)
    except KeyboardInterrupt:
        raise SystemExit(130) from None
    except (OSError,RuntimeError,ValueError,subprocess.SubprocessError) as error:
        raise SystemExit(str(error)) from None


if __name__=="__main__":
    main()
