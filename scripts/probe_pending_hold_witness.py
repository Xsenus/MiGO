"""C3B2C1 one separate bootstrap-only PG18, witness + deferred rollback, no writer LOGIN."""
import argparse
import json
import os
from pathlib import Path
import re
import signal
import subprocess
import tempfile

from check_catalog import MIGRATOR, SCHEDULE_READ_PROBE
from persistent_move_restore_proof import cluster_marker, quoted_roles
from probe_booking_holder import ACTORS as HOLDERS
from probe_historical_hold_receipt import (MANIFEST as HISTORY_MANIFEST, ROLES as HISTORY_ROLES,
                                           exact as history_exact, prepare as history_baseline)
from probe_joined_session import ACTORS as D2, metadata
from probe_resolver_acl import RESOLVER, bootstrap, require, sql_result
from run_stand import Database, ROOT, clean_env

SCHEMA = "migo_c3b2c1_guard"
GUARD = "migo_c3b2c1_cleanup"
SQL = ROOT/"infra/stand/d6c3b2c1-witness-v1.sql"
MANIFEST = SQL.with_suffix(".json")


def probe(db, dotnet, *, seed):
    mode="--seed-pending-hold-witness" if seed else "--prove-pending-hold-witness"
    try:
        result=subprocess.run([dotnet,SCHEDULE_READ_PROBE,mode,db.socket],cwd=ROOT,env=db.env,
            input=db.owner_password+"\n",text=True,capture_output=True,timeout=23)
    except subprocess.TimeoutExpired as error:
        raw=error.stderr or b""
        if isinstance(raw,bytes):
            raw=raw.decode("utf-8",errors="replace")
        allowed={"seed","baseline","unarmed","wrong-duplicate","incomplete","complete-rollback","candidate-late"}
        names=[s.removeprefix("C3B2C1 stage: ") for s in raw.splitlines() if s.startswith("C3B2C1 stage: ")]
        last=next((s for s in reversed(names) if s in allowed),"unseen")
        raise RuntimeError(f"C3B2C1 fixture timed out at {last}.") from None
    facts=[s for s in result.stdout.splitlines() if s.startswith("C3B2C1 witness: ")]
    safe=next((s for s in result.stderr.splitlines() if s.startswith("C3B2C1 runtime: ") and len(s)<=240),
              "no safe stage diagnostic")
    require(result.returncode==0 and len(facts)==(1 if seed else 4),f"C3B2C1 {mode}: exit {result.returncode}: {safe}")
    print("\n".join(facts),flush=True)


def old_rights(db):
    # В derived overlay guard получает новый USAGE, но ни один прежний actor не меняет effective ACL/LOGIN.
    roles=(*HISTORY_ROLES,*HOLDERS,*D2,RESOLVER,"migo_api")
    result=json.loads(bootstrap(db,"C3B2C1 previous actors",metadata(quoted_roles(roles))))
    result["rights"]=sorted(result["rights"])
    return result


