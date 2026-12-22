"""D4: D2 scope/permission, D3 writer и durable success receipt внутри одного Stand PostgreSQL."""
import argparse
import json
import os
from pathlib import Path
import secrets
import signal
import subprocess
import tempfile

from check_catalog import MIGRATOR, SCHEDULE_READ_PROBE, apply_catalog, fixtures
from persistent_move_restore_proof import cluster_marker, quoted_roles
from probe_booking_ledger import install_extension, migrate as apply_ledger
from probe_joined_session import CONTRACT as D2_CONTRACT, manifest_matches, metadata, setup as setup_d2
from probe_resolver_acl import bootstrap, require, sql_result
from probe_session_store import apply_sessions, fixture_roles
from run_stand import Database, ROOT, clean_env

VERSION = "20261217000200_ConfirmLedgerBaseline"
HISTORY = 'migo_meta."__ConfirmLedgerMigrationsHistory"'
ACL = ROOT / "infra/stand/d4-confirm-writer.sql"
MANIFEST = ROOT / "infra/stand/d4-permissions-v1.json"
WRITER = "migo_d4_writer"
ACTORS = ("migo_probe_resolver", WRITER, "migo_d2_revoker_a")


def migrate(db, dotnet, *, reject=False):
    with db.migrator_lease() as password:
        got = subprocess.run([dotnet, MIGRATOR, "--booking-confirm", db.socket], cwd=ROOT, env=db.env,
                             input=password+"\n", text=True, capture_output=True, timeout=18)
    db.assert_migrator_revoked()
    require(got.returncode != 0 and "SQLSTATE 23514" in got.stderr and
            "применение внутреннего подтверждения бронирования" in got.stderr if reject else
            got.returncode == 0 and "Внутренняя версия подтверждения бронирования подтверждена." in got.stdout,
            "Unexpected opt-in D4 EF migration result.")


def verify_migrations(db, dotnet):
    migrate(db, dotnet, reject=True)
    require(bootstrap(db, "D4 без prerequisite", "SELECT to_regnamespace('migo_d4_confirm') IS NULL;") == "t",
            "Книга D4 появилась до prerequisite.")
    fixture_roles(db)
    apply_sessions(db, dotnet)
    install_extension(db)
    apply_ledger(db, dotnet)
    for _ in range(2):
        migrate(db, dotnet)
    require(bootstrap(db, "две установки D4 не активируют runtime", f"""
        SELECT (SELECT array_agg("MigrationId") FROM {HISTORY}) = ARRAY['{VERSION}']::varchar[]
           AND (SELECT count(*)=2 AND bool_and(relrowsecurity AND relforcerowsecurity AND pg_get_userbyid(relowner)='migo_owner')
                FROM pg_class WHERE relnamespace='migo_d4_confirm'::regnamespace AND relkind='r')
           AND (SELECT condeferred AND condeferrable AND convalidated FROM pg_constraint
                WHERE connamespace='migo_d4_confirm'::regnamespace AND conname='d4_receipt_exact_snapshot')
           AND NOT EXISTS(SELECT FROM pg_roles WHERE rolname='{WRITER}')
           AND NOT has_schema_privilege('migo_api','migo_d4_confirm','USAGE,CREATE');
        """) == "t", "Версия, FK или закрытый D4 migration scope не подтверждены.")
    broken = db.psql("migo_bootstrap", "migo_stand", sql="""
        BEGIN; SET LOCAL ROLE migo_owner; SET LOCAL migo.tenant_id='10000000-0000-0000-0000-000000000001';
        INSERT INTO migo_d4_confirm.receipt
        VALUES ('10000000-0000-0000-0000-000000000001','30000000-0000-0000-0000-000000000006',
                'confirm_booking','fixture-unbacked', decode(repeat('ab',32),'hex'),
                '20000000-0000-0000-0000-000000000001','40000000-0000-0000-0000-000000000089',
                '50000000-0000-0000-0000-000000000089');
        COMMIT;
        """, timeout=10)
    sql_result(broken, "deferred exact snapshot", expected_failure="23503")
    require("d4_receipt_exact_snapshot" in broken.stderr and bootstrap(db, "unbacked receipt rollback",
            "SELECT NOT EXISTS (SELECT FROM migo_d4_confirm.receipt);") == "t",
            "Квитанция ошибочно сохраняется без точного снимка.")
    print("Confirm D4: missing prerequisites rejected; two opt-in applies, one version, no runtime grants; "
          "deferred exact snapshot FK rejects receipt without booking.", flush=True)


def check_manifest(db, contract, *, drift=""):
    rows = json.loads(bootstrap(db, "точные effective D4 grants", f"""
        BEGIN; {drift}
        {metadata(quoted_roles([WRITER]))}
        ROLLBACK;
        """))
    expected = {(WRITER, "USAGE", scope, "") for scope in contract["usage"]}
    expected.update((WRITER, "EXECUTE", function, "") for function in contract["execute"])
    for access in ("select", "insert"):
        expected.update((WRITER, access.upper(), table, column)
                        for table,names in contract[access].items() for column in names.split())
    return (set(map(tuple,rows["rights"])) == expected and rows["actors"] == {WRITER:True}
            and not rows["memberships"] and rows["owners"] and rows["databaseOwner"]=="migo_owner"
            and bootstrap(db, "нет app grants вне D4 fixture роли", """
                SELECT NOT has_schema_privilege('migo_api','migo_d4_confirm','USAGE,CREATE')
                   AND NOT has_schema_privilege('migo_api','migo_booking','USAGE,CREATE');
                """) == "t")


