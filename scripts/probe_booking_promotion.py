"""D6B1 on isolated PG18: one-way in-place promotion and canonical D4 success receipt."""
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
from probe_booking_confirm import verify_migrations
from probe_booking_hold import ACTORS as HOLD_ACTORS, SCHEMA as HOLD_ACL, closed_migration as closed_d6a
from probe_booking_hold import fixture_contract as hold_contract, migrate as apply_hold
from probe_joined_session import metadata
from probe_resolver_acl import bootstrap, require
from run_stand import Database, ROOT, clean_env

VERSION = "20261217000500_BookingHoldPromotion"
HISTORY = 'migo_meta."__BookingHoldPromotionMigrationsHistory"'
ACTORS = ("migo_d6b_promote_a1", "migo_d6b_promote_b1")
ALL_ACTORS = (*HOLD_ACTORS,*ACTORS)
SCHEMA = ROOT / "infra/stand/d6b-promotion-writer.sql"
MANIFEST = ROOT / "infra/stand/d6b-promotion-permissions-v1.json"


def migrate(db,dotnet,*,reject=False):
    with db.migrator_lease() as password:
        got=subprocess.run([dotnet,MIGRATOR,"--hold-promotion",db.socket],cwd=ROOT,env=db.env,
                           input=password+"\n",text=True,capture_output=True,timeout=18)
    db.assert_migrator_revoked()
    require(got.returncode!=0 and "применение внутреннего перехода удержания" in got.stderr and "SQLSTATE 23514" in got.stderr
            if reject else got.returncode==0 and "Внутренняя версия перехода удержания подтверждена." in got.stdout,
            "Unexpected result from explicit D6B1 migration.")


EXACT_FK = ('FOREIGN KEY (tenant_id,booking_id,snapshot_id,required_booking_state) '
            'REFERENCES migo_booking.booking(tenant_id,id,current_snapshot_id,allocation_state) DEFERRABLE INITIALLY DEFERRED')
REORDERED_FK = ('FOREIGN KEY (booking_id,tenant_id,snapshot_id,required_booking_state) '
                'REFERENCES migo_booking.booking(id,tenant_id,current_snapshot_id,allocation_state) DEFERRABLE INITIALLY DEFERRED')


def empty_promotion(db):
    require(bootstrap(db,"нет D6B1 DDL после отказа","""
        SELECT NOT EXISTS(SELECT FROM pg_attribute WHERE attrelid='migo_booking.booking'::regclass
                          AND attname='promoted_at' AND NOT attisdropped)
            AND NOT EXISTS(SELECT FROM pg_constraint WHERE conrelid='migo_booking.booking'::regclass
                           AND conname='d6b_promotion_requires_receipt');
    """)=="t","D6B1 оставил часть новой схемы.")
    if bootstrap(db,"наличие D6B1 history",f"SELECT to_regclass('{HISTORY}') IS NOT NULL;")=="t":
        require(bootstrap(db,"нет успешного D6B1 Up",f"SELECT NOT EXISTS(SELECT FROM {HISTORY});")=="t",
                "Отказ D6B1 оставил успешную версию.")


def reject_drift(db,dotnet):
    # Та же миграция до fixture LOGIN. FK остаётся действующим, но порядок колонок не канонический;
    # во втором случае заменяем только stored discriminator. DROP/ADD нужны лишь для изолированной пробы.
    def replace_fk(definition,literal):
        expr = "" if literal is None else (
            f"ALTER TABLE migo_d4_confirm.receipt ALTER COLUMN required_booking_state SET EXPRESSION AS ('{literal}'::text);")
        bootstrap(db,"контролируемый standalone drift D4",f"""
            BEGIN;
            ALTER TABLE migo_d4_confirm.receipt DROP CONSTRAINT d6_receipt_requires_confirmed;
            {expr}
            ALTER TABLE migo_d4_confirm.receipt ADD CONSTRAINT d6_receipt_requires_confirmed {definition};
            COMMIT;
        """)

    for definition,literal in ((REORDERED_FK,None),(EXACT_FK,"held")):
        replace_fk(definition,literal)
        try:
            migrate(db,dotnet,reject=True)
            empty_promotion(db)
        finally:
            replace_fk(EXACT_FK,None if literal is None else "confirmed")