def capture(db,spec,drift=""):
    require(all(re.fullmatch(r"migo_[a-z0-9_]+\.[a-z0-9_]+",t) for t in spec["select"]),
            "C3B2C1 unknown relations.")
    names=",".join(f"'{t}'" for t in spec["select"])
    acl=json.loads(bootstrap(db,"C3B2C1 cleanup effective ACL",f"""
        BEGIN; {drift} {metadata(quoted_roles((GUARD,)))} ROLLBACK;
    """))
    data=json.loads(bootstrap(db,"C3B2C1 roles, body, native relation gates and FORCE RLS",f"""
      BEGIN; SET LOCAL search_path=pg_catalog,pg_temp; {drift}
      SELECT jsonb_build_object(
        'policies',(SELECT jsonb_agg(jsonb_build_array(n.nspname||'.'||c.relname,p.polname,p.polcmd,
            pg_get_expr(p.polqual,p.polrelid,true),pg_get_expr(p.polwithcheck,p.polrelid,true),
            p.polroles=ARRAY['{GUARD}'::regrole::oid],p.polpermissive,c.relrowsecurity AND c.relforcerowsecurity)
            ORDER BY n.nspname,c.relname,p.polname)
          FROM pg_policy p JOIN pg_class c ON c.oid=p.polrelid JOIN pg_namespace n ON n.oid=c.relnamespace
          WHERE n.nspname||'.'||c.relname IN ({names}) AND (0::oid=ANY(p.polroles) OR '{GUARD}'::regrole::oid=ANY(p.polroles)
                 OR (n.nspname='{SCHEMA}' AND 'migo_owner'::regrole::oid=ANY(p.polroles)))),
        'routines',(SELECT jsonb_object_agg(n.nspname||'.'||p.proname||'('||replace(oidvectortypes(p.proargtypes),' ','')||')',
            jsonb_build_array(p.prosecdef,p.prorettype::regtype::text,p.provolatile,encode(sha256(convert_to(p.prosrc,'UTF8')),'hex'),
               pg_get_userbyid(p.proowner),p.proconfig,NOT EXISTS(SELECT FROM aclexplode(coalesce(p.proacl,acldefault('f',p.proowner)))
                    WHERE grantee=0)))
          FROM pg_proc p JOIN pg_namespace n ON n.oid=p.pronamespace WHERE n.nspname='{SCHEMA}'),
        'triggers',(SELECT jsonb_agg(jsonb_build_array(n.nspname||'.'||c.relname,t.tgname,t.tgtype,t.tgenabled,
                     t.tgisinternal,t.tgdeferrable,t.tginitdeferred,t.tgfoid::regprocedure::text,
                     t.tgqual IS NULL AND t.tgnargs=0 AND t.tgattr::text='')
                   ORDER BY n.nspname,c.relname,t.tgname)
          FROM pg_trigger t JOIN pg_class c ON c.oid=t.tgrelid JOIN pg_namespace n ON n.oid=c.relnamespace
          WHERE left(t.tgname,7)='c3b2c1_' AND n.nspname||'.'||c.relname IN ({names})),
        'private',EXISTS (SELECT FROM pg_namespace n WHERE n.nspname='{SCHEMA}' AND n.nspowner='migo_owner'::regrole
              AND NOT EXISTS(SELECT FROM aclexplode(coalesce(n.nspacl,acldefault('n',n.nspowner))) WHERE grantee=0))
          AND (SELECT count(*)=2 AND bool_and(c.relowner='migo_owner'::regrole AND c.relrowsecurity AND c.relforcerowsecurity
              AND NOT EXISTS(SELECT FROM aclexplode(coalesce(c.relacl,acldefault('r',c.relowner))) WHERE grantee=0))
            FROM pg_class c WHERE c.relnamespace='{SCHEMA}'::regnamespace AND c.relkind='r')
          AND NOT EXISTS(SELECT FROM pg_roles r WHERE NOT r.rolsuper AND r.rolname NOT IN ('migo_owner','{GUARD}')
               AND r.rolname !~ '^pg_' AND has_schema_privilege(r.oid,'{SCHEMA}','USAGE,CREATE')),
        'login',EXISTS(SELECT FROM pg_authid WHERE rolname='migo_owner' AND NOT (rolcanlogin OR rolsuper OR rolbypassrls)
             AND rolpassword IS NULL)
          AND NOT EXISTS (SELECT FROM pg_authid WHERE left(rolname,5)='migo_' AND rolname NOT IN ('migo_bootstrap','migo_api','migo_owner')
              AND (rolcanlogin OR rolpassword IS NOT NULL OR has_database_privilege(oid,'migo_stand','CONNECT'))),
        'native',current_setting('session_replication_role')='origin' AND count(*)=2
          AND bool_and(e.convalidated AND e.conenforced AND NOT e.condeferrable) AND bool_or(e.contype='f') AND bool_or(e.contype='p')
      )
      FROM pg_constraint e WHERE e.conrelid='{SCHEMA}.stamp'::regclass AND e.contype IN ('f','p');
      ROLLBACK;
    """))
    return acl,data


def exact(db,spec,drift=""):
    acl,data=capture(db,spec,drift)
    expected={(GUARD,"USAGE",n,"") for n in spec["usage"]}
    expected.update((GUARD,"SELECT",t,c) for t,cols in spec["select"].items() for c in cols.split())
    expected.update((GUARD,"TABLE DELETE",t,"") for t in spec["delete"])
    expected.update((GUARD,"EXECUTE",f,"") for f in spec["execute"])
    return (set(map(tuple,acl.pop("rights")))==expected and acl["actors"]=={GUARD:True} and acl["owners"]
            and not acl["memberships"] and acl["databaseOwner"]=="migo_owner" and data=={
                "policies":spec["policies"],"routines":spec["routines"],"triggers":spec["triggers"],
                "private":True,"login":True,"native":True})


