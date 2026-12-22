"""D6B3: exact enrolled target and retained write boundary, on a fresh disposable PostgreSQL 18."""
import argparse
import json
import os
from pathlib import Path
import secrets
import signal
import subprocess
import tempfile

from check_catalog import MIGRATOR, SCHEDULE_READ_PROBE, apply_catalog, fixtures
from enrolled_availability_profile import render, signatures
from persistent_move_restore_proof import cluster_marker, quoted_roles
from probe_booking_confirm import verify_migrations, setup_d4_writer
from probe_booking_hold import migrate as apply_hold
from probe_booking_holder import ACL as HOLDER_ACL, ACTORS as HOLDERS, fixture_contract as holder_contract, migrate as apply_holder
from probe_booking_promotion import migrate as apply_promotion
from probe_effective_availability import D4_CONTRACT, MANIFEST as D5_MANIFEST, effective, install_bridge, migrate as apply_d5
from probe_joined_session import CONTRACT as D2_CONTRACT, manifest_matches, metadata, setup as setup_d2
from probe_resolver_acl import bootstrap, require
from run_stand import Database, ROOT, clean_env

ACTORS = ("migo_d6b3_a", "migo_d6b3_b")
GUARD = "migo_d6b3_guard"
ROLES = (*ACTORS, GUARD)
LOGIN = ("migo_probe_resolver", *ACTORS, "migo_d4_writer", "migo_d2_revoker_a", HOLDERS[0])
MANIFEST = ROOT / "infra/stand/d6b3-permissions-v1.json"
BRIDGES = signatures()


def contract_matches(db, spec, *, drift=""):
    expected = set()
    for role, boundary in (*[(r, "reader") for r in ACTORS], (GUARD, "guard")):
        permissions = spec[boundary]
        expected.update((role, p.upper(), obj, "") for p in ("usage", "execute") for obj in permissions[p])
        expected.update((role, "SELECT", obj, col) for obj, cols in permissions["select"].items() for col in cols.split())
    actual = json.loads(bootstrap(db, "D6B3 effective actor/guard ACL", f"""
        BEGIN; {drift}
        {metadata(quoted_roles(ROLES))}
        ROLLBACK;
    """))
    routines = bootstrap(db, "D6B3 fixed private guard and no ordinary D4 usage", f"""
        SELECT count(*)=3 AND bool_and(
            CASE WHEN p.proname='allowed_org' THEN NOT p.prosecdef AND p.proowner='migo_owner'::regrole
                 ELSE p.prosecdef AND p.proowner='{GUARD}'::regrole END
            AND p.proconfig=ARRAY['search_path=pg_catalog, pg_temp']
            AND NOT EXISTS(SELECT FROM aclexplode(coalesce(p.proacl,acldefault('f',p.proowner))) a WHERE a.grantee=0))
            AND NOT has_schema_privilege('migo_api','migo_d6b3_gate','USAGE,CREATE')
            AND NOT has_schema_privilege('migo_d4_writer','migo_d6b3_gate','USAGE,CREATE')
            AND NOT has_function_privilege('migo_d4_writer','{BRIDGES[1]}','EXECUTE')
            AND NOT EXISTS(SELECT FROM pg_class WHERE oid IN (
                'migo_booking.booking'::regclass,'migo_booking.booking_snapshot'::regclass,'migo_booking.allocation'::regclass,
                'migo_session_store.verified_session'::regclass,'migo_session_store.membership_admission'::regclass,
                'migo_d2_scope.venue_admission'::regclass,
                'migo_d5_availability.edition'::regclass,'migo_d5_availability.resource_scope'::regclass,
                'migo_d5_availability.publication'::regclass,'migo_d5_availability.effective_window'::regclass)
                AND NOT (relrowsecurity AND relforcerowsecurity))
        FROM pg_proc p WHERE p.pronamespace='migo_d6b3_gate'::regnamespace;
    """)
    return (set(map(tuple,actual["rights"]))==expected and actual["actors"]==dict.fromkeys(ROLES,True)
            and not actual["memberships"] and actual["owners"] and actual["databaseOwner"]=="migo_owner" and routines=="t")


