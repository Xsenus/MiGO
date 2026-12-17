"""C3B2B2: owner-seeded synthetic historical receipt, a separate disposable PG18 cluster."""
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
from probe_booking_holder import ACL as HOLDER_ACL, ACTORS as HOLDERS, fixture_contract, migrate as apply_holder
from probe_booking_promotion import migrate as apply_promotion
from probe_enrolled_effects import login_scope
from probe_joined_session import CONTRACT as D2_CONTRACT, manifest_matches, metadata, setup as setup_d2
from probe_resolver_acl import RESOLVER, bootstrap, require
from run_stand import Database, ROOT, clean_env

SCHEMA = "migo_hold_history"
GUARD = "migo_hold_history_guard"
ACTORS = ("migo_hold_history_a", "migo_hold_history_b")
ROLES = (GUARD, *ACTORS)
PROFILE = ROOT/"infra/stand/d6c3b2b2-history-v1.sql"
MANIFEST = PROFILE.with_suffix(".json")


def exact(db, spec, drift=""):
    fields = spec["columns"]
    require(set(fields)==set(spec["policyShape"]) and all(re.fullmatch(r"migo_[a-z0-9_]+\.[a-z0-9_]+",t) for t in fields),
            "C3B2B2 unknown relations.")
    expected={(a,k,n,"") for a in ACTORS for k,n in (("USAGE",SCHEMA),("EXECUTE",spec["entry"]))}
    expected.update((GUARD,"USAGE",n,"") for n in spec["usage"])
    expected.update((GUARD,"EXECUTE",n,"") for n in (*spec["helpers"],*(
        f for f,v in spec["routines"].items() if v[4]==GUARD)))
    expected.update((GUARD,"SELECT",t,c) for t,cols in fields.items() for c in cols.split())
    actual=json.loads(bootstrap(db,"C3B2B2 effective access",f"""
        BEGIN; {drift} {metadata(quoted_roles(ROLES))} ROLLBACK;
    """))
    tables=",".join(f"'{t}'" for t in fields)
    attrs=lambda oid,keys:f"""CASE WHEN {keys} IS NULL THEN NULL ELSE
        ARRAY(SELECT a.attname::text FROM unnest({keys}) WITH ORDINALITY k(n,o)
              JOIN pg_attribute a ON a.attrelid={oid} AND a.attnum=k.n ORDER BY k.o) END"""
    definitions=json.loads(bootstrap(db,"C3B2B2 functions, effective RLS and immutable referents",f"""
        BEGIN; SET LOCAL search_path=pg_catalog,pg_temp; {drift}
        SELECT jsonb_build_object(
          'policies',(SELECT jsonb_agg(jsonb_build_array(n.nspname||'.'||c.relname,p.polname,p.polcmd,
                     pg_get_expr(p.polqual,p.polrelid,true),pg_get_expr(p.polwithcheck,p.polrelid,true),
                     p.polpermissive AND p.polroles=ARRAY['{GUARD}'::regrole::oid],
                     c.relrowsecurity AND c.relforcerowsecurity) ORDER BY n.nspname,c.relname,p.polname)
            FROM pg_policy p JOIN pg_class c ON c.oid=p.polrelid JOIN pg_namespace n ON n.oid=c.relnamespace
            WHERE n.nspname||'.'||c.relname IN ({tables})
              AND (0::oid=ANY(p.polroles) OR '{GUARD}'::regrole::oid=ANY(p.polroles))),
          'routines',(SELECT jsonb_object_agg(n.nspname||'.'||p.proname||'('||replace(oidvectortypes(p.proargtypes),' ','')||')',
                      jsonb_build_array(p.prosecdef,p.prorettype::regtype::text,p.provolatile,encode(sha256(convert_to(p.prosrc,'UTF8')),'hex'),
                        pg_get_userbyid(p.proowner),p.proconfig,
                        NOT EXISTS(SELECT FROM aclexplode(coalesce(p.proacl,acldefault('f',p.proowner))) WHERE grantee=0)))
            FROM pg_proc p JOIN pg_namespace n ON n.oid=p.pronamespace WHERE n.nspname='{SCHEMA}'),
          'constraints',(SELECT jsonb_agg(jsonb_build_array(c.conname,c.contype,{attrs('c.conrelid','c.conkey')},
                      CASE WHEN c.confrelid=0 THEN NULL ELSE c.confrelid::regclass::text END,{attrs('c.confrelid','c.confkey')})
                    ORDER BY c.conname)
            FROM pg_constraint c WHERE (c.conrelid='{SCHEMA}.receipt'::regclass AND c.contype IN ('f','p'))
                    OR (c.conrelid='migo_booking.booking'::regclass AND c.conname='history_fixture_holder_key')),
          'flags',NOT EXISTS (SELECT FROM pg_constraint c
            WHERE ((c.conrelid='{SCHEMA}.receipt'::regclass AND c.contype IN ('f','p'))
                 OR (c.conrelid='migo_booking.booking'::regclass AND c.conname='history_fixture_holder_key'))
              AND (NOT c.convalidated OR NOT c.conenforced OR c.condeferrable OR c.condeferred
                OR (c.contype='f' AND (c.confdeltype<>'r' OR c.confupdtype<>'a' OR NOT (
                    SELECT count(*)=4 AND bool_and(t.tgisinternal AND t.tgenabled IN ('O','A'))
                    FROM pg_trigger t WHERE t.tgconstraint=c.oid)))
                OR (c.contype IN ('p','u') AND NOT EXISTS (
                    SELECT FROM pg_index i WHERE i.indexrelid=c.conindid AND i.indisunique AND i.indisvalid
                        AND i.indisready AND i.indimmediate AND i.indpred IS NULL AND i.indexprs IS NULL)))),
          'closed',NOT EXISTS(SELECT FROM pg_roles q WHERE q.rolname NOT IN
              ('migo_owner','migo_bootstrap',{quoted_roles(ROLES)})
              AND has_schema_privilege(q.oid,'{SCHEMA}','USAGE,CREATE') AND NOT q.rolsuper
              AND q.rolname !~ '^pg_'),
          'trigger',EXISTS(SELECT FROM pg_trigger
              WHERE tgrelid='{SCHEMA}.receipt'::regclass AND tgname='history_immutable'
                 AND tgfoid='{SCHEMA}.reject_change()'::regprocedure AND tgtype=27 AND tgenabled='O'),
          'owner',EXISTS(SELECT FROM pg_class c JOIN pg_namespace n ON c.relnamespace=n.oid
              WHERE c.oid='{SCHEMA}.receipt'::regclass AND c.relowner=n.nspowner AND c.relowner='migo_owner'::regrole),
          'typed',EXISTS(SELECT FROM pg_attribute a WHERE a.attrelid='{SCHEMA}.receipt'::regclass AND a.attnum>0
                         GROUP BY a.attrelid HAVING count(*)=11 AND bool_and(a.attnotnull) AND count(*) FILTER
                         (WHERE a.attname IN ('operation','outcome') AND a.attcollation='pg_catalog."C"'::regcollation)=2)
        );
        ROLLBACK;
    """))
    prefix=f"tenant_id = migo_catalog.tenant_scope() AND tenant_id = {SCHEMA}.actor_tenant()"
    subject=" = migo_session_store.scope_uuid('migo.session_subject_id'::text)"
    venue=" AND venue_id = migo_session_store.scope_uuid('migo.hold_history_venue_id'::text)"
    filters={"tenant":"","subject":" AND account_id"+subject,"subjectVenue":" AND account_id"+subject+venue,
             "venue":venue,"receipt":" AND subject_id"+subject+venue}
    policies=sorted([t,"history_read","r",prefix+filters[k],None,True,True] for t,k in spec["policyShape"].items())
    routines={n:[*v,["search_path=pg_catalog, pg_temp",*(["lock_timeout=2500ms"] if n==spec["entry"] else [])],True]
              for n,v in spec["routines"].items()}
    return (set(map(tuple,actual["rights"]))==expected and actual["actors"]==dict.fromkeys(ROLES,True)
            and actual["owners"] and not actual["memberships"] and actual["databaseOwner"]=="migo_owner"
            and definitions=={"policies":policies,"routines":routines,"constraints":spec["constraints"],
                              "flags":True,"closed":True,"trigger":True,"owner":True,"typed":True})


