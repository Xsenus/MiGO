"""D6C2: exact same-venue expired pair observation on a disposable PostgreSQL 18."""
import argparse
import json
import os
import re
from pathlib import Path
import signal
import subprocess
import tempfile

from check_catalog import MIGRATOR, SCHEDULE_READ_PROBE
from persistent_move_restore_proof import quoted_roles
from probe_effective_availability import D4_CONTRACT, MANIFEST as D5_MANIFEST, effective
from probe_enrolled_availability import MANIFEST as B3_MANIFEST, contract_matches, holder_contract, setup_profile
from probe_enrolled_effects import login_scope
from probe_joined_session import CONTRACT as D2_CONTRACT, manifest_matches, metadata
from probe_resolver_acl import bootstrap, require
from run_stand import Database, ROOT, clean_env

SCHEMA = "migo_d6c2_gate"
GUARD = "migo_d6c2_guard"
ACTORS = ("migo_d6c2_a", "migo_d6c2_b")
ROLES = (GUARD,*ACTORS)
SQL = ROOT/"infra/stand"
CONTRACT = SQL/"d6c2-observation-v1.json"
PROFILE = SQL/"d6c2-observation-v1.sql"


def exact(db,spec,drift=""):
    expected={(actor,p,obj,"") for actor in ACTORS for p,obj in (("USAGE",SCHEMA),("EXECUTE",spec["observe"]))}
    expected.update((GUARD,p,obj,"") for p,k in (("USAGE","guardUsage"),("EXECUTE","guardExecute")) for obj in spec[k])
    expected.update((GUARD,"SELECT",table,column) for table,columns in spec["guardSelect"].items()
                    for column in columns.split())
    actual=json.loads(bootstrap(db,"D6C2 exact effective read-only role profile",f"""
        BEGIN; {drift} {metadata(quoted_roles(ROLES))} ROLLBACK;
    """))
    tables=tuple(spec["policyShape"])
    require(set(tables)==set(spec["guardSelect"]) and all(re.fullmatch(r"migo_[a-z0-9_]+\.[a-z0-9_]+",t) for t in tables),
            "D6C2: неверный набор relations для exact RLS.")
    table_list=",".join(f"'{t}'" for t in tables)
    definitions=json.loads(bootstrap(db,"D6C2 exact narrow RLS and invoker/definer",f"""
        BEGIN; SET LOCAL search_path=pg_catalog,pg_temp; {drift}
        SELECT jsonb_build_object(
            'policies',(SELECT jsonb_agg(jsonb_build_array(n.nspname||'.'||c.relname,p.polname,
                         pg_get_expr(p.polqual,p.polrelid,true),p.polcmd,p.polpermissive,
                         p.polwithcheck IS NULL AND p.polroles=ARRAY['{GUARD}'::regrole::oid],
                         c.relrowsecurity AND c.relforcerowsecurity) ORDER BY n.nspname,c.relname,p.polname)
              FROM pg_policy p JOIN pg_class c ON c.oid=p.polrelid JOIN pg_namespace n ON n.oid=c.relnamespace
              WHERE n.nspname||'.'||c.relname IN ({table_list}) AND p.polcmd IN ('r','*')
                AND (0::oid=ANY(p.polroles) OR '{GUARD}'::regrole::oid=ANY(p.polroles))),
            'routines',(SELECT jsonb_object_agg(p.proname,jsonb_build_array(p.prosecdef,p.proconfig,
                   p.proowner='{GUARD}'::regrole, p.prorettype='boolean'::regtype,
                   NOT EXISTS (SELECT FROM aclexplode(coalesce(p.proacl,acldefault('f',p.proowner))) WHERE grantee=0)))
                     FROM pg_proc p WHERE p.pronamespace='{SCHEMA}'::regnamespace),
            'otherProfilesClosed',NOT EXISTS (SELECT FROM pg_roles q WHERE q.rolname IN
                ('migo_api','migo_d4_writer','migo_d6b2_holder_a','migo_d6b2_holder_b','migo_d6b3_a','migo_d6b3_b')
                AND has_schema_privilege(q.oid,'{SCHEMA}','USAGE,CREATE'))
        );
        ROLLBACK;
    """))
    tenant="tenant_id = migo_catalog.tenant_scope() AND tenant_id = migo_d6c2_gate.actor_tenant()"
    subj="account_id = migo_session_store.scope_uuid('migo.session_subject_id'::text)"
    venue="migo_session_store.scope_uuid('migo.d6c2_venue_id'::text)"
    filters={"tenant":"","subject":f" AND {subj}","subjectVenue":f" AND {subj} AND venue_id = {venue}",
             "venue":f" AND venue_id = {venue}","venueId":f" AND id = {venue}","holderVenue":f" AND holder_venue_id = {venue}"}
    # Нельзя группировать по имени ожидаемой policy: дополнительная PERMISSIVE работает через OR.
    policies=sorted([table,"d6c2_observe",tenant+filters[kind],"r",True,True,True]
                    for table,kind in spec["policyShape"].items())
    search="search_path=pg_catalog, pg_temp"
    return (set(map(tuple,actual["rights"]))==expected and actual["actors"]==dict.fromkeys(ROLES,True)
            and actual["owners"] and not actual["memberships"] and actual["databaseOwner"]=="migo_owner"
            and definitions=={"policies":policies,"otherProfilesClosed":True,"routines":{
                "observe":[True,[search,"lock_timeout=2500ms"],True,True,True],
                "live_hold":[False,[search],True,True,True],
                "exact_pair":[False,[search],True,True,True],
                "actor_tenant":[False,[search],True,False,True],
            }})


