"""C2C1: exact existing pair before and after provisional release, same native xid8."""
import argparse
import json
import os
from pathlib import Path
import signal
import subprocess
import tempfile

from check_catalog import MIGRATOR, SCHEDULE_READ_PROBE
from persistent_move_restore_proof import cluster_marker, quoted_roles
from probe_effective_availability import migrate as apply_d5
from probe_historical_hold_receipt import MANIFEST as HISTORY, exact as history_exact, prepare as history_baseline
from probe_joined_session import metadata
from probe_pending_hold_authority import (MANIFEST as C2A, capture as capture_a, exact as exact_a, install as install_a)
from probe_pending_hold_policy import (MANIFEST as C2B, PIN, WITNESS, capture as capture_b, d5_contract,
                                       exact as exact_b, install as install_b)
from probe_pending_hold_witness import (MANIFEST as C1, capture as capture_c1, exact as exact_c1,
                                        install as install_c1, old_rights, probe as c1_probe)
from probe_resolver_acl import bootstrap, require
from run_stand import Database, ROOT, clean_env

ROLES=("migo_c2c_policy_read","migo_c2c_occupancy_read")
SQL=ROOT/"infra/stand/d6c3b2c2c-read-v1.sql"
MANIFEST=SQL.with_suffix(".json")


