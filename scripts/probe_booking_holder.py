"""D6B2: immutable holder identity tied to real D1/D2 only on disposable PG18."""
import argparse
import json
import os
from pathlib import Path
import secrets
import signal
import subprocess
import tempfile

from check_catalog import BOOKING_RACE_PROBE, MIGRATOR, SCHEDULE_READ_PROBE, apply_catalog, fixtures
from persistent_move_restore_proof import cluster_marker, quoted_roles
from probe_booking_confirm import MANIFEST as D4_MANIFEST, check_manifest as d4_contract, setup_d4_writer, verify_migrations
from probe_booking_hold import ACTORS as HOLD_ACTORS, SCHEMA as HOLD_ACL, fixture_contract as old_hold_contract, migrate as apply_hold
from probe_booking_promotion import migrate as apply_promotion
from probe_joined_session import CONTRACT as D2_MANIFEST, manifest_matches as d2_contract, metadata, setup as setup_d2
from probe_resolver_acl import bootstrap, require
from run_stand import Database, ROOT, clean_env

VERSION="20261217000600_BookingHoldHolder"
HISTORY='migo_meta."__BookingHoldHolderMigrationsHistory"'
ACTORS=("migo_d6b2_holder_a","migo_d6b2_holder_b")
RUNTIME=("migo_probe_resolver",*ACTORS,"migo_d2_revoker_a","migo_d6_hold_a")
ACL=ROOT/"infra/stand/d6b2-holder-enrollment.sql"
MANIFEST=ROOT/"infra/stand/d6b2-holder-permissions-v1.json"


def migrate(db,dotnet,*,reject=False):
    with db.migrator_lease() as secret:
        got=subprocess.run([dotnet,MIGRATOR,"--hold-holder",db.socket],cwd=ROOT,env=db.env,
                           input=secret+"\n",text=True,capture_output=True,timeout=18)
    db.assert_migrator_revoked()
    require(got.returncode!=0 and "применение внутренней идентичности держателя" in got.stderr and "SQLSTATE 23514" in got.stderr
            if reject else got.returncode==0 and "Внутренняя версия держателя подтверждена." in got.stdout,
            "Unexpected result from explicit D6B2 holder migration.")


def empty_holder(db):
    require(bootstrap(db,"отсутствие частичного holder DDL", """
        SELECT NOT EXISTS(SELECT FROM pg_attribute WHERE attrelid='migo_booking.booking'::regclass
                          AND attname='holder_admission_id' AND NOT attisdropped)
           AND NOT EXISTS(SELECT FROM pg_trigger WHERE tgrelid='migo_booking.booking'::regclass
                          AND tgname='d6_00_hold_holder');
    """)=="t","Поздний/ранний отказ оставил частичную holder схему.")
    if bootstrap(db,"история D6B2 существует?",f"SELECT to_regclass('{HISTORY}') IS NOT NULL;")=="t":
        require(bootstrap(db,"нет успешной версии",f"SELECT NOT EXISTS(SELECT FROM {HISTORY});")=="t",
                "Неуспешный Up записал историю D6B2.")


