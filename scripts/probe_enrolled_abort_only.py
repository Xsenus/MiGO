"""D6C3B1: mandatory rollback of one provisional expiry, disposable PostgreSQL 18."""
import argparse
import json
import os
from pathlib import Path
import re
import signal
import subprocess
import tempfile

from check_catalog import MIGRATOR, SCHEDULE_READ_PROBE, apply_catalog, fixtures
from persistent_move_restore_proof import cluster_marker, quoted_roles
from probe_booking_confirm import verify_migrations
from probe_booking_hold import migrate as apply_hold
from probe_booking_holder import ACL as HOLDER_ACL, ACTORS as HOLDERS, fixture_contract as holder_contract, migrate as apply_holder
from probe_booking_promotion import migrate as apply_promotion
from probe_enrolled_effects import login_scope
from probe_joined_session import CONTRACT as D2_CONTRACT, manifest_matches, metadata, setup as setup_d2
from probe_resolver_acl import bootstrap, require
from run_stand import Database, ROOT, clean_env

SCHEMA = "migo_d6c3b1_fixture"
ACTOR = "migo_d6c3b1_a1"
GUARD = "migo_d6c3b1_guard"
ROLES = (ACTOR, GUARD)
SQL = ROOT/"infra/stand"
CONTRACT = SQL/"d6c3b1-abort-v1.json"
PROFILE = SQL/"d6c3b1-abort-v1.sql"