def prepare(db, dotnet, spec):
    marker=cluster_marker(db)
    db.bootstrap()
    db.migrate(dotnet,MIGRATOR,prove_failure=False)
    apply_catalog(db,dotnet)
    fixtures(db)
    verify_migrations(db,dotnet)
    apply_hold(db,dotnet)
    apply_promotion(db,dotnet)
    apply_holder(db,dotnet)
    setup_d2(db)
    bootstrap(db,"C3B2B2 only disabled standalone fixture roles","".join(
        f"CREATE ROLE {r} NOLOGIN NOINHERIT NOSUPERUSER NOBYPASSRLS NOCREATEROLE NOCREATEDB NOREPLICATION;"
        for r in (*HOLDERS,*ROLES)),database="postgres")
    require(cluster_marker(db)==marker,"C3B2B2 cluster identity changed before overlay.")
    # Deparser compact routine identity matches shared metadata, but ALTER syntax needs full types.
    definitions=(f"{SCHEMA}.actor_tenant()",f"{SCHEMA}.intent_frame(uuid[],timestamptz,timestamptz,integer[])",
                 f"{SCHEMA}.reconcile(uuid,uuid,uuid,timestamptz,timestamptz,integer[],bytea)")
    bootstrap(db,"C3B2B2 local opt-in only","BEGIN; SET LOCAL ROLE migo_owner; SET LOCAL search_path=pg_catalog,pg_temp;\n"+
        HOLDER_ACL.read_text(encoding="utf-8")+"\n"+PROFILE.read_text(encoding="utf-8")+"\nRESET ROLE;"+
        "".join(f"ALTER FUNCTION {f} OWNER TO {GUARD};" for f in definitions)+"COMMIT;")