def verify_schema(db):
    require(closed_d6a(db) and bootstrap(db,"явная версия D6B1 и сохраняемые ограничения",f"""
       SELECT (SELECT array_agg("MigrationId") FROM {HISTORY})=ARRAY['{VERSION}']::varchar[]
         AND (SELECT count(*)=3 AND bool_and(convalidated AND condeferred AND condeferrable)
              FROM pg_constraint WHERE conname IN (
                'd6b_promotion_requires_receipt','d6_receipt_requires_confirmed','d6_allocation_follows_booking'))
         AND NOT has_schema_privilege('migo_api','migo_d4_confirm','USAGE,CREATE')
         AND to_regnamespace('migo_d6b_fixture') IS NULL
         AND NOT EXISTS(SELECT FROM pg_roles WHERE rolname IN ({quoted_roles(ACTORS)}));
    """)=="t","D6B1 не должен менять прежние границы или выдавать fixture доступ.")


def fixture_contract(db,*,drift=""):
    m=json.loads(MANIFEST.read_text(encoding="utf-8"))
    require(m["version"]==1 and m["standOnly"] and tuple(m["roles"])==ACTORS,"Неизвестная ACL версия D6B1.")
    expected={(role,k.upper(),item,"") for role in ACTORS for k in ("execute","usage") for item in m[k]}
    expected.update((role,k.upper(),table,col) for role in ACTORS for k in ("select","insert","update")
                    for table,cols in m[k].items() for col in cols.split())
    actual=json.loads(bootstrap(db,"точные effective D6B1 роли",f"""
          BEGIN; {drift} {metadata(quoted_roles(ACTORS))} ROLLBACK;
    """))
    return (set(map(tuple,actual["rights"]))==expected and actual["actors"]==dict.fromkeys(ACTORS,True)
            and actual["owners"] and not actual["memberships"] and actual["databaseOwner"]=="migo_owner"
            and bootstrap(db,"закрытый scope fixture D6B1","""
                SELECT NOT has_schema_privilege('migo_api','migo_d6b_fixture','USAGE,CREATE')
                   AND (SELECT NOT prosecdef AND proowner='migo_owner'::regrole
                              AND proconfig=ARRAY['search_path=pg_catalog, pg_temp']
                              AND NOT EXISTS(SELECT FROM aclexplode(COALESCE(proacl,acldefault('f',proowner))) a WHERE a.grantee=0)
                        FROM pg_proc WHERE oid='migo_d6b_fixture.allowed_venue(uuid,uuid)'::regprocedure);
            """)=="t")


def run(db,dotnet):
    passwords={actor:secrets.token_hex(24) for actor in ALL_ACTORS}
    try:
        bootstrap(db,"временные D6A/D6B1 LOGIN","BEGIN;"+"".join(
            f"ALTER ROLE {role} LOGIN PASSWORD '{secret}'; GRANT CONNECT ON DATABASE migo_stand TO {role};"
            for role,secret in passwords.items())+"COMMIT;")
        got=subprocess.run([dotnet,BOOKING_RACE_PROBE,"--hold-promotion",db.socket],cwd=ROOT,env=db.env,
                           input="\n".join([*passwords.values(),db.owner_password])+"\n",
                           text=True,capture_output=True,timeout=24)
        facts=[line for line in got.stdout.splitlines() if line.startswith("Booking promotion D6B1: ")]
        safe=next((line for line in got.stderr.splitlines()
                   if line.startswith("Booking promotion D6B1 runtime:") and len(line)<=260),"без безопасного сообщения")
        require(got.returncode==0 and len(facts)==2,f"D6B1 runtime (код {got.returncode}): {safe}")
        print("\n".join(facts),flush=True)
    finally:
        bootstrap(db,"закрыть только одноразовые D6 actors","BEGIN;"+"".join(
            f"ALTER ROLE {role} NOLOGIN PASSWORD NULL; REVOKE CONNECT ON DATABASE migo_stand FROM {role};"
            for role in ALL_ACTORS)+"COMMIT;")
        require(bootstrap(db,"проверка отзыва LOGIN и backend",f"""
           SELECT NOT EXISTS(SELECT FROM pg_stat_activity WHERE usename IN ({quoted_roles(ALL_ACTORS)}));
        """)=="t" and fixture_contract(db) and hold_contract(db),"Остался доступ или backend временных ролей.")