def fixture_contract(db,*,drift=""):
    m=json.loads(MANIFEST.read_text(encoding="utf-8"))
    require(m["version"]==1 and m["standOnly"] and tuple(m["roles"])==ACTORS,"Неизвестный manifest D6B2.")
    expected={(role,p.upper(),item,"") for role in ACTORS for p in ("usage","execute") for item in m[p]}
    expected.update((role,p.upper(),table,col) for role in ACTORS for p in ("select","insert")
                    for table,cols in m[p].items() for col in cols.split())
    actual=json.loads(bootstrap(db,"effective D6B2 ACL",f"""
        BEGIN; {drift} {metadata(quoted_roles(ACTORS))} ROLLBACK;
    """))
    return (set(map(tuple,actual["rights"]))==expected and actual["actors"]==dict.fromkeys(ACTORS,True)
            and actual["owners"] and not actual["memberships"] and actual["databaseOwner"]=="migo_owner"
            and bootstrap(db,"закрытые fixture схема/permit/helper","""
                SELECT NOT has_schema_privilege('migo_api','migo_d6b2_fixture','USAGE,CREATE')
                  AND (SELECT relrowsecurity AND relforcerowsecurity AND relowner='migo_owner'::regrole
                    FROM pg_class WHERE oid='migo_d6b2_fixture.permit'::regclass)
                  AND (SELECT NOT prosecdef AND proowner='migo_owner'::regrole
                       AND proconfig=ARRAY['search_path=pg_catalog, pg_temp']
                       AND NOT EXISTS(SELECT FROM aclexplode(COALESCE(proacl,acldefault('f',proowner))) a WHERE a.grantee=0)
                       FROM pg_proc WHERE oid='migo_d6b2_fixture.allowed_org(uuid)'::regprocedure);
            """)=="t")


def run(db,dotnet):
    passwords={role:secrets.token_hex(24) for role in RUNTIME}
    try:
        bootstrap(db,"открыть только fixture LOGIN","BEGIN;"+"".join(
            f"ALTER ROLE {role} LOGIN PASSWORD '{secret}'; GRANT CONNECT ON DATABASE migo_stand TO {role};"
            for role,secret in passwords.items())+"COMMIT;")
        groups=((SCHEDULE_READ_PROBE,"--enrolled-hold-holder",[*list(passwords.values())[:4],db.owner_password],2),
                (BOOKING_RACE_PROBE,"--replace-revoked-enrolled-hold",[passwords["migo_d6_hold_a"],db.owner_password],1))
        for tool,mode,credentials,count in groups:
            got=subprocess.run([dotnet,tool,mode,db.socket],cwd=ROOT,env=db.env,
                               input="\n".join(credentials)+"\n",text=True,capture_output=True,timeout=24)
            facts=[line for line in got.stdout.splitlines() if line.startswith("Booking holder D6B2: ")]
            safe=next((line for line in got.stderr.splitlines()
                       if line.startswith(("Booking holder D6B2 runtime:","Booking holder D6B2 replacement:"))
                       and len(line)<=240),"без безопасного сообщения")
            require(got.returncode==0 and len(facts)==count,f"D6B2 probe {mode}, код {got.returncode}: {safe}")
            print("\n".join(facts),flush=True)
    finally:
        bootstrap(db,"закрыть тем же fixture ролям LOGIN","BEGIN;"+"".join(
            f"ALTER ROLE {role} NOLOGIN PASSWORD NULL; REVOKE CONNECT ON DATABASE migo_stand FROM {role};"
            for role in passwords)+"COMMIT;")
        require(bootstrap(db,"нет временных backend/LOGIN",f"""
            SELECT NOT EXISTS(SELECT FROM pg_stat_activity WHERE usename IN ({quoted_roles(RUNTIME)}))
               AND NOT EXISTS(SELECT FROM pg_authid WHERE rolname IN ({quoted_roles(RUNTIME)})
                             AND (rolcanlogin OR rolpassword IS NOT NULL OR has_database_privilege(oid,'migo_stand','CONNECT')));
        """)=="t" and fixture_contract(db) and old_hold_contract(db),"Остались fixture LOGIN/backend или изменилась роль.")
        require(d2_contract(db,json.loads(D2_MANIFEST.read_text(encoding="utf-8"))) and
            d4_contract(db,json.loads(D4_MANIFEST.read_text(encoding="utf-8"))),"ACL принятых D2/D4 ролей изменён.")


