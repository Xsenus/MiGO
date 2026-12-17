"""C3B2C2A: exact deferred original D1/D2/Hold on its own PG18 copy, no writer actor."""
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
from probe_historical_hold_receipt import MANIFEST as HISTORY_MANIFEST, exact as history_exact, prepare as history_baseline
from probe_joined_session import metadata
from probe_pending_hold_witness import (MANIFEST as C1_MANIFEST, capture as c1_capture, exact as c1_exact,
                                        install as install_c1, old_rights, probe as c1_probe)
from probe_resolver_acl import bootstrap, require, sql_result
from run_stand import Database, ROOT, clean_env

SCHEMA = "migo_c3b2c2a_late"
GUARD = "migo_c3b2c2a_authority"
WITNESS = "migo_c3b2c1_guard.witness"
SQL = ROOT/"infra/stand/d6c3b2c2a-authority-v1.sql"
MANIFEST = SQL.with_suffix(".json")


def capture(db,spec,drift=""):
    require(all(re.fullmatch(r"migo_[a-z0-9_]+\.[a-z0-9_]+",t) for t in spec["select"]),
            "C3B2C2A unknown relation in authority profile.")
    relations=",".join(f"'{t}'" for t in spec["select"])
    acl=json.loads(bootstrap(db,"C3B2C2A exact effective SELECT-only",f"""
        BEGIN; {drift}
        {metadata(quoted_roles((GUARD,)))}
        ROLLBACK;
    """))
    state=json.loads(bootstrap(db,"C3B2C2A authority body, ordered witness events and FORCE policies",f"""
        BEGIN; SET LOCAL search_path=pg_catalog,pg_temp; {drift}
        SELECT jsonb_build_object(
         'policies',(SELECT jsonb_agg(jsonb_build_array(n.nspname||'.'||c.relname,p.polname,p.polcmd,
             pg_get_expr(p.polqual,p.polrelid,true),pg_get_expr(p.polwithcheck,p.polrelid,true),
             p.polroles=ARRAY['{GUARD}'::regrole::oid],p.polpermissive,c.relrowsecurity AND c.relforcerowsecurity)
               ORDER BY n.nspname,c.relname,p.polname)
            FROM pg_policy p JOIN pg_class c ON c.oid=p.polrelid JOIN pg_namespace n ON n.oid=c.relnamespace
            WHERE n.nspname||'.'||c.relname IN ({relations})
              AND (0::oid=ANY(p.polroles) OR '{GUARD}'::regrole::oid=ANY(p.polroles))),
         'routines',(SELECT jsonb_object_agg(p.oid::regprocedure::text,jsonb_build_array(p.prosecdef,
             p.provolatile,p.prorettype::regtype::text,pg_get_userbyid(p.proowner),p.proconfig,
             encode(sha256(convert_to(p.prosrc,'UTF8')),'hex'),
             NOT EXISTS(SELECT FROM aclexplode(coalesce(p.proacl,acldefault('f',p.proowner))) a WHERE a.grantee=0)))
            FROM pg_proc p WHERE p.pronamespace='{SCHEMA}'::regnamespace),
         'triggers',(SELECT jsonb_agg(jsonb_build_array(t.tgname,t.tgtype,t.tgenabled,t.tgdeferrable,t.tginitdeferred,
              t.tgfoid::regprocedure::text,t.tgqual IS NULL AND t.tgnargs=0 AND t.tgattr::text='')
              ORDER BY t.tgname COLLATE "C")
            FROM pg_trigger t WHERE t.tgrelid='{WITNESS}'::regclass AND NOT t.tgisinternal),
         'namespace',EXISTS (SELECT FROM pg_namespace n WHERE n.nspname='{SCHEMA}' AND n.nspowner='migo_owner'::regrole
             AND NOT EXISTS(SELECT FROM aclexplode(coalesce(n.nspacl,acldefault('n',n.nspowner))) a WHERE a.grantee=0))
          AND NOT EXISTS(SELECT FROM pg_roles r WHERE NOT r.rolsuper AND r.rolname NOT IN ('migo_owner','{GUARD}')
             AND r.rolname !~ '^pg_' AND has_schema_privilege(r.oid,'{SCHEMA}','USAGE,CREATE'))
          AND NOT EXISTS(SELECT FROM pg_class WHERE relnamespace='{SCHEMA}'::regnamespace AND relkind IN ('r','p','v','m','f')),
         'c1Namespace',EXISTS(SELECT FROM pg_namespace n WHERE n.nspname='migo_c3b2c1_guard'
                AND n.nspowner='migo_owner'::regrole
                AND NOT EXISTS(SELECT FROM aclexplode(coalesce(n.nspacl,acldefault('n',n.nspowner))) a WHERE a.grantee=0))
          AND NOT EXISTS(SELECT FROM pg_roles r WHERE NOT r.rolsuper
             AND r.rolname NOT IN ('migo_owner','migo_c3b2c1_cleanup','{GUARD}') AND r.rolname !~ '^pg_'
             AND has_schema_privilege(r.oid,'migo_c3b2c1_guard','USAGE,CREATE')),
         'sessionsClosed',NOT EXISTS(SELECT FROM pg_authid WHERE left(rolname,5)='migo_'
             AND rolname NOT IN ('migo_bootstrap','migo_api','migo_owner')
             AND (rolcanlogin OR rolpassword IS NOT NULL OR has_database_privilege(oid,'migo_stand','CONNECT'))),
         'origin',current_setting('session_replication_role')='origin'
        );
        ROLLBACK;
    """))
    return acl,state