def install(db,spec):
    require(spec["version"]==1 and spec["postgresMajor"]==18 and spec["standOnly"] is True
        and tuple(spec["actors"])==ACTORS and spec["guard"]==GUARD,
        "Неизвестный D6C2 contract.")
    bootstrap(db,"D6C2 no-login isolated roles","".join(
        f"CREATE ROLE {role} NOLOGIN NOINHERIT NOSUPERUSER NOBYPASSRLS NOCREATEROLE NOCREATEDB NOREPLICATION;"
        for role in ROLES),database="postgres")
    bootstrap(db,"D6C2 read-only fixture role install","BEGIN; SET LOCAL ROLE migo_owner;\n"+
        PROFILE.read_text(encoding="utf-8")+"\nRESET ROLE;"+
        "".join(f"ALTER FUNCTION {name} OWNER TO {GUARD};" for name in (spec["observe"],*spec["private"]))+"COMMIT;")


def live(db,dotnet):
    runtime=("migo_probe_resolver",*ACTORS,"migo_d4_writer")
    with login_scope(db,runtime) as passwords:
        try:
            result=subprocess.run([dotnet,SCHEDULE_READ_PROBE,"--observe-expired-enrolled-pair",db.socket],
                cwd=ROOT,env=db.env,input="\n".join([*(passwords[r] for r in runtime),db.owner_password])+"\n",
                text=True,capture_output=True,timeout=25)
        except subprocess.TimeoutExpired as error:
            prefix="Enrolled observation D6C2 stage: "
            allowed={"fixture/setup","scope-controls","foreign-resource","policy-controls",
                     "tenant-wait","resource-wait","cleanup"}
            safe=error.stderr or b""
            if isinstance(safe,bytes):
                safe=safe.decode("utf-8",errors="replace")
            stage=next((line.removeprefix(prefix) for line in reversed(safe.splitlines())
                        if line.startswith(prefix) and line.removeprefix(prefix) in allowed),"unobserved")
            raise RuntimeError(f"D6C2 child timeout at fixture stage: {stage}.") from None
        output=[line for line in result.stdout.splitlines() if line.startswith("Enrolled observation D6C2: ")]
        safe=next((line for line in result.stderr.splitlines()
            if line.startswith("Enrolled observation D6C2 runtime: ") and len(line)<=250),"нет безопасной диагностики")
        require(result.returncode==0 and len(output)==3,f"D6C2 exit {result.returncode}: {safe}")
        print("\n".join(output),flush=True)


def main():
    p=argparse.ArgumentParser(description=__doc__)
    p.add_argument("--pg-bin",type=Path,default=Path("/usr/lib/postgresql/18/bin"))
    p.add_argument("--dotnet",default="dotnet")
    a=p.parse_args()
    if (os.name!="posix" or os.uname().sysname!="Linux" or os.geteuid()==0 or
        not all(x.is_file() for x in (MIGRATOR,SCHEDULE_READ_PROBE))):
        p.error("Нужны непривилегированный Linux, PostgreSQL 18 и Release мигратора/пробы.")
    def interrupted(_signal,_frame):
        raise KeyboardInterrupt
    signal.signal(signal.SIGTERM,interrupted)
    try:
        spec=json.loads(CONTRACT.read_text(encoding="utf-8"))
        b3=json.loads(B3_MANIFEST.read_text(encoding="utf-8"))
        d2=json.loads(D2_CONTRACT.read_text(encoding="utf-8"))
        d4=json.loads(D4_CONTRACT.read_text(encoding="utf-8"))
        d5=json.loads(D5_MANIFEST.read_text(encoding="utf-8"))
        with tempfile.TemporaryDirectory(prefix="migo-stand-") as dir_name:
            folder=Path(dir_name)
            db=Database(a.pg_bin.resolve(),folder,clean_env())
            db.initialize()
            with db.start():
                setup_profile(db,a.dotnet,d5)
                install(db,spec)
                def previous_profiles():
                    return contract_matches(db,b3) and effective(db,d5,d4) and manifest_matches(db,d2) and holder_contract(db)
                require(previous_profiles() and exact(db,spec)
                        and not exact(db,spec,"GRANT SELECT(id) ON migo_booking.allocation TO migo_d6c2_guard;")
                        and not exact(db,spec,"ALTER POLICY d6c2_observe ON migo_booking.allocation USING (true);")
                        and not exact(db,spec,f"CREATE POLICY d6c2_extra ON migo_booking.allocation "
                                             f"AS PERMISSIVE FOR SELECT TO {GUARD} USING (true);")
                        and not exact(db,spec,"CREATE POLICY d6c2_extra ON migo_booking.allocation "
                                             "AS PERMISSIVE FOR ALL TO PUBLIC USING (true);")
                        and not exact(db,spec,"GRANT EXECUTE ON FUNCTION "+spec["observe"]+" TO PUBLIC;")
                        and exact(db,spec),"D6C2 exact ACL/RLS before LOGIN, prior boundaries or drift mismatched.")
                print("Enrolled observation D6C2: exact actor USAGE/EXECUTE, closed NOLOGIN column/RLS boundary; PUBLIC/excess ACL, changed predicate and extra guard/PUBLIC policy drift denied before LOGIN; previous profiles unchanged.",flush=True)
                live(db,a.dotnet)
                require(exact(db,spec) and previous_profiles(),"D6C2 effective role boundary changed after actual probe.")
        require(not folder.exists(),"Временный D6C2 кластер не удалён.")
        print("Enrolled observation D6C2: temporary LOGIN/password/CONNECT/backend and cluster closed.",flush=True)
    except KeyboardInterrupt:
        raise SystemExit(130) from None
    except (OSError,RuntimeError,ValueError,subprocess.SubprocessError) as e:
        raise SystemExit(str(e)) from None


if __name__=="__main__":
    main()
