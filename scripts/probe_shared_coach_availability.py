"""C2C2 shared coach / C2C3 capacity under the same narrow disposable PostgreSQL 18 read profile."""
import argparse
import json
import os
from pathlib import Path
import signal
import subprocess
import tempfile

from check_catalog import MIGRATOR, SCHEDULE_READ_PROBE, apply_catalog, fixtures
from persistent_move_restore_proof import cluster_marker, quoted_roles
from probe_booking_confirm import verify_migrations
from probe_effective_availability import migrate as apply_d5
from probe_joined_session import metadata
from probe_pending_hold_policy import MANIFEST as D5_MANIFEST, d5_contract
from probe_resolver_acl import bootstrap, require
from run_stand import Database, ROOT, clean_env

ROLES=("migo_c2c2_policy_read","migo_c2c2_occupancy_read")
SCHEMA="migo_c2c2_read_scope"
DEMAND=f"{SCHEMA}.demand"
SQL=ROOT/"infra/stand/d6c3b2c2c2-shared-v1.sql"
MANIFEST=SQL.with_suffix(".json")


def capture(db,spec,drift=""):
    roles=quoted_roles(ROLES)
    relations=",".join("'"+r+"'" for r in sorted({t for role in spec["roles"].values() for t in role["select"]}))
    acl=json.loads(bootstrap(db,"C2C2 effective SELECT roles",f"BEGIN; {drift} {metadata(roles)} ROLLBACK;"))
    shape=json.loads(bootstrap(db,"C2C2 exact private read demand shape and applicable RLS",f"""
      BEGIN; SET LOCAL search_path=pg_catalog,pg_temp; {drift}
      SELECT jsonb_build_object(
       'policies',(SELECT jsonb_agg(jsonb_build_array(p.polrelid::regclass::text,p.polname,p.polcmd,
            pg_get_expr(p.polqual,p.polrelid,true),pg_get_expr(p.polwithcheck,p.polrelid,true),
            (SELECT array_agg(CASE r WHEN 0::oid THEN 'PUBLIC' ELSE pg_get_userbyid(r)::text END ORDER BY r::regrole::text)
             FROM unnest(p.polroles) r),p.polpermissive,c.relrowsecurity AND c.relforcerowsecurity)
            ORDER BY p.polrelid::regclass::text,p.polname)
            FROM pg_policy p JOIN pg_class c ON c.oid=p.polrelid WHERE p.polrelid::regclass::text IN ({relations})
              AND (p.polrelid='{DEMAND}'::regclass OR 0::oid=ANY(p.polroles)
                   OR '{ROLES[0]}'::regrole::oid=ANY(p.polroles) OR '{ROLES[1]}'::regrole::oid=ANY(p.polroles))),
       'constraints',(SELECT jsonb_agg(jsonb_build_array(c.conname,pg_get_constraintdef(c.oid,true),c.conenforced,c.convalidated,
                         c.condeferrable,c.condeferred) ORDER BY c.conname) FROM pg_constraint c
            WHERE c.conrelid='{DEMAND}'::regclass AND c.contype<>'n'),
       'columns',(SELECT jsonb_agg(jsonb_build_array(a.attname,a.atttypid::regtype::text,a.attnotnull,a.atthasdef)
                         ORDER BY a.attnum) FROM pg_attribute a
            WHERE a.attrelid='{DEMAND}'::regclass AND a.attnum>0 AND NOT a.attisdropped),
       'private',EXISTS(SELECT FROM pg_namespace n WHERE n.nspname='{SCHEMA}' AND n.nspowner='migo_owner'::regrole
                AND NOT EXISTS(SELECT FROM aclexplode(coalesce(n.nspacl,acldefault('n',n.nspowner))) a WHERE a.grantee=0))
         AND NOT EXISTS(SELECT FROM pg_roles r WHERE NOT r.rolsuper AND r.rolname !~ '^pg_'
                AND r.rolname NOT IN ('migo_owner',{roles}) AND has_schema_privilege(r.oid,'{SCHEMA}','USAGE,CREATE'))
         AND (SELECT count(*)=1 AND bool_and(c.oid='{DEMAND}'::regclass AND c.relowner='migo_owner'::regrole
                AND c.relrowsecurity AND c.relforcerowsecurity
                AND NOT EXISTS(SELECT FROM aclexplode(coalesce(c.relacl,acldefault('r',c.relowner))) a WHERE a.grantee=0))
              FROM pg_class c WHERE c.relnamespace='{SCHEMA}'::regnamespace AND c.relkind IN ('r','p','v','m','f'))
         AND NOT EXISTS(SELECT FROM pg_proc p WHERE p.pronamespace='{SCHEMA}'::regnamespace)
         AND NOT EXISTS(SELECT FROM pg_trigger t WHERE t.tgrelid='{DEMAND}'::regclass AND NOT t.tgisinternal),
       'isolated',to_regnamespace('migo_c3b2c1_guard') IS NULL AND to_regnamespace('migo_c3b2c2a_late') IS NULL
          AND to_regnamespace('migo_c3b2c2b_late') IS NULL AND to_regnamespace('migo_d5_bridge') IS NULL
          AND to_regnamespace('migo_hold_history') IS NULL
          AND NOT EXISTS(SELECT FROM pg_authid WHERE left(rolname,5)='migo_'
               AND rolname NOT IN ('migo_bootstrap','migo_api','migo_owner')
               AND (rolcanlogin OR rolpassword IS NOT NULL OR has_database_privilege(oid,'migo_stand','CONNECT'))),
       'origin',current_setting('session_replication_role')='origin'
      );
      ROLLBACK;
    """))
    return acl,shape