def run(db, dotnet):
    secrets_by_role = {role: secrets.token_hex(24) for role in LOGIN}
    try:
        bootstrap(db, "D6B3 disposable synthetic LOGIN", "BEGIN;"+"".join(
            f"ALTER ROLE {r} LOGIN PASSWORD '{p}'; GRANT CONNECT ON DATABASE migo_stand TO {r};"
            for r,p in secrets_by_role.items())+"COMMIT;")
        got = subprocess.run([dotnet,SCHEDULE_READ_PROBE,"--enrolled-hold-availability",db.socket],
                             cwd=ROOT,env=db.env,input="\n".join([*secrets_by_role.values(),db.owner_password])+"\n",
                             text=True,capture_output=True,timeout=27)
        prefixes=("Enrolled availability D6B3: ","Enrolled recheck D6C1: ","Enrolled recheck D6C2: ",
                  "Enrolled attempt boundary D6C3A: ")
        facts=[line for line in got.stdout.splitlines() if line.startswith(prefixes)]
        proof_counts=tuple(sum(line.startswith(prefix) for line in facts) for prefix in prefixes)
        safe=next((line for line in got.stderr.splitlines() if line.startswith("Enrolled availability D6B3 runtime: ")
                   and len(line)<=250),"без безопасного сообщения")
        require(got.returncode==0 and proof_counts==(5,2,1,1),
                f"D6B3/D6C1/D6C2/D6C3A exit {got.returncode}: {safe}")
        print("\n".join(facts),flush=True)
    finally:
        bootstrap(db,"D6B3 revoke disposable LOGIN","BEGIN;"+"".join(
            f"ALTER ROLE {r} NOLOGIN PASSWORD NULL; REVOKE CONNECT ON DATABASE migo_stand FROM {r};"
            for r in LOGIN)+"COMMIT;")
        require(bootstrap(db,"D6B3 no backend, credentials or database privilege",f"""
            SELECT NOT EXISTS(SELECT FROM pg_stat_activity WHERE usename IN ({quoted_roles((*LOGIN,GUARD))}))
              AND NOT EXISTS(SELECT FROM pg_authid WHERE rolname IN ({quoted_roles((*LOGIN,GUARD))})
                AND (rolcanlogin OR rolpassword IS NOT NULL OR has_database_privilege(oid,'migo_stand','CONNECT')));
        """)=="t","Остались D6B3 fixture backend/доступ.")


def setup_profile(db,dotnet,d5):
    cluster_marker(db)
    db.bootstrap()
    db.migrate(dotnet,MIGRATOR,prove_failure=False)
    apply_catalog(db,dotnet)
    fixtures(db)
    verify_migrations(db,dotnet)
    apply_d5(db,dotnet)
    apply_hold(db,dotnet)
    apply_promotion(db,dotnet)
    apply_holder(db,dotnet)
    setup_d2(db)
    setup_d4_writer(db)
    install_bridge(db,d5)
    bootstrap(db,"D6B3 isolation roles","".join(
        f"CREATE ROLE {role} NOLOGIN NOINHERIT NOSUPERUSER NOBYPASSRLS NOCREATEROLE NOCREATEDB NOREPLICATION;"
        for role in (*ROLES,*HOLDERS)),database="postgres")
    bootstrap(db,"D6B3 read-only fixture setup","BEGIN; SET LOCAL ROLE migo_owner;\n"+
        HOLDER_ACL.read_text(encoding="utf-8")+"\n"+render()+"\nRESET ROLE;"+
        "".join(f"ALTER FUNCTION {name} OWNER TO {GUARD};" for name in BRIDGES)+"COMMIT;")


def main():
    parser=argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--pg-bin",type=Path,default=Path("/usr/lib/postgresql/18/bin"))
    parser.add_argument("--dotnet",default="dotnet")
    args=parser.parse_args()
    if (os.name!="posix" or os.uname().sysname!="Linux" or os.geteuid()==0
        or not all(p.is_file() for p in (MIGRATOR,SCHEDULE_READ_PROBE))):
        parser.error("Нужны непривилегированный Linux, PostgreSQL 18 и Release мигратора/пробы.")

    def interrupted(_signal,_frame):
        raise KeyboardInterrupt
    signal.signal(signal.SIGTERM,interrupted)
    try:
        spec=json.loads(MANIFEST.read_text(encoding="utf-8"))
        d2=json.loads(D2_CONTRACT.read_text(encoding="utf-8"))
        d4=json.loads(D4_CONTRACT.read_text(encoding="utf-8"))
        d5=json.loads(D5_MANIFEST.read_text(encoding="utf-8"))
        require(spec["standOnly"] and spec["version"]==1 and spec["postgresMajor"]==18
                and spec["readerRoles"]==list(ACTORS) and spec["guardRole"]==GUARD,"Неизвестный D6B3 manifest.")
        with tempfile.TemporaryDirectory(prefix="migo-stand-") as folder:
            location=Path(folder)
            db=Database(args.pg_bin.resolve(),location,clean_env())
            db.initialize()
            with db.start():
                setup_profile(db,args.dotnet,d5)
                require(contract_matches(db,spec) and not contract_matches(db,spec,drift=
                    "GRANT SELECT (booking_id) ON migo_booking.allocation TO migo_d6b3_a;")
                    and contract_matches(db,spec) and effective(db,d5,d4) and manifest_matches(db,d2) and holder_contract(db),
                    "D6B3 ACL/detectable drift or D2/D4/D5 boundary mismatch before LOGIN.")
                print("Enrolled availability D6B3: exact read-only actor/NOLOGIN guard manifest; leaked allocation ID grant denied; ordinary D4/D5 permissions unchanged.",flush=True)
                run(db,args.dotnet)
                require(contract_matches(db,spec) and effective(db,d5,d4) and manifest_matches(db,d2) and holder_contract(db),
                        "D6B3 exact ACL changed after the live proof.")
        require(not location.exists(),"Временный кластер D6B3 не удалён.")
        print("Enrolled availability D6B3: temporary LOGIN/password/CONNECT/backends closed and disposable cluster removed.",flush=True)
    except KeyboardInterrupt:
        raise SystemExit(130) from None
    except (OSError,RuntimeError,ValueError,subprocess.SubprocessError) as error:
        raise SystemExit(str(error)) from None


if __name__=="__main__":
    main()