def exact(db,spec,drift=""):
    acl,state=capture(db,spec,drift)
    expected={(GUARD,"USAGE",n,"") for n in spec["usage"]}
    expected.update((GUARD,"EXECUTE",f,"") for f in spec["execute"])
    expected.update((GUARD,"SELECT",t,c) for t,fields in spec["select"].items() for c in fields.split())
    return (set(map(tuple,acl["rights"]))==expected and acl["actors"]=={GUARD:True} and not acl["memberships"]
            and acl["owners"] and acl["databaseOwner"]=="migo_owner"
            and state=={"routines":spec["routines"],"policies":spec["policies"],"triggers":spec["triggers"],
                        "namespace":True,"c1Namespace":True,"sessionsClosed":True,"origin":True})


def inherited_c1(db,spec,previous):
    acl,data=c1_capture(db,spec)
    base_acl,base_data=previous
    acl["rights"]=sorted(acl["rights"])
    # C1 standalone exact says no other USAGE on witness schema. The sole derived exception is separately
    # checked by C2A exact(c1Namespace), not by changing C1 effective ACL, old policies or old routines.
    return acl==base_acl and data=={**base_data,"private":False}


def install(db):
    cluster_marker(db)
    bootstrap(db,"C3B2C2A one private NOLOGIN authority",f"""
        CREATE ROLE {GUARD} NOLOGIN NOINHERIT NOSUPERUSER NOBYPASSRLS NOCREATEROLE NOCREATEDB NOREPLICATION;
    """,database="postgres")
    overlay=SQL.read_text(encoding="utf-8")
    begin="BEGIN; SET LOCAL ROLE migo_owner; SET LOCAL search_path=pg_catalog,pg_temp;\n"
    drift=db.psql("migo_bootstrap","migo_stand",sql=begin+
        f"ALTER TABLE {WITNESS} DISABLE TRIGGER c3b2c1_witness_commit;\n"+overlay+"\nCOMMIT;",timeout=12)
    sql_result(drift,"C3B2C2A exact C1 event prerequisite",expected_failure="23514")
    require("C3B2C2A requires exact isolated C1 witness trigger" in drift.stderr
            and bootstrap(db,"C3B2C2A no partial-derived overlay",f"""
                SELECT to_regnamespace('{SCHEMA}') IS NULL AND EXISTS (SELECT FROM pg_trigger
                    WHERE tgrelid='{WITNESS}'::regclass AND tgname='c3b2c1_witness_commit' AND tgenabled='O');
            """)=="t","C3B2C2A unpinned C1 event was allowed.")
    bootstrap(db,"C3B2C2A disposable overlay only",begin+overlay+
              f"\nRESET ROLE; ALTER FUNCTION {SCHEMA}.precommit_authority() OWNER TO {GUARD}; COMMIT;")


def live(db,dotnet):
    try:
        got=subprocess.run([dotnet,SCHEDULE_READ_PROBE,"--prove-pending-hold-authority",db.socket],
                           cwd=ROOT,env=db.env,input=db.owner_password+"\n",capture_output=True,text=True,timeout=25)
    except subprocess.TimeoutExpired as error:
        raw=error.stderr or b""
        if isinstance(raw,bytes):
            raw=raw.decode("utf-8",errors="replace")
        stages={"setup","missing-scope","complete-control","substitution","venue-hold","c1-regression","late-d1"}
        actual=[s.removeprefix("C3B2C2A stage: ") for s in raw.splitlines() if s.startswith("C3B2C2A stage: ")]
        safe=next((x for x in reversed(actual) if x in stages),"unseen")
        raise RuntimeError(f"C3B2C2A child timed out at {safe}.") from None
    facts=[s for s in got.stdout.splitlines() if s.startswith("C3B2C2A authority: ")]
    diagnostic=next((s for s in got.stderr.splitlines() if s.startswith("C3B2C2A runtime: ") and len(s)<=260),
                    "no safe diagnostic")
    require(got.returncode==0 and len(facts)==5,f"C3B2C2A authority exit {got.returncode}: {diagnostic}")
    print("\n".join(facts),flush=True)