def exact(db,spec,drift=""):
    acl,shape=capture(db,spec,drift)
    expected=set()
    for role,fields in spec["roles"].items():
        expected.update((role,"USAGE",n,"") for n in fields["usage"])
        expected.update((role,"SELECT",t,c) for t,columns in fields["select"].items() for c in columns.split())
        expected.add((role,"EXECUTE","migo_catalog.tenant_scope()",""))
    return (set(map(tuple,acl["rights"]))==expected and acl["actors"]==dict.fromkeys(ROLES,True) and acl["owners"]
            and not acl["memberships"] and acl["databaseOwner"]=="migo_owner" and shape==spec["shape"])


def install(db,spec):
    cluster_marker(db)
    bootstrap(db,"C2C2 standalone NOLOGIN readers", "".join(
        f"CREATE ROLE {r} NOLOGIN NOINHERIT NOSUPERUSER NOBYPASSRLS NOCREATEROLE NOCREATEDB NOREPLICATION;" for r in ROLES
    ),database="postgres")
    bootstrap(db,"C2C2 read-demand overlay","BEGIN; SET LOCAL ROLE migo_owner; SET LOCAL search_path=pg_catalog,pg_temp;\n"+
              SQL.read_text(encoding="utf-8")+"\nCOMMIT;")
    require(exact(db,spec),"C2C2 scope contract mismatch before observations.")
    for drift in (
        f"GRANT SELECT (venue_id) ON migo_booking.allocation TO {ROLES[1]};",
        "CREATE POLICY c2c2_extra ON migo_booking.allocation FOR SELECT TO PUBLIC USING(true);",
    ):
        require(not exact(db,spec,drift),"C2C2 accepted extra ACL or applicable RLS policy.")
    require(exact(db,spec),"C2C2 failed catalog drift rollback.")
    print("C3B2C2C2 manifest: isolated native xid8 private pin, exact typed anchors and two disjoint NOLOGIN readers; no C1 or Confirm bridge, broader column/PUBLIC policy drift denied.",flush=True)