def run(db, dotnet, contract):
    roles = quoted_roles(ACTORS)
    passwords = [secrets.token_hex(24) for _ in ACTORS]
    try:
        bootstrap(db, "временные D4/узкий D2 CONTROL/Resolver LOGIN", "BEGIN;"+"".join(
            f"ALTER ROLE {actor} LOGIN PASSWORD '{secret}'; GRANT CONNECT ON DATABASE migo_stand TO {actor};"
            for actor,secret in zip(ACTORS,passwords,strict=True))+"COMMIT;")
        got = subprocess.run([dotnet,SCHEDULE_READ_PROBE,"--confirm-durable-booking",db.socket],
                              cwd=ROOT, env=db.env, input="\n".join([*passwords,db.owner_password])+"\n",
                              text=True, capture_output=True, timeout=28)
        facts = [line for line in got.stdout.splitlines() if line.startswith("Confirm D4: ")]
        info = next((line for line in got.stderr.splitlines() if line.startswith("Booking confirm:")
                     and len(line)<=235), "без безопасного сообщения")
        require(got.returncode == 0 and len(facts)==3, f"D4 runtime не подтверждён (код {got.returncode}): {info}")
        print("\n".join(facts), flush=True)
    finally:
        bootstrap(db, "закрытие только временных D4 LOGIN", "BEGIN;"+"".join(
            f"ALTER ROLE {actor} NOLOGIN PASSWORD NULL; REVOKE CONNECT ON DATABASE migo_stand FROM {actor};"
            for actor in ACTORS)+"COMMIT;")
        require(bootstrap(db, "отзыв LOGIN и физические сессии", f"""
            SELECT NOT EXISTS (SELECT FROM pg_authid WHERE rolname IN ({roles})
                AND (rolcanlogin OR rolpassword IS NOT NULL OR has_database_privilege(oid,'migo_stand','CONNECT')))
               AND NOT EXISTS (SELECT FROM pg_stat_activity WHERE usename IN ({roles}));
            """) == "t" and check_manifest(db,contract), "После D4 остался временный доступ/отличается manifest.")


def setup_d4_writer(db):
    bootstrap(db,"закрытая D4 fixture identity",f"""
        CREATE ROLE {WRITER} NOLOGIN NOINHERIT NOSUPERUSER NOBYPASSRLS NOCREATEROLE NOCREATEDB NOREPLICATION;
        """,database="postgres")
    bootstrap(db,"D4 fixture ACL, не миграция", "BEGIN; SET LOCAL ROLE migo_owner;\n"+
        ACL.read_text(encoding="utf-8")+"\nCOMMIT;")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--pg-bin",type=Path,default=Path("/usr/lib/postgresql/18/bin"))
    parser.add_argument("--dotnet",default="dotnet")
    args = parser.parse_args()
    if (os.name != "posix" or os.uname().sysname != "Linux" or os.geteuid()==0 or not MIGRATOR.is_file()
        or not SCHEDULE_READ_PROBE.is_file()):
        parser.error("Нужны непривилегированный Linux, PG18 и Release мигратора/пробы.")
    def interrupted(_signal,_frame):
        raise KeyboardInterrupt

    signal.signal(signal.SIGTERM,interrupted)
    try:
        contract = json.loads(MANIFEST.read_text(encoding="utf-8"))
        require(contract["version"]==1 and contract["postgresMajor"]==18 and contract["standOnly"]
                and contract["role"]==WRITER, "Неизвестный D4 manifest.")
        with tempfile.TemporaryDirectory(prefix="migo-stand-") as folder:
            location = Path(folder)
            db = Database(args.pg_bin.resolve(),location,clean_env())
            db.initialize()
            with db.start():
                cluster_marker(db)
                db.bootstrap()
                db.migrate(args.dotnet,MIGRATOR,prove_failure=False)
                apply_catalog(db,args.dotnet)
                fixtures(db)
                verify_migrations(db,args.dotnet)
                setup_d2(db)
                setup_d4_writer(db)
                require(manifest_matches(db,json.loads(D2_CONTRACT.read_text(encoding="utf-8"))) and check_manifest(db,contract),
                        "D2/D4 isolated roles disagree with approved/explicit manifest.")
                require(not check_manifest(db,contract,drift="GRANT SELECT (account_id) ON migo_c1_read.session TO migo_d4_writer;")
                        and check_manifest(db,contract), "D4 manifest не отклонил legacy grant до LOGIN.")
                print("Confirm D4: exact D4 writer manifest; D2 fixture unchanged and legacy ACL drift denied before LOGIN.",flush=True)
                run(db,args.dotnet,contract)
        require(not location.exists(),"Временный standalone D4 кластер не удалён.")
        print("Confirm D4: unused LOGIN/backends closed and disposable cluster removed.",flush=True)
    except KeyboardInterrupt:
        raise SystemExit(130) from None
    except (OSError,RuntimeError,ValueError,subprocess.SubprocessError) as error:
        raise SystemExit(str(error)) from None

if __name__=="__main__":
    main()
