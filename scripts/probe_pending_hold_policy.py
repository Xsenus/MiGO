"""C3B2C2B: native deferred exact D5 edition lease, separate disposable PG18 only."""
import argparse
import json
import os
from pathlib import Path
import signal
import subprocess
import tempfile

from check_catalog import MIGRATOR, SCHEDULE_READ_PROBE
from persistent_move_restore_proof import cluster_marker, quoted_roles
from probe_effective_availability import HISTORY as D5_HISTORY, VERSION as D5_VERSION, migrate as apply_d5
from probe_historical_hold_receipt import MANIFEST as HISTORY_MANIFEST, exact as history_exact, prepare as history_baseline
from probe_joined_session import metadata
from probe_pending_hold_authority import (MANIFEST as C2A_MANIFEST, capture as c2a_capture, exact as c2a_exact,
                                          install as install_c2a)
from probe_pending_hold_witness import (MANIFEST as C1_MANIFEST, capture as c1_capture, exact as c1_exact,
                                        install as install_c1, old_rights, probe as c1_probe)
from probe_resolver_acl import bootstrap, require, sql_result
from run_stand import Database, ROOT, clean_env

SCHEMA = "migo_c3b2c2b_late"
GUARD = "migo_c3b2c2b_policy"
PIN = f"{SCHEMA}.policy_pin"
WITNESS = "migo_c3b2c1_guard.witness"
SQL = ROOT/"infra/stand/d6c3b2c2b-policy-v1.sql"
MANIFEST = SQL.with_suffix(".json")


def d5_contract(db):
    return json.loads(bootstrap(db,"точный D5 baseline без bridge и LOGIN",f"""
       SET search_path=pg_catalog,pg_temp;
       SELECT jsonb_build_object(
           'version',(SELECT array_agg("MigrationId" ORDER BY "MigrationId") FROM {D5_HISTORY}),
           'closed',to_regnamespace('migo_d5_bridge') IS NULL AND NOT EXISTS(
              SELECT FROM pg_roles WHERE rolname IN ('migo_d5_reader_guard','migo_d4_writer')),
           'relations',(SELECT jsonb_agg(jsonb_build_array(c.relname,c.relrowsecurity AND c.relforcerowsecurity,
              c.relowner='migo_owner'::regrole,
              NOT EXISTS(SELECT FROM aclexplode(coalesce(c.relacl,acldefault('r',c.relowner))) a WHERE a.grantee=0))
              ORDER BY c.relname) FROM pg_class c WHERE c.relnamespace='migo_d5_availability'::regnamespace AND c.relkind='r'),
           'sealed',(SELECT jsonb_agg(jsonb_build_array(t.tgrelid::regclass::text,t.tgname,t.tgtype,t.tgenabled,
              t.tgfoid::regprocedure::text,t.tgqual IS NULL AND t.tgnargs=0 AND t.tgattr::text=''
              AND NOT (t.tgdeferrable OR t.tginitdeferred)) ORDER BY t.tgrelid::regclass::text,t.tgname)
              FROM pg_trigger t JOIN pg_class c ON c.oid=t.tgrelid
              WHERE c.relnamespace='migo_d5_availability'::regnamespace AND NOT t.tgisinternal),
           'routine',(SELECT jsonb_build_array(p.prosecdef,p.proconfig,pg_get_userbyid(p.proowner),
                encode(sha256(convert_to(p.prosrc,'UTF8')),'hex'),
                NOT EXISTS(SELECT FROM aclexplode(coalesce(p.proacl,acldefault('f',p.proowner))) a WHERE a.grantee=0))
               FROM pg_proc p WHERE p.oid='migo_d5_availability.protect_published()'::regprocedure)
       );
    """))