def main():
    parser=argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--pg-bin",type=Path,default=Path("/usr/lib/postgresql/18/bin"))
    parser.add_argument("--dotnet",default="dotnet")
    args=parser.parse_args()
    if (os.name!="posix" or os.uname().sysname!="Linux" or os.geteuid()==0
        or not MIGRATOR.is_file() or not BOOKING_RACE_PROBE.is_file()):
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
                verify_migrations(db,args.dotnet)
                migrate(db,args.dotnet,reject=True)
                require(bootstrap(db,"нет D6B1 DDL без D6A","""
                    SELECT NOT EXISTS(SELECT FROM pg_attribute WHERE attrelid='migo_booking.booking'::regclass
                                      AND attname='promoted_at' AND NOT attisdropped);
                  """)=="t","D6B1 создал частичную схему без D6A.")
                apply_hold(db,args.dotnet)
                reject_drift(db,args.dotnet)
                bootstrap(db,"поздний EF guard D6B1",f"""
                    SET ROLE migo_owner;
                    CREATE TABLE IF NOT EXISTS {HISTORY} ("MigrationId" varchar(150) PRIMARY KEY,"ProductVersion" varchar(32) NOT NULL);
                    ALTER TABLE {HISTORY} ADD CONSTRAINT reject_d6b_version CHECK ("MigrationId"<>'{VERSION}');
                    RESET ROLE;
                """)
                migrate(db,args.dotnet,reject=True)
                require(bootstrap(db,"нет D6B1 данных после отката",f"""
                    SELECT NOT EXISTS(SELECT FROM {HISTORY})
                    AND NOT EXISTS(SELECT FROM pg_attribute WHERE attrelid='migo_booking.booking'::regclass
                                   AND attname='promoted_at' AND NOT attisdropped)
                    AND NOT EXISTS(SELECT FROM pg_constraint WHERE conrelid='migo_booking.booking'::regclass
                                   AND conname='d6b_promotion_requires_receipt');
                """)=="t","Поздний EF отказ оставил части D6B1.")
                bootstrap(db,"убрать только test guard",f"ALTER TABLE {HISTORY} DROP CONSTRAINT reject_d6b_version;")
                migrate(db,args.dotnet)
                migrate(db,args.dotnet)
                verify_schema(db)
                print("Booking promotion D6B1: exact D6A/D4 prerequisite and reordered FK/changed discriminator denied, late EF rollback, two opt-in applies, no runtime grants.",flush=True)
                bootstrap(db,"stand-only actors A/B", "".join(
                    f"CREATE ROLE {role} NOLOGIN NOINHERIT NOSUPERUSER NOBYPASSRLS NOCREATEDB NOCREATEROLE NOREPLICATION;"
                    for role in ALL_ACTORS),database="postgres")
                bootstrap(db,"fixture ACL до LOGIN","BEGIN; SET LOCAL ROLE migo_owner;\n"+
                    HOLD_ACL.read_text(encoding="utf-8")+"\n"+SCHEMA.read_text(encoding="utf-8")+"\nCOMMIT;")
                require(hold_contract(db) and fixture_contract(db) and not fixture_contract(db,drift=
                    "GRANT UPDATE (expires_at) ON migo_booking.booking TO migo_d6b_promote_a1;")
                    and fixture_contract(db),"D6B1 fixture ACL drift или изменились права D6A.")
                run(db,args.dotnet)
        require(not location.exists(),"Не удалён кластер D6B1.")
        print("Booking promotion D6B1: cleanup of temporary roles, closed login/backend and disposable cluster.",flush=True)
    except KeyboardInterrupt:
        raise SystemExit(130) from None
    except (OSError,RuntimeError,ValueError,subprocess.SubprocessError) as error:
        raise SystemExit(str(error)) from None


if __name__=="__main__":
    main()