def main():
    parser=argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--pg-bin",type=Path,default=Path("/usr/lib/postgresql/18/bin"))
    parser.add_argument("--dotnet",default="dotnet")
    args=parser.parse_args()
    if (os.name!="posix" or os.uname().sysname!="Linux" or os.geteuid()==0 or
        not all(p.is_file() for p in [MIGRATOR,SCHEDULE_READ_PROBE,BOOKING_RACE_PROBE])):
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
                apply_hold(db,args.dotnet)
                migrate(db,args.dotnet,reject=True)
                empty_holder(db)
                apply_promotion(db,args.dotnet)
                bootstrap(db,"поздний тестовый EF guard",f"""
                   SET ROLE migo_owner;
                   CREATE TABLE IF NOT EXISTS {HISTORY} ("MigrationId" varchar(150) PRIMARY KEY,"ProductVersion" varchar(32) NOT NULL);
                   ALTER TABLE {HISTORY} ADD CONSTRAINT reject_d6b2_version CHECK ("MigrationId"<>'{VERSION}');
                   RESET ROLE;
                """)
                migrate(db,args.dotnet,reject=True)
                empty_holder(db)
                bootstrap(db,"убрать только тестовый guard",f"ALTER TABLE {HISTORY} DROP CONSTRAINT reject_d6b2_version;")
                migrate(db,args.dotnet)
                migrate(db,args.dotnet)
                require(bootstrap(db,"точная holder версия без grants",f"""
                    SELECT (SELECT array_agg("MigrationId") FROM {HISTORY})=ARRAY['{VERSION}']::varchar[]
                       AND (SELECT convalidated AND NOT condeferred FROM pg_constraint
                            WHERE conrelid='migo_booking.booking'::regclass AND conname='d6b2_holder_admission'
                                  AND confrelid='migo_session_store.membership_admission'::regclass)
                       AND (SELECT convalidated AND condeferred FROM pg_constraint
                            WHERE conrelid='migo_booking.booking'::regclass AND conname='d6b2_holder_exact_snapshot')
                       AND NOT has_schema_privilege('migo_api','migo_booking','USAGE,CREATE')
                       AND NOT EXISTS(SELECT FROM pg_roles WHERE rolname IN ({quoted_roles(ACTORS)}));
                """)=="t","D6B2 Up не оставил точную версию или выдал actor/runtime доступ.")
                print("Booking holder D6B2: D1/D6B1 prerequisite, late EF rollback, exact immutable holder FK, two explicit idempotent Up; no runtime grants.",flush=True)
                setup_d2(db)
                setup_d4_writer(db)
                bootstrap(db,"закрытые только synthetic roles",
                          "".join(f"CREATE ROLE {actor} NOLOGIN NOINHERIT NOSUPERUSER NOBYPASSRLS NOCREATEROLE NOCREATEDB NOREPLICATION;"
                                  for actor in (*HOLD_ACTORS,*ACTORS)),database="postgres")
                bootstrap(db,"точные fixture права","BEGIN; SET LOCAL ROLE migo_owner;\n"+
                          HOLD_ACL.read_text(encoding="utf-8")+"\n"+ACL.read_text(encoding="utf-8")+"\nCOMMIT;")
                require(fixture_contract(db) and not fixture_contract(db,drift=
                    "GRANT UPDATE (holder_admission_id) ON migo_booking.booking TO migo_d6b2_holder_a;")
                    and fixture_contract(db) and old_hold_contract(db)
                    and d2_contract(db,json.loads(D2_MANIFEST.read_text(encoding="utf-8")))
                    and d4_contract(db,json.loads(D4_MANIFEST.read_text(encoding="utf-8"))),
                    "D6B2 не обнаружил drift или изменил разрешения прежней роли.")
                run(db,args.dotnet)
        require(not location.exists(),"Не удалён кластер D6B2.")
        print("Booking holder D6B2: all temporary login/backend closed; disposable cluster removed.",flush=True)
    except KeyboardInterrupt:
        raise SystemExit(130) from None
    except (OSError,RuntimeError,ValueError,subprocess.SubprocessError) as error:
        raise SystemExit(str(error)) from None


if __name__=="__main__":
    main()