def capture(db,spec,drift=""):
    roles=quoted_roles(ROLES)
    relations=",".join("'"+r+"'" for r in sorted({t for role_spec in spec["roles"].values() for t in role_spec["select"]}))
    acl=json.loads(bootstrap(db,"C2C1 exact independent SELECT roles",f"""
        BEGIN; {drift}
        {metadata(roles)}
        ROLLBACK;
    """))
    shape=json.loads(bootstrap(db,"C2C1 exact applicable RLS",f"""
        BEGIN; SET LOCAL search_path=pg_catalog,pg_temp; {drift}
        SELECT jsonb_build_object(
         'policies',(SELECT jsonb_agg(jsonb_build_array(p.polrelid::regclass::text,p.polname,p.polcmd,
              pg_get_expr(p.polqual,p.polrelid,true),pg_get_expr(p.polwithcheck,p.polrelid,true),
              (SELECT array_agg(CASE r WHEN 0::oid THEN 'PUBLIC' ELSE pg_get_userbyid(r)::text END ORDER BY r::regrole::text)
               FROM unnest(p.polroles) r),p.polpermissive,c.relrowsecurity AND c.relforcerowsecurity)
              ORDER BY p.polrelid::regclass::text,p.polname)
              FROM pg_policy p JOIN pg_class c ON c.oid=p.polrelid
              WHERE p.polrelid::regclass::text IN ({relations})
                AND (0::oid=ANY(p.polroles) OR '{ROLES[0]}'::regrole::oid=ANY(p.polroles)
                      OR '{ROLES[1]}'::regrole::oid=ANY(p.polroles))),
         'privateWitness',NOT EXISTS(SELECT FROM pg_roles r WHERE NOT r.rolsuper AND r.rolname !~ '^pg_'
                 AND r.rolname NOT IN ('migo_owner','migo_c3b2c1_cleanup','migo_c3b2c2a_authority','migo_c3b2c2b_policy',{roles})
                 AND has_schema_privilege(r.oid,'migo_c3b2c1_guard','USAGE,CREATE'))
           AND NOT EXISTS(SELECT FROM pg_namespace n, LATERAL aclexplode(coalesce(n.nspacl,acldefault('n',n.nspowner))) a
                          WHERE n.nspname='migo_c3b2c1_guard' AND a.grantee=0),
         'closedActors',NOT EXISTS(SELECT FROM pg_authid WHERE left(rolname,5)='migo_'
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


def previous_readers(db, specs):
    out=[]
    for read,spec in zip((capture_c1,capture_a,capture_b),specs,strict=True):
        acl,shape=read(db,spec)
        acl["rights"]=sorted(acl["rights"])
        out.append([acl,shape])
    return out


def install(db, specs, spec):
    cluster_marker(db)
    previous=previous_readers(db,specs)
    bootstrap(db,"C2C1 temporary profile roles (NOLOGIN)", "".join(
        f"CREATE ROLE {r} NOLOGIN NOINHERIT NOSUPERUSER NOBYPASSRLS NOCREATEROLE NOCREATEDB NOREPLICATION;" for r in ROLES
    ),database="postgres")
    bootstrap(db,"C2C1 SELECT overlay only","BEGIN; SET LOCAL ROLE migo_owner; SET LOCAL search_path=pg_catalog,pg_temp;\n"+
              SQL.read_text(encoding="utf-8")+"\nCOMMIT;")
    # Единственное изменение старого manifest summary — witness schema ещё у двух checked NOLOGIN.
    previous[2][1]["namespace"]=False
    require(previous_readers(db,specs)==previous and exact(db,spec),"C2C1 derived guard or inherited roles drifted.")
    for drift in (
        f"GRANT SELECT (venue_id) ON migo_booking.allocation TO {ROLES[1]};",
        "CREATE POLICY c2c_extra ON migo_booking.allocation FOR SELECT TO PUBLIC USING(true);",
    ):
        require(not exact(db,spec,drift),"C2C1 accepted broad ACL or additional applicable RLS.")
    require(exact(db,spec),"C2C1 exact drift rollback failed.")
    print("C3B2C2C manifest: distinct scoped NOLOGIN policy/occupancy SELECT roles; no booking/venue IDs for occupancy and no old ACL/body/event change. Column overgrant/PUBLIC policy drift rejected.",flush=True)
    return previous


def live(db,dotnet,managed_expiry=False,managed_full_graph=False,managed_prewrite_row=False,
         managed_prewrite_resource=False,managed_prewrite_tenant=False,managed_prewrite_admission=False):
    if managed_prewrite_admission:
        mode="--prove-managed-prewrite-admission"
        markers=("C3B2D1C4 read fence: ","C3B2D1C4 rollback: ")
        error="C3B2D1C4 runtime: "
    elif managed_prewrite_tenant:
        mode="--prove-managed-prewrite-tenant"
        markers=("C3B2D1C3 read fence: ","C3B2D1C3 rollback: ")
        error="C3B2D1C3 runtime: "
    elif managed_prewrite_resource:
        mode="--prove-managed-prewrite-resource"
        markers=("C3B2D1C2 read fence: ","C3B2D1C2 rollback: ")
        error="C3B2D1C2 runtime: "
    elif managed_prewrite_row:
        mode="--prove-managed-prewrite-row"
        markers=("C3B2D1C1 read fence: ","C3B2D1C1 rollback: ")
        error="C3B2D1C1 runtime: "
    elif managed_full_graph:
        mode="--prove-managed-full-graph-rollback"
        markers=("C3B2D1B managed: ","C3B2D1B rollback: ")
        error="C3B2D1B runtime: "
    elif managed_expiry:
        mode="--prove-managed-late-edition-rollback"
        markers=("C3B2D1A managed: ","C3B2D1A rollback: ")
        error="C3B2D1A runtime: "
    else:
        mode="--prove-pending-release-availability"
        markers=("C3B2C2C release: ","C3B2C2C rollback: ")
        error="C3B2C2C runtime: "
    got=subprocess.run([dotnet,SCHEDULE_READ_PROBE,mode,db.socket],
                       cwd=ROOT,env=db.env,input=db.owner_password+"\n",capture_output=True,text=True,
                       timeout=25 if any((managed_expiry,managed_full_graph,managed_prewrite_row,
                                         managed_prewrite_resource,managed_prewrite_tenant,managed_prewrite_admission)) else 23)
    facts=[s for s in got.stdout.splitlines() if s.startswith(markers)]
    diagnostic=next((s for s in got.stderr.splitlines() if s.startswith(error) and len(s)<=260),
                    "no safe diagnostic")
    require(got.returncode==0 and len(facts)==2,f"{mode} exit {got.returncode}: {diagnostic}")
    print("\n".join(facts),flush=True)


def main():
    arg=argparse.ArgumentParser(description=__doc__)
    arg.add_argument("--pg-bin",type=Path,default=Path("/usr/lib/postgresql/18/bin"))
    arg.add_argument("--dotnet",default="dotnet")
    managed=arg.add_mutually_exclusive_group()
    managed.add_argument("--managed-expiry",action="store_true",help="D1-A: same disposable profile, caller cancellation after late D5.")
    managed.add_argument("--managed-full-graph",action="store_true",help="D1-B: same disposable profile, fixed fault after full pending graph.")
    managed.add_argument("--managed-prewrite-row",action="store_true",help="D1-C1: same disposable profile, read fence after actual row wait.")
    managed.add_argument("--managed-prewrite-resource",action="store_true",help="D1-C2: read fence distinguishes first and second resource waits.")
    managed.add_argument("--managed-prewrite-tenant",action="store_true",help="D1-C3: read fence before pair after exact tenant wait.")
    managed.add_argument("--managed-prewrite-admission",action="store_true",help="D1-C4: independent D2 and Hold denial before dispatch.")
    a=arg.parse_args()
    if (os.name!="posix" or os.uname().sysname!="Linux" or os.geteuid()==0 or
            not all(p.is_file() for p in (MIGRATOR,SCHEDULE_READ_PROBE))):
        arg.error("Нужны непривилегированный Linux, PostgreSQL 18 и Release мигратора/пробы.")

    def interrupted(_signal,_frame):
        raise KeyboardInterrupt

    signal.signal(signal.SIGTERM,interrupted)
    try:
        h,c1,c2a,c2b,spec=(json.loads(p.read_text(encoding="utf-8")) for p in (HISTORY,C1,C2A,C2B,MANIFEST))
        require(spec["version"]==1 and spec["standOnly"] is True and spec["postgresMajor"]==18
                and set(spec["roles"])==set(ROLES),"Unknown C2C1 read manifest.")
        with tempfile.TemporaryDirectory(prefix="migo-stand-") as place:
            folder=Path(place)
            db=Database(a.pg_bin.resolve(),folder,clean_env())
            db.initialize()
            with db.start():
                history_baseline(db,a.dotnet,h)
                require(history_exact(db,h),"C2C1 previous history fixture mismatch.")
                apply_d5(db,a.dotnet)
                require(d5_contract(db)==c2b["d5"],"C2C1 exact sealed D5 fixture mismatch.")
                unchanged_roles=old_rights(db)
                c1_probe(db,a.dotnet,seed=True)
                for apply,verify,profile in ((install_c1,exact_c1,c1),(install_a,exact_a,c2a),(install_b,exact_b,c2b)):
                    apply(db)
                    require(verify(db,profile),"C2C1 existing fixture manifest mismatch before overlay.")
                previous=install(db,(c1,c2a,c2b),spec)
                require(old_rights(db)==unchanged_roles,"C2C1 changed existing actor ACL.")
                live(db,a.dotnet,managed_expiry=a.managed_expiry,managed_full_graph=a.managed_full_graph,
                     managed_prewrite_row=a.managed_prewrite_row,managed_prewrite_resource=a.managed_prewrite_resource,
                     managed_prewrite_tenant=a.managed_prewrite_tenant,managed_prewrite_admission=a.managed_prewrite_admission)
                require(exact(db,spec) and previous_readers(db,(c1,c2a,c2b))==previous and old_rights(db)==unchanged_roles
                        and d5_contract(db)==c2b["d5"] and bootstrap(db,"C2C1 physical cleanup",f"""
                            SELECT NOT EXISTS(SELECT FROM {PIN}) AND NOT EXISTS(SELECT FROM {WITNESS})
                              AND NOT EXISTS(SELECT FROM migo_c3b2c1_guard.stamp)
                              AND (SELECT count(*)=1 FROM migo_hold_history.receipt)
                              AND NOT EXISTS(SELECT FROM pg_stat_activity WHERE backend_type='client backend' AND pid<>pg_backend_pid());
                        """)=="t","C2C1 inherited roles or disposable cleanup mismatch.")
        require(not folder.exists(),"C2C1 disposable PG18 cluster not removed.")
        label=("C3B2D1C4" if a.managed_prewrite_admission else "C3B2D1C3" if a.managed_prewrite_tenant
               else "C3B2D1C2" if a.managed_prewrite_resource
               else "C3B2D1C1" if a.managed_prewrite_row
               else "C3B2D1B" if a.managed_full_graph
               else "C3B2D1A" if a.managed_expiry else "C3B2C2C")
        print(f"{label} cleanup: no writer LOGIN, private rows/extra receipt/backend; disposed PG18 removed.",flush=True)
    except KeyboardInterrupt:
        raise SystemExit(130) from None
    except subprocess.TimeoutExpired:
        raise SystemExit("C2C1 bounded standalone probe timed out.") from None
    except (OSError,RuntimeError,ValueError,subprocess.SubprocessError) as error:
        raise SystemExit(str(error)) from None


if __name__=="__main__":
    main()
