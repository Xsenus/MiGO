"""D6B4A: lock and prepare only, on a fresh disposable PostgreSQL 18."""
import argparse
import json
import os
from pathlib import Path
import secrets
import signal
import subprocess
import tempfile

from check_catalog import MIGRATOR, SCHEDULE_READ_PROBE
from enrolled_availability_profile import render, signatures
from persistent_move_restore_proof import quoted_roles
from probe_effective_availability import D4_CONTRACT, MANIFEST as D5_MANIFEST, effective
from probe_enrolled_availability import ACTORS as D6B3_ACTORS, MANIFEST as D6B3_MANIFEST, contract_matches, setup_profile
from probe_joined_session import CONTRACT as D2_CONTRACT, manifest_matches, metadata
from probe_resolver_acl import bootstrap, require
from run_stand import Database, ROOT, clean_env

ACTORS = ("migo_d6b4_a", "migo_d6b4_b")
READ_GUARD = "migo_d6b4_guard"
ROW_GUARD = "migo_d6b4_row_guard"
ROLES = (*ACTORS, READ_GUARD, ROW_GUARD)
LOGIN = ("migo_probe_resolver", *ACTORS, D6B3_ACTORS[0], "migo_d4_writer", "migo_d2_revoker_a")
LOCK = "migo_d6b4_gate.lock_original()"
MANIFEST = ROOT / "infra/stand/d6b4-permissions-v1.json"
ROW_SQL = ROOT / "infra/stand/d6b4-prepared-row-lock.sql"


def guarded_acl(db, read, spec, *, drift=""):
    base = json.loads(json.dumps(read).replace("d6b3", "d6b4"))
    base["reader"]["execute"].append(spec["preparedActorAdditionalExecute"])
    expected = set()
    for role, profile in ((ACTORS[0],base["reader"]),(ACTORS[1],base["reader"]),
                          (READ_GUARD,base["guard"]),(ROW_GUARD,spec["rowGuard"])):
        expected.update((role, p.upper(), obj, "") for p in ("usage","execute") for obj in profile[p])
        expected.update((role,p.upper(),obj,c) for p in ("select","update")
                        for obj,columns in profile.get(p,{}).items() for c in columns.split())
    observed = bootstrap(db,"D6B4A exact effective ACL", f"BEGIN; {drift} {metadata(quoted_roles(ROLES))} ROLLBACK;")
    actual = json.loads(observed)
    closed = bootstrap(db,"D6B4A row lock routine and policies are closed", f"""
        BEGIN; {drift}
        SELECT count(*)=4 AND bool_and(CASE p.proname
             WHEN 'allowed_org' THEN NOT p.prosecdef AND p.proowner='migo_owner'::regrole
             WHEN 'lock_original' THEN p.prosecdef AND p.proowner='{ROW_GUARD}'::regrole
             ELSE p.prosecdef AND p.proowner='{READ_GUARD}'::regrole END
          AND p.proconfig=ARRAY['search_path=pg_catalog, pg_temp']
          AND NOT EXISTS(SELECT FROM aclexplode(coalesce(p.proacl,acldefault('f',p.proowner))) x WHERE x.grantee=0))
          AND NOT has_schema_privilege('migo_api','migo_d6b4_gate','USAGE,CREATE')
          AND NOT has_schema_privilege('migo_d4_writer','migo_d6b4_gate','USAGE,CREATE')
          AND NOT has_schema_privilege('migo_d6b3_a','migo_d6b4_gate','USAGE,CREATE')
          AND NOT has_function_privilege('migo_d6b3_a','{LOCK}','EXECUTE')
          AND NOT has_function_privilege('migo_d4_writer','{LOCK}','EXECUTE')
          AND (SELECT count(*)=1 AND bool_and(polcmd='w' AND polroles=ARRAY['{ROW_GUARD}'::regrole::oid]
                    AND pg_catalog.pg_get_expr(polwithcheck,polrelid)='false')
              FROM pg_policy WHERE polname='d6b4_row_lock' AND polrelid='migo_booking.booking'::regclass)
          AND (SELECT relrowsecurity AND relforcerowsecurity FROM pg_class WHERE oid='migo_booking.booking'::regclass)
          AND NOT EXISTS(SELECT FROM pg_policy p WHERE
              ('{ROW_GUARD}'::regrole::oid=ANY(p.polroles) AND p.polname NOT IN ('d6b4_row_read','d6b4_row_lock'))
              OR (p.polrelid='migo_booking.booking'::regclass AND p.polcmd IN ('w','*') AND 0=ANY(p.polroles)))
          AND (SELECT tgenabled='O' FROM pg_trigger WHERE tgrelid='migo_booking.booking'::regclass
                  AND tgname='d6_00_hold_holder')
        FROM pg_proc p WHERE p.pronamespace='migo_d6b4_gate'::regnamespace;
        ROLLBACK;
    """)
    return (set(map(tuple,actual["rights"]))==expected and actual["actors"]==dict.fromkeys(ROLES,True)
            and not actual["memberships"] and actual["owners"] and actual["databaseOwner"]=="migo_owner" and closed=="t")