def live(db,dotnet):
    roles=(RESOLVER,*ACTORS)
    with login_scope(db,roles) as passwords:
        try:
            result=subprocess.run([dotnet,SCHEDULE_READ_PROBE,"--reconcile-historical-hold",db.socket],
                cwd=ROOT,env=db.env,input="\n".join([*(passwords[r] for r in roles),db.owner_password])+"\n",
                capture_output=True,text=True,timeout=25)
        except subprocess.TimeoutExpired as e:
            stages=("codec","seed","constraints","positive","expiry","revoke","clean")
            raw=e.stderr or b""
            if isinstance(raw,bytes):
                raw=raw.decode("utf-8",errors="replace")
            stage=next((s for s in stages if f"C3B2B2 stage: {s}" in raw.splitlines()), "start")
            for line in reversed(raw.splitlines()):
                if line.startswith("C3B2B2 stage: ") and line.removeprefix("C3B2B2 stage: ") in stages:
                    stage=line.removeprefix("C3B2B2 stage: ")
                    break
            raise RuntimeError(f"C3B2B2 child timeout at {stage}.") from None
        facts=[l for l in result.stdout.splitlines() if l.startswith("C3B2B2 historical receipt: ")]
        safe=next((l for l in result.stderr.splitlines() if l.startswith("C3B2B2 runtime: ") and len(l)<=260),
                  "no safe diagnostic")
        require(result.returncode==0 and len(facts)==4,f"C3B2B2 exit {result.returncode}: {safe}")
        print("\n".join(facts),flush=True)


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
        previous=json.loads(D2_CONTRACT.read_text(encoding="utf-8"))
        require(spec["version"]==1 and spec["postgresMajor"]==18 and spec["standOnly"] is True
                and tuple(spec["actors"])==ACTORS and spec["guard"]==GUARD,"C3B2B2 unknown manifest.")
        with tempfile.TemporaryDirectory(prefix="migo-stand-") as place:
            folder=Path(place)
            db=Database(a.pg_bin.resolve(),folder,clean_env())
            db.initialize()
            with db.start():
                prepare(db,a.dotnet,spec)
                require(exact(db,spec),"C3B2B2 initial exact ACL/shape mismatch.")
                for negative in (
                    f"GRANT SELECT(id) ON migo_booking.booking TO {GUARD};",
                    f"GRANT EXECUTE ON FUNCTION {SCHEMA}.reconcile(uuid,uuid,uuid,timestamptz,timestamptz,integer[],bytea) TO PUBLIC;",
                    f"CREATE POLICY extra_history ON {SCHEMA}.receipt AS PERMISSIVE FOR SELECT TO PUBLIC USING(true);",
                    f"ALTER TABLE {SCHEMA}.receipt DISABLE TRIGGER history_immutable;",
                ):
                    require(not exact(db,spec,negative),"C3B2B2 manifest accepted synthetic privilege/policy/trigger drift.")
                require(exact(db,spec) and fixture_contract(db) and manifest_matches(db,previous),
                        "C3B2B2 rolled-back drift or existing D1/D2/Hold fixture boundary changed.")
                print("C3B2B2 manifest: exact closed A/B EXECUTE and NOLOGIN read columns/functions/RLS/FKs; book ACL, PUBLIC ACL/RLS and immutability drift denied before actor LOGIN.",flush=True)
                live(db,a.dotnet)
                require(exact(db,spec) and fixture_contract(db) and manifest_matches(db,previous),
                        "C3B2B2 live proof changed fixture access.")
        require(not folder.exists(),"C3B2B2 disposable cluster not removed.")
        print("C3B2B2 cleanup: separate temporary LOGIN, password, CONNECT, physical backend and cluster closed.",flush=True)
    except KeyboardInterrupt:
        raise SystemExit(130) from None
    except (OSError,RuntimeError,ValueError,subprocess.SubprocessError) as error:
        raise SystemExit(str(error)) from None


if __name__=="__main__":
    main()