def exact(db, spec, drift=""):
    functions = spec["routines"]
    tables = tuple(spec["readShape"])
    updates = spec["writeShape"]
    require(set(tables)==set(spec["guardSelect"]) and set(updates)==set(spec["guardUpdate"])
            and set(updates)<=set(tables) and all(re.fullmatch(r"migo_[a-z0-9_]+\.[a-z0-9_]+", t) for t in tables),
            "D6C3B1: несопоставимые ACL/RLS relations.")
    expected={(ACTOR,"USAGE",SCHEMA,""),(ACTOR,"EXECUTE",spec["actorExecute"],"")}
    expected.update((GUARD,"USAGE",name,"") for name in spec["guardUsage"])
    expected.update((GUARD,"EXECUTE",name,"") for name in (*spec["guardExternalExecute"],*functions))
    for json_key, permission in (("guardSelect","SELECT"),("guardUpdate","UPDATE")):
        expected.update((GUARD,permission,table,column) for table,cols in spec[json_key].items() for column in cols.split())
    actual=json.loads(bootstrap(db,"D6C3B1 effective scoped ACL",f"""
        BEGIN; {drift} {metadata(quoted_roles(ROLES))} ROLLBACK;
    """))
    tables_sql=",".join(f"'{t}'" for t in tables)
    state_filter="tenant_id = migo_catalog.tenant_scope() AND tenant_id = migo_d6c3b1_fixture.tenant()"
    subj="account_id = migo_session_store.scope_uuid('migo.session_subject_id'::text)"
    venue="venue_id = migo_d6c3b1_fixture.venue()"
    filters={"tenant":"","subject":f" AND {subj}","subjectVenue":f" AND {subj} AND {venue}",
             "venue":f" AND {venue}","holderVenue":f" AND holder_{venue}"}
    read={table:state_filter+filters[kind] for table,kind in spec["readShape"].items()}
    policies=sorted([[table,"d6c3b1_read","r",predicate,None,True,True] for table,predicate in read.items()]
                    +[[table,"d6c3b1_expire","w",read[table]+" AND state = 'held'::text",
                       read[table]+f" AND state = '{end}'::text",True,True] for table,end in updates.items()])
    definitions=json.loads(bootstrap(db,"D6C3B1 exact closed routines and applicable RLS",f"""
      BEGIN; SET LOCAL search_path=pg_catalog,pg_temp; {drift}
      SELECT jsonb_build_object(
        'policies',(SELECT jsonb_agg(jsonb_build_array(n.nspname||'.'||c.relname,p.polname,p.polcmd,
                 pg_get_expr(p.polqual,p.polrelid,true),pg_get_expr(p.polwithcheck,p.polrelid,true),
                 p.polpermissive AND p.polroles=ARRAY['{GUARD}'::regrole::oid],
                 c.relrowsecurity AND c.relforcerowsecurity) ORDER BY n.nspname,c.relname,p.polname)
          FROM pg_policy p JOIN pg_class c ON c.oid=p.polrelid JOIN pg_namespace n ON n.oid=c.relnamespace
          WHERE n.nspname||'.'||c.relname IN ({tables_sql})
            AND (0::oid=ANY(p.polroles) OR '{GUARD}'::regrole::oid=ANY(p.polroles))),
        'routines',(SELECT jsonb_object_agg(n.nspname||'.'||p.proname||'('||replace(oidvectortypes(p.proargtypes),' ','')||')',
              jsonb_build_array(p.prosecdef,p.prorettype::regtype::text,encode(sha256(convert_to(p.prosrc,'UTF8')),'hex'),
                p.proconfig,p.proowner='{GUARD}'::regrole,
                NOT EXISTS(SELECT FROM aclexplode(coalesce(p.proacl,acldefault('f',p.proowner))) WHERE grantee=0)))
          FROM pg_proc p JOIN pg_namespace n ON n.oid=p.pronamespace WHERE n.nspname='{SCHEMA}'),
        'othersClosed',NOT EXISTS(SELECT FROM pg_roles r WHERE r.rolname IN
              ('migo_api','migo_probe_resolver','migo_d2_writer','migo_d2_reader','migo_d6b2_holder_a','migo_d6b2_holder_b')
              AND has_schema_privilege(r.oid,'{SCHEMA}','USAGE,CREATE')),
        'noC2OrD5',to_regnamespace('migo_d6c2_gate') IS NULL AND to_regnamespace('migo_d5_bridge') IS NULL,
        'serverExpiry',EXISTS(SELECT FROM pg_trigger WHERE tgrelid='migo_booking.booking'::regclass
                     AND tgname='d6_guard_booking' AND tgfoid='migo_booking.guard_hold_booking()'::regprocedure
                     AND NOT tgisinternal AND tgenabled='O'));
      ROLLBACK;
    """))
    search="search_path=pg_catalog, pg_temp"
    routines={name:[*props,[search,"lock_timeout=2500ms"] if name==spec["actorExecute"] else [search],True,True]
              for name,props in functions.items()}
    return (set(map(tuple,actual["rights"]))==expected and actual["actors"]==dict.fromkeys(ROLES,True)
            and actual["owners"] and not actual["memberships"] and actual["databaseOwner"]=="migo_owner"
            and definitions=={"policies":policies,"routines":routines,"othersClosed":True,
                              "noC2OrD5":True,"serverExpiry":True})


def setup(db, dotnet, spec):
    cluster_marker(db)
    db.bootstrap()
    db.migrate(dotnet,MIGRATOR,prove_failure=False)
    apply_catalog(db,dotnet)
    fixtures(db)
    verify_migrations(db,dotnet)
    apply_hold(db,dotnet)
    apply_promotion(db,dotnet)
    apply_holder(db,dotnet)
    setup_d2(db)
    bootstrap(db,"D6C3B1 only isolated fixture roles","".join(
        f"CREATE ROLE {role} NOLOGIN NOINHERIT NOSUPERUSER NOBYPASSRLS NOCREATEROLE NOCREATEDB NOREPLICATION;"
        for role in (*HOLDERS,*ROLES)),database="postgres")
    # Тот же B2 permit профиль без изменения его грантов и без открытия HOLDER LOGIN.
    bootstrap(db,"D6C3B1 standalone overlay","BEGIN; SET LOCAL ROLE migo_owner;\n"+
        HOLDER_ACL.read_text(encoding="utf-8")+"\n"+PROFILE.read_text(encoding="utf-8")+"\nRESET ROLE;\n"+
        "\n".join(f"ALTER FUNCTION {s} OWNER TO {GUARD};" for s in (
            f"{SCHEMA}.tenant()",f"{SCHEMA}.venue()",f"{SCHEMA}.live_hold(uuid,timestamp with time zone)",
            f"{SCHEMA}.exact_pair(uuid,uuid,tstzrange,tstzrange)",spec["actorExecute"]))+"\nCOMMIT;")