def live(db,dotnet):
    passwords={role:secrets.token_hex(24) for role in LOGIN}
    try:
        bootstrap(db,"D6B4A temporary synthetic LOGIN","BEGIN;"+"".join(
            f"ALTER ROLE {r} LOGIN PASSWORD '{key}'; GRANT CONNECT ON DATABASE migo_stand TO {r};"
            for r,key in passwords.items())+"COMMIT;")
        got=subprocess.run([dotnet,SCHEDULE_READ_PROBE,"--prepare-enrolled-hold",db.socket],
                           cwd=ROOT,env=db.env,input="\n".join([*passwords.values(),db.owner_password])+"\n",
                           text=True,capture_output=True,timeout=27)
        facts=[l for l in got.stdout.splitlines() if l.startswith("Enrolled prepare D6B4A: ")]
        safe=next((l for l in got.stderr.splitlines() if l.startswith("Enrolled prepare D6B4A runtime: ")
                   and len(l)<=230),"без безопасного сообщения")
        require(got.returncode==0 and len(facts)==4,f"D6B4A exit {got.returncode}: {safe}")
        print("\n".join(facts),flush=True)
    finally:
        bootstrap(db,"D6B4A close temporary fixture access","BEGIN;"+"".join(
            f"ALTER ROLE {r} NOLOGIN PASSWORD NULL; REVOKE CONNECT ON DATABASE migo_stand FROM {r};"
            for r in LOGIN)+"COMMIT;")
        scope=quoted_roles((*LOGIN,READ_GUARD,ROW_GUARD))
        require(bootstrap(db,"D6B4A no credentials or backends",f"""
            SELECT NOT EXISTS(SELECT FROM pg_authid WHERE rolname IN ({scope})
                AND (rolcanlogin OR rolpassword IS NOT NULL OR has_database_privilege(oid,'migo_stand','CONNECT')))
               AND NOT EXISTS(SELECT FROM pg_stat_activity WHERE usename IN ({scope}));
        """)=="t","Остались D6B4A учетные данные, роли входа или backend.")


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
        read=json.loads(D6B3_MANIFEST.read_text(encoding="utf-8"))
        d2=json.loads(D2_CONTRACT.read_text(encoding="utf-8"))
        d4=json.loads(D4_CONTRACT.read_text(encoding="utf-8"))
        d5=json.loads(D5_MANIFEST.read_text(encoding="utf-8"))
        require(spec["version"]==1 and spec["postgresMajor"]==18 and spec["standOnly"]
                and spec["rowGuardRole"]==ROW_GUARD and spec["baseAvailabilityManifest"]==D6B3_MANIFEST.name
                and spec["preparedActorAdditionalExecute"]==LOCK and read["version"]==1,"Неизвестный D6B4A manifest.")
        with tempfile.TemporaryDirectory(prefix="migo-stand-") as folder:
            location=Path(folder)
            db=Database(args.pg_bin.resolve(),location,clean_env())
            db.initialize()
            with db.start():
                setup_profile(db,args.dotnet,d5)
                bootstrap(db,"D6B4A all roles start NOLOGIN","".join(
                    f"CREATE ROLE {r} NOLOGIN NOINHERIT NOSUPERUSER NOBYPASSRLS NOCREATEROLE NOCREATEDB NOREPLICATION;"
                    for r in ROLES),database="postgres")
                bootstrap(db,"D6B4A separate prepare profile","BEGIN; SET LOCAL ROLE migo_owner;\n"+
                    render(prepare=True)+"\n"+ROW_SQL.read_text(encoding="utf-8")+"\nRESET ROLE;"+
                    "".join(f"ALTER FUNCTION {f} OWNER TO {READ_GUARD};" for f in signatures(prepare=True))+
                    f"ALTER FUNCTION {LOCK} OWNER TO {ROW_GUARD}; COMMIT;")
                require(guarded_acl(db,read,spec) and not guarded_acl(db,read,spec,drift=
                    "GRANT UPDATE(state) ON migo_booking.booking TO migo_d6b4_a;")
                    and not guarded_acl(db,read,spec,drift=
                    "ALTER POLICY d6b4_row_lock ON migo_booking.booking WITH CHECK (true);")
                    and not guarded_acl(db,read,spec,drift=
                    "CREATE POLICY fixture_drift_public ON migo_booking.booking FOR UPDATE TO PUBLIC USING (true) WITH CHECK (true);")
                    and guarded_acl(db,read,spec) and contract_matches(db,read) and effective(db,d5,d4)
                    and manifest_matches(db,d2),"D6B4A ACL/RLS drift или расширение D2/D4/D5/D6B3 до LOGIN.")
                print("Enrolled prepare D6B4A: exact separate actors and NOLOGIN guards; extra actor UPDATE, writable guard and competing PUBLIC policy rejected before LOGIN.",flush=True)
                live(db,args.dotnet)
                require(guarded_acl(db,read,spec) and contract_matches(db,read) and effective(db,d5,d4)
                        and manifest_matches(db,d2),"D6B4A ACL changed after live scope.")
        require(not location.exists(),"Временный кластер D6B4A не удалён.")
        print("Enrolled prepare D6B4A: temporary LOGIN/password/CONNECT/backends closed; disposable cluster removed.",flush=True)
    except KeyboardInterrupt:
        raise SystemExit(130) from None
    except (OSError,RuntimeError,ValueError,subprocess.SubprocessError) as error:
        raise SystemExit(str(error)) from None


if __name__=="__main__":
    main()