def main():
    arg=argparse.ArgumentParser(description=__doc__)
    arg.add_argument("--pg-bin",type=Path,default=Path("/usr/lib/postgresql/18/bin"))
    arg.add_argument("--dotnet",default="dotnet")
    a=arg.parse_args()
    if (os.name!="posix" or os.uname().sysname!="Linux" or os.geteuid()==0 or
            not all(p.is_file() for p in (MIGRATOR,SCHEDULE_READ_PROBE))):
        arg.error("Нужны непривилегированный Linux, PostgreSQL 18 и Release мигратора/пробы.")

    def interrupted(_signal,_frame):
        raise KeyboardInterrupt

    signal.signal(signal.SIGTERM,interrupted)
    try:
        spec=json.loads(MANIFEST.read_text(encoding="utf-8"))
        c1=json.loads(C1_MANIFEST.read_text(encoding="utf-8"))
        history=json.loads(HISTORY_MANIFEST.read_text(encoding="utf-8"))
        require(spec["version"]==1 and spec["standOnly"] is True and spec["postgresMajor"]==18 and spec["role"]==GUARD,
                "Unknown authority manifest.")
        with tempfile.TemporaryDirectory(prefix="migo-stand-") as place:
            folder=Path(place)
            db=Database(a.pg_bin.resolve(),folder,clean_env())
            db.initialize()
            with db.start():
                history_baseline(db,a.dotnet,history)
                require(history_exact(db,history),"C3B2C2A prior separate history fixture mismatch.")
                before=old_rights(db)
                c1_probe(db,a.dotnet,seed=True)
                install_c1(db)
                require(c1_exact(db,c1),"C3B2C2A prior C1 manifest mismatch.")
                base=c1_capture(db,c1)
                base[0]["rights"]=sorted(base[0]["rights"])
                install(db)
                require(exact(db,spec) and inherited_c1(db,c1,base) and old_rights(db)==before,
                        "C3B2C2A authority, event order or unchanged C1 effective scope not verified.")
                for drift in (
                    f"GRANT DELETE ON {WITNESS} TO {GUARD};",
                    "CREATE POLICY c2a_extra ON migo_session_store.verified_session FOR SELECT TO PUBLIC USING(true);",
                    f"ALTER TRIGGER c3b2c0a_authority ON {WITNESS} RENAME TO c3b2c9a_authority;",
                ):
                    require(not exact(db,spec,drift),"C3B2C2A accepted unauthorized ACL, RLS or event-order drift.")
                require(exact(db,spec) and inherited_c1(db,c1,base),"C3B2C2A drift rollback failed.")
                print("C3B2C2A manifest: separate NOLOGIN SELECT-only exact pinned scope, two ordered native witness events, C1 cleanup body/effective rights unchanged; ACL/PUBLIC policy/order and C1 prerequisite drift rejected.",flush=True)
                live(db,a.dotnet)
                require(exact(db,spec) and inherited_c1(db,c1,base) and old_rights(db)==before
                        and bootstrap(db,"C3B2C2A private rows/backend closed",f"""
                            SELECT NOT EXISTS(SELECT FROM {WITNESS})
                             AND NOT EXISTS(SELECT FROM migo_c3b2c1_guard.stamp)
                             AND (SELECT count(*)=1 FROM migo_hold_history.receipt)
                             AND NOT EXISTS(SELECT FROM pg_stat_activity WHERE backend_type='client backend' AND pid<>pg_backend_pid());
                        """)=="t","C3B2C2A scope or fixture cleanup changed.")
        require(not folder.exists(),"C3B2C2A disposable PG18 cluster not removed.")
        print("C3B2C2A cleanup: no added LOGIN/witness/stamps/result/backend, original fixture history retained until cluster removal.",flush=True)
    except KeyboardInterrupt:
        raise SystemExit(130) from None
    except (OSError,RuntimeError,ValueError,subprocess.SubprocessError) as error:
        raise SystemExit(str(error)) from None


if __name__=="__main__":
    main()