def live(db, dotnet):
    resolver="migo_probe_resolver"
    with login_scope(db,(resolver,ACTOR)) as passwords:
        try:
            got=subprocess.run([dotnet,SCHEDULE_READ_PROBE,"--abort-provisional-expiry",db.socket],
                cwd=ROOT,env=db.env,input="\n".join([passwords[resolver],passwords[ACTOR],db.owner_password])+"\n",
                text=True,capture_output=True,timeout=20)
        except subprocess.TimeoutExpired:
            raise RuntimeError("D6C3B1 child fixture timeout.") from None
        facts=[line for line in got.stdout.splitlines() if line.startswith("Enrolled abort-only D6C3B1: ")]
        safe=next((line for line in got.stderr.splitlines()
                   if line.startswith("Enrolled abort-only D6C3B1 runtime: ") and len(line)<=240),"нет безопасной диагностики")
        require(got.returncode==0 and len(facts)==3,f"D6C3B1 exit {got.returncode}: {safe}")
        print("\n".join(facts),flush=True)


def main():
    parser=argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--pg-bin",type=Path,default=Path("/usr/lib/postgresql/18/bin"))
    parser.add_argument("--dotnet",default="dotnet")
    args=parser.parse_args()
    if (os.name!="posix" or os.uname().sysname!="Linux" or os.geteuid()==0
        or not all(p.is_file() for p in (MIGRATOR,SCHEDULE_READ_PROBE))):
        parser.error("Нужны непривилегированный Linux, PG18 и Release мигратора/пробы.")
    def interrupted(_signal,_frame):
        raise KeyboardInterrupt
    signal.signal(signal.SIGTERM,interrupted)
    try:
        spec=json.loads(CONTRACT.read_text(encoding="utf-8"))
        d2=json.loads(D2_CONTRACT.read_text(encoding="utf-8"))
        require(spec["version"]==1 and spec["postgresMajor"]==18 and spec["standOnly"] is True
                and spec["actor"]==ACTOR and spec["guard"]==GUARD,"Неизвестный D6C3B1 contract.")
        with tempfile.TemporaryDirectory(prefix="migo-stand-") as place:
            location=Path(place)
            db=Database(args.pg_bin.resolve(),location,clean_env())
            db.initialize()
            with db.start():
                setup(db,args.dotnet,spec)
                require(exact(db,spec)
                    and not exact(db,spec,"GRANT UPDATE (expired_at) ON migo_booking.booking TO "+GUARD+";")
                    and not exact(db,spec,"CREATE POLICY extra_d6c3b1 ON migo_booking.allocation "
                                         "AS PERMISSIVE FOR UPDATE TO PUBLIC USING (true) WITH CHECK (true);")
                    and exact(db,spec) and holder_contract(db) and manifest_matches(db,d2),
                    "D6C3B1 ACL/RLS не совпали или ранее принятый D1/D2/Hold профиль изменился.")
                print("Enrolled abort-only D6C3B1: exact NOLOGIN column/RLS and single actor EXECUTE; expired_at UPDATE and extra PUBLIC UPDATE policy drift denied before LOGIN.",flush=True)
                live(db,args.dotnet)
                require(exact(db,spec) and holder_contract(db) and manifest_matches(db,d2),
                        "D6C3B1 ACL drift after abort proof.")
        require(not location.exists(),"Не удалён временный D6C3B1 кластер.")
        print("Enrolled abort-only D6C3B1 cleanup: fixture credentials, backends and disposable cluster closed.",flush=True)
    except KeyboardInterrupt:
        raise SystemExit(130) from None
    except (OSError,RuntimeError,ValueError,subprocess.SubprocessError) as error:
        raise SystemExit(str(error)) from None


if __name__=="__main__":
    main()