def capture(db,spec,drift=""):
    relations=",".join(f"'{t}'" for t in spec["select"])
    acl=json.loads(bootstrap(db,"C3B2C2B isolated effective ACL",f"""
        BEGIN; {drift} {metadata(quoted_roles((GUARD,)))} ROLLBACK;
    """))
    shape=json.loads(bootstrap(db,"C3B2C2B exact ordered scope, sealed prerequisites and physical cascade",f"""
        BEGIN; SET LOCAL search_path=pg_catalog,pg_temp; {drift}
        SELECT jsonb_build_object(
          'policy',(SELECT jsonb_agg(jsonb_build_array(p.polrelid::regclass::text,p.polname,p.polcmd,
             pg_get_expr(p.polqual,p.polrelid,true),pg_get_expr(p.polwithcheck,p.polrelid,true),
             (SELECT array_agg(CASE r WHEN 0::oid THEN 'PUBLIC' ELSE pg_get_userbyid(r)::text END ORDER BY r::regrole::text)
              FROM unnest(p.polroles) r),p.polpermissive,c.relrowsecurity AND c.relforcerowsecurity)
             ORDER BY p.polrelid::regclass::text,p.polname)
             FROM pg_policy p JOIN pg_class c ON c.oid=p.polrelid
             WHERE p.polrelid::regclass::text IN ({relations}) AND
              (0::oid=ANY(p.polroles) OR '{GUARD}'::regrole::oid=ANY(p.polroles) OR p.polrelid='{PIN}'::regclass)),
          'routine',(SELECT jsonb_agg(jsonb_build_array(p.oid::regprocedure::text,pg_get_userbyid(p.proowner),p.prosecdef,
             p.prorettype::regtype::text,p.provolatile,p.proconfig,encode(sha256(convert_to(p.prosrc,'UTF8')),'hex'),
             NOT EXISTS(SELECT FROM aclexplode(coalesce(p.proacl,acldefault('f',p.proowner))) a WHERE a.grantee=0))
             ORDER BY p.oid::regprocedure::text) FROM pg_proc p WHERE p.pronamespace='{SCHEMA}'::regnamespace),
          'events',(SELECT jsonb_agg(jsonb_build_array(t.tgname,t.tgtype,t.tgenabled,t.tgdeferrable,t.tginitdeferred,
              t.tgfoid::regprocedure::text,t.tgqual IS NULL AND t.tgnargs=0 AND t.tgattr::text='')
              ORDER BY t.tgname COLLATE "C")
             FROM pg_trigger t WHERE t.tgrelid='{WITNESS}'::regclass AND NOT t.tgisinternal),
          'constraints',(SELECT jsonb_agg(jsonb_build_array(c.conname,pg_get_constraintdef(c.oid,true),c.conenforced,c.convalidated,
                              c.condeferrable,c.condeferred) ORDER BY c.conname)
             FROM pg_constraint c WHERE c.conrelid='{PIN}'::regclass AND c.contype<>'n'),
          'ri',(SELECT jsonb_agg(jsonb_build_array(t.tgrelid::regclass::text,t.tgtype,p.proname,t.tgenabled,
                       t.tgisinternal AND NOT t.tgdeferrable AND NOT t.tginitdeferred AND p.pronamespace='pg_catalog'::regnamespace)
                       ORDER BY t.tgrelid::regclass::text,t.tgtype,p.proname)
             FROM pg_trigger t JOIN pg_proc p ON p.oid=t.tgfoid JOIN pg_constraint c ON c.oid=t.tgconstraint
             WHERE c.conrelid='{PIN}'::regclass AND c.conname='c3b2c2b_native_parent'),
          'columns',(SELECT jsonb_agg(jsonb_build_array(a.attname,a.atttypid::regtype::text,a.attnotnull,a.atthasdef)
                      ORDER BY a.attnum) FROM pg_attribute a
             WHERE a.attrelid='{PIN}'::regclass AND a.attnum>0 AND NOT a.attisdropped),
          'namespace',EXISTS(SELECT FROM pg_namespace n WHERE n.nspname='{SCHEMA}' AND n.nspowner='migo_owner'::regrole
                    AND NOT EXISTS(SELECT FROM aclexplode(coalesce(n.nspacl,acldefault('n',n.nspowner))) a WHERE a.grantee=0))
             AND NOT EXISTS(SELECT FROM pg_roles r WHERE NOT r.rolsuper AND r.rolname NOT IN ('migo_owner','{GUARD}')
                    AND r.rolname !~ '^pg_' AND has_schema_privilege(r.oid,'{SCHEMA}','USAGE,CREATE'))
             AND (SELECT count(*)=1 AND bool_and(c.oid='{PIN}'::regclass AND c.relowner='migo_owner'::regrole
                    AND c.relrowsecurity AND c.relforcerowsecurity
                    AND NOT EXISTS(SELECT FROM aclexplode(coalesce(c.relacl,acldefault('r',c.relowner))) a WHERE a.grantee=0))
                    FROM pg_class c WHERE c.relnamespace='{SCHEMA}'::regnamespace AND c.relkind IN ('r','p','v','m','f'))
             AND NOT EXISTS(SELECT FROM pg_roles r WHERE NOT r.rolsuper AND r.rolname !~ '^pg_'
                    AND r.rolname NOT IN ('migo_owner','migo_c3b2c1_cleanup','migo_c3b2c2a_authority','{GUARD}')
                    AND has_schema_privilege(r.oid,'migo_c3b2c1_guard','USAGE,CREATE')),
          'noNewLogin',NOT EXISTS(SELECT FROM pg_authid WHERE left(rolname,5)='migo_'
                    AND rolname NOT IN ('migo_bootstrap','migo_api','migo_owner')
                    AND (rolcanlogin OR rolpassword IS NOT NULL OR has_database_privilege(oid,'migo_stand','CONNECT'))),
          'origin',current_setting('session_replication_role')='origin'
        );
        ROLLBACK;
    """))
    return acl,shape