def live(db,dotnet,capacity=False):
    if capacity:
        mode="--prove-scoped-capacity-availability"
        markers=("C3B2C2C3 capacity: ","C3B2C2C3 short-circuit: ")
        failure="C3B2C2C3 runtime: "
    else:
        mode="--prove-shared-coach-availability"
        markers=("C3B2C2C2 shared: ","C3B2C2C2 rollback: ")
        failure="C3B2C2C2 runtime: "
    got=subprocess.run([dotnet,SCHEDULE_READ_PROBE,mode,db.socket],cwd=ROOT,env=db.env,
                       input=db.owner_password+"\n",capture_output=True,text=True,timeout=23)
    facts=[s for s in got.stdout.splitlines() if s.startswith(markers)]
    diagnostic=next((s for s in got.stderr.splitlines() if s.startswith(failure) and len(s)<=260),"no safe diagnostic")
    require(got.returncode==0 and len(facts)==2,f"{mode} exit {got.returncode}: {diagnostic}")
    print("\n".join(facts),flush=True)


def main():
    arg=argparse.ArgumentParser(description=__doc__)
    arg.add_argument("--pg-bin",type=Path,default=Path("/usr/lib/postgresql/18/bin"))
    arg.add_argument("--dotnet",default="dotnet")
    arg.add_argument("--capacity",action="store_true",help="C2C3: same reader scope, separate capacity cluster.")
    a=arg.parse_args()
    if (os.name!="posix" or os.uname().sysname!="Linux" or os.geteuid()==0 or
            not all(p.is_file() for p in (MIGRATOR,SCHEDULE_READ_PROBE))):
        arg.error("Нужны непривилегированный Linux, PostgreSQL 18 и Release мигратора/пробы.")

    def interrupted(_signal,_frame):
        raise KeyboardInterrupt

    signal.signal(signal.SIGTERM,interrupted)
    try:
        spec=json.loads(MANIFEST.read_text(encoding="utf-8"))
        d5=json.loads(D5_MANIFEST.read_text(encoding="utf-8"))["d5"]
        require(spec["version"]==1 and spec["standOnly"] is True and spec["postgresMajor"]==18
                and set(spec["roles"])==set(ROLES),"Unknown C2C2 read manifest.")
        with tempfile.TemporaryDirectory(prefix="migo-stand-") as place:
            folder=Path(place)
            db=Database(a.pg_bin.resolve(),folder,clean_env())
            db.initialize()
            with db.start():
                db.bootstrap()
                db.migrate(a.dotnet,MIGRATOR,prove_failure=False)
                apply_catalog(db,a.dotnet)
                fixtures(db)
                verify_migrations(db,a.dotnet)
                apply_d5(db,a.dotnet)
                require(d5_contract(db)==d5,"C2C2 original D5 seal mismatch.")
                install(db,spec)
                live(db,a.dotnet,capacity=a.capacity)
                seeded=258 if a.capacity else 2
                require(exact(db,spec) and d5_contract(db)==d5 and bootstrap(db,"Scoped read independent cleanup",f"""
                    SELECT NOT EXISTS(SELECT FROM {DEMAND}) AND NOT EXISTS(SELECT FROM migo_d4_confirm.receipt)
                     AND (SELECT count(*)={seeded} AND bool_and(state='confirmed') FROM migo_booking.booking)
                     AND (SELECT count(*)={seeded*2} AND bool_and(state='confirmed') FROM migo_booking.allocation)
                     AND NOT EXISTS(SELECT FROM pg_stat_activity WHERE backend_type='client backend' AND pid<>pg_backend_pid());
                """)=="t","C2C2 existing fixture or private rollback changed.")
        require(not folder.exists(),"C2C2 disposable cluster not removed.")
        stage="C3B2C2C3" if a.capacity else "C3B2C2C2"
        print(f"{stage} cleanup: no reader LOGIN, persisted demand, receipt or backend; temporary PG18 removed.",flush=True)
    except KeyboardInterrupt:
        raise SystemExit(130) from None
    except subprocess.TimeoutExpired:
        raise SystemExit("C2C2 bounded standalone probe timed out.") from None
    except (OSError,RuntimeError,ValueError,subprocess.SubprocessError) as error:
        raise SystemExit(str(error)) from None


if __name__=="__main__":
    main()