def install(db):
    cluster_marker(db)
    require(bootstrap(db,"C3B2C1 before overlay: old held A/B and distinct prior history, no candidate receipt",f"""
          SELECT (SELECT count(*)=3 AND count(DISTINCT tenant_id)=2 AND bool_and(state='held') FROM migo_booking.booking)
             AND (SELECT count(*)=6 AND bool_and(state='held') FROM migo_booking.allocation)
             AND (SELECT count(*)=1 FROM migo_hold_history.receipt) AND to_regnamespace('{SCHEMA}') IS NULL;
        """)=="t","C3B2C1 invalid pre-overlay baseline.")
    bootstrap(db,"C3B2C1 only private NOLOGIN cleanup",f"""
        CREATE ROLE {GUARD} NOLOGIN NOINHERIT NOSUPERUSER NOBYPASSRLS NOCREATEROLE NOCREATEDB NOREPLICATION;
    """,database="postgres")
    overlay=SQL.read_text(encoding="utf-8")
    begin="BEGIN; SET LOCAL ROLE migo_owner; SET LOCAL search_path=pg_catalog,pg_temp;\n"
    missing="ALTER TABLE migo_booking.allocation DROP CONSTRAINT allocation_kind_check;\n"
    duplicate="""ALTER TABLE migo_booking.snapshot_requirement ADD CONSTRAINT c3b2c1_duplicate_kind
              CHECK (kind IN ('court','coach'));\n"""
    # Второй drift сохраняет сырое число совпадений = 6. Только unique set exact shape обнаруживает замену.
    for broken in (missing,missing+duplicate):
        drift=db.psql("migo_bootstrap","migo_stand",sql=begin+broken+overlay+"\nCOMMIT;",timeout=12)
        sql_result(drift,"C3B2C1 closed child contract drift before DDL",expected_failure="23514")
        require("C3B2C1 requires exact closed native child edges" in drift.stderr
                and bootstrap(db,"C3B2C1 rejected child drift is fully rolled back",f"""
                    SELECT to_regnamespace('{SCHEMA}') IS NULL AND
                       (SELECT count(*)=2 AND bool_and(convalidated AND conenforced) FROM pg_constraint WHERE
                          (conrelid,conname) IN (('migo_booking.allocation'::regclass,'allocation_kind_check'),
                           ('migo_booking.snapshot_requirement'::regclass,'snapshot_requirement_kind_check')))
                       AND NOT EXISTS(SELECT FROM pg_constraint WHERE conname='c3b2c1_duplicate_kind');
                """)=="t","Native child prerequisite missing/replaced shape not rejected before overlay.")
    bootstrap(db,"C3B2C1 disposable overlay only",begin+overlay+
              f"\nRESET ROLE; ALTER FUNCTION {SCHEMA}.commit_guard() OWNER TO {GUARD}; COMMIT;")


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
        spec=json.loads(MANIFEST.read_text(encoding="utf-8"))
        previous=json.loads(HISTORY_MANIFEST.read_text(encoding="utf-8"))
        require(spec["version"]==1 and spec["postgresMajor"]==18 and spec["standOnly"] is True and spec["cleanupRole"]==GUARD,
                "C3B2C1 unknown contract.")
        with tempfile.TemporaryDirectory(prefix="migo-stand-") as place:
            folder=Path(place)
            db=Database(a.pg_bin.resolve(),folder,clean_env())
            db.initialize()
            with db.start():
                history_baseline(db,a.dotnet,previous)
                require(history_exact(db,previous),"C3B2C1 standalone #70 baseline contract changed.")
                old=old_rights(db)
                probe(db,a.dotnet,seed=True)
                install(db)
                require(exact(db,spec),"C3B2C1 effective cleanup privileges/policy/native trigger mismatch.")
                for drift in (
                    f"GRANT INSERT ON {SCHEMA}.stamp TO {GUARD};",
                    f"GRANT UPDATE(state) ON migo_booking.booking TO {GUARD};",
                    "CREATE POLICY c1_added_public ON migo_booking.booking FOR SELECT TO PUBLIC USING (true);",
                    f"ALTER TABLE {SCHEMA}.witness DISABLE TRIGGER c3b2c1_witness_commit;",
                ):
                    require(not exact(db,spec,drift),"C3B2C1 accepted synthetic ACL/RLS/constraint-trigger drift.")
                require(exact(db,spec) and old_rights(db)==old,"C3B2C1 drift rollback or existing profile changed.")
                print("C3B2C1 manifest: only scoped NOLOGIN SELECT/private DELETE, prior effective grants unchanged; no writer LOGIN. ACL/PUBLIC policy/deferred trigger/native missing/duplicate-masked child prerequisite drift rejected.",flush=True)
                probe(db,a.dotnet,seed=False)
                require(exact(db,spec) and old_rights(db)==old,"C3B2C1 runtime changed effective access.")
                require(bootstrap(db,"C3B2C1 no private rows/new historical outcome or extra fixture backend",f"""
                    SELECT NOT EXISTS(SELECT FROM {SCHEMA}.witness) AND NOT EXISTS(SELECT FROM {SCHEMA}.stamp)
                       AND (SELECT count(*)=1 FROM migo_hold_history.receipt)
                       AND NOT EXISTS(SELECT FROM pg_stat_activity WHERE backend_type='client backend' AND pid<>pg_backend_pid())
                """)=="t","C3B2C1 temporary rows/backend not clean.")
        require(not folder.exists(),"C3B2C1 disposable cluster not removed.")
        print("C3B2C1 cleanup: no witness/stamp/new receipt, prior history unchanged, no extra backend or writer LOGIN, disposable cluster removed.",flush=True)
    except KeyboardInterrupt:
        raise SystemExit(130) from None
    except (OSError,RuntimeError,ValueError,subprocess.SubprocessError) as error:
        raise SystemExit(str(error)) from None


if __name__=="__main__":
    main()