def exact(db,spec,drift=""):
    acl,shape=capture(db,spec,drift)
    expected={(GUARD,"USAGE",n,"") for n in spec["usage"]}
    expected.update((GUARD,"EXECUTE",f,"") for f in spec["execute"])
    expected.update((GUARD,"SELECT",t,c) for t,fields in spec["select"].items() for c in fields.split())
    return (set(map(tuple,acl["rights"]))==expected and acl["actors"]=={GUARD:True} and acl["owners"]
            and not acl["memberships"] and acl["databaseOwner"]=="migo_owner" and shape==spec["shape"])


def install(db):
    cluster_marker(db)
    bootstrap(db,"C3B2C2B dedicated NOLOGIN policy observer",f"""
        CREATE ROLE {GUARD} NOLOGIN NOINHERIT NOSUPERUSER NOBYPASSRLS NOCREATEROLE NOCREATEDB NOREPLICATION;
    """,database="postgres")
    overlay=SQL.read_text(encoding="utf-8")
    begin="BEGIN; SET LOCAL ROLE migo_owner; SET LOCAL search_path=pg_catalog,pg_temp;\n"
    drift=db.psql("migo_bootstrap","migo_stand",sql=begin+
        "ALTER TABLE migo_d5_availability.publication DISABLE TRIGGER d5_immutable;\n"+overlay+"\nCOMMIT;",timeout=12)
    sql_result(drift,"C3B2C2B exact D5 sealing prerequisite",expected_failure="23514")
    require("C3B2C2B requires exact isolated D5 and original witness events" in drift.stderr
            and bootstrap(db,"C3B2C2B rejected prerequisite before overlay",f"""
                SELECT to_regnamespace('{SCHEMA}') IS NULL AND EXISTS (SELECT FROM pg_trigger
                    WHERE tgrelid='migo_d5_availability.publication'::regclass AND tgname='d5_immutable' AND tgenabled='O');
            """)=="t","C3B2C2B accepted unsealed D5 baseline.")
    bootstrap(db,"C3B2C2B isolated private overlay",begin+overlay+
              f"\nRESET ROLE; ALTER FUNCTION {SCHEMA}.precommit_policy() OWNER TO {GUARD}; COMMIT;")


def inherited(db,spec1,spec2,before,new):
    a1,s1=c1_capture(db,spec1)
    a2,s2=c2a_capture(db,spec2)
    b1,d1,b2,d2=before
    a1["rights"]=sorted(a1["rights"])
    a2["rights"]=sorted(a2["rights"])
    # D5 observer sees witness namespace only; previous rights, functions, policies and both original events unchanged.
    return (a1==b1 and s1=={**d1,"private":False} and a2==b2
            and s2=={**d2,"c1Namespace":False,"triggers":new["shape"]["events"]})


def live(db,dotnet):
    try:
        got=subprocess.run([dotnet,SCHEDULE_READ_PROBE,"--prove-pending-hold-policy",db.socket],
                           cwd=ROOT,env=db.env,input=db.owner_password+"\n",capture_output=True,text=True,timeout=25)
    except subprocess.TimeoutExpired as error:
        raw=error.stderr or b""
        if isinstance(raw,bytes):
            raw=raw.decode("utf-8",errors="replace")
        stages={"setup","complete-control","missing-mismatch","future-latest","late-expiry"}
        actual=[s.removeprefix("C3B2C2B stage: ") for s in raw.splitlines() if s.startswith("C3B2C2B stage: ")]
        safe=next((x for x in reversed(actual) if x in stages),"unseen")
        raise RuntimeError(f"C3B2C2B child timed out at {safe}.") from None
    facts=[s for s in got.stdout.splitlines() if s.startswith("C3B2C2B policy: ")]
    diagnostic=next((s for s in got.stderr.splitlines() if s.startswith("C3B2C2B runtime: ") and len(s)<=260),
                    "no safe diagnostic")
    require(got.returncode==0 and len(facts)==4,f"C3B2C2B policy exit {got.returncode}: {diagnostic}")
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
        c2a=json.loads(C2A_MANIFEST.read_text(encoding="utf-8"))
        history=json.loads(HISTORY_MANIFEST.read_text(encoding="utf-8"))
        require(spec["version"]==1 and spec["standOnly"] is True and spec["postgresMajor"]==18
                and spec["role"]==GUARD and spec["d5"]["version"]==[D5_VERSION],"Unknown D5 policy manifest.")
        with tempfile.TemporaryDirectory(prefix="migo-stand-") as place:
            folder=Path(place)
            db=Database(a.pg_bin.resolve(),folder,clean_env())
            db.initialize()
            with db.start():
                history_baseline(db,a.dotnet,history)
                require(history_exact(db,history),"C3B2C2B previous history fixture mismatch.")
                apply_d5(db,a.dotnet)
                require(d5_contract(db)==spec["d5"],"C3B2C2B versioned sealed D5 baseline mismatch.")
                previous=old_rights(db)
                c1_probe(db,a.dotnet,seed=True)
                install_c1(db)
                require(c1_exact(db,c1),"C3B2C2B previous C1 manifest mismatch.")
                install_c2a(db)
                require(c2a_exact(db,c2a),"C3B2C2B previous C2A manifest mismatch.")
                a1,s1=c1_capture(db,c1)
                a2,s2=c2a_capture(db,c2a)
                a1["rights"]=sorted(a1["rights"])
                a2["rights"]=sorted(a2["rights"])
                before=(a1,s1,a2,s2)
                install(db)
                require(exact(db,spec) and inherited(db,c1,c2a,before,spec) and old_rights(db)==previous,
                        "C3B2C2B policy authority/native cascade/previous exact fixture mismatch.")
                for drift in (
                    f"GRANT DELETE ON {PIN} TO {GUARD};",
                    "CREATE POLICY c2b_extra ON migo_d5_availability.publication FOR SELECT TO PUBLIC USING(true);",
                    f"ALTER TRIGGER c3b2c0b_policy ON {WITNESS} RENAME TO c3b2c9b_policy;",
                ):
                    require(not exact(db,spec,drift),"C3B2C2B accepted unauthorized ACL, RLS or event-order drift.")
                require(exact(db,spec) and inherited(db,c1,c2a,before,spec),"C3B2C2B failed isolated drift rollback.")
                print("C3B2C2B manifest: exact versioned sealed D5 without bridge; unchanged C1/C2A ACL and body; private FORCE RLS pin, validated native FK cascade, SELECT-only policy role, three ordered witness events. ACL/PUBLIC policy/order and disabled seal drift rejected.",flush=True)
                live(db,a.dotnet)
                require(exact(db,spec) and inherited(db,c1,c2a,before,spec) and old_rights(db)==previous
                        and d5_contract(db)==spec["d5"] and bootstrap(db,"C3B2C2B no effects, private rows or backend",f"""
                            SELECT NOT EXISTS(SELECT FROM {PIN}) AND NOT EXISTS(SELECT FROM {WITNESS})
                             AND NOT EXISTS(SELECT FROM migo_c3b2c1_guard.stamp)
                             AND (SELECT count(*)=1 FROM migo_hold_history.receipt)
                             AND NOT EXISTS(SELECT FROM pg_stat_activity WHERE backend_type='client backend' AND pid<>pg_backend_pid());
                        """)=="t","C3B2C2B source D5 or fixture cleanup changed.")
        require(not folder.exists(),"C3B2C2B disposable cluster not removed.")
        print("C3B2C2B cleanup: no writer LOGIN, pin/witness/stamp/new receipt or backend; disposable PG18 removed.",flush=True)
    except KeyboardInterrupt:
        raise SystemExit(130) from None
    except (OSError,RuntimeError,ValueError,subprocess.SubprocessError) as error:
        raise SystemExit(str(error)) from None


if __name__=="__main__":
    main()
