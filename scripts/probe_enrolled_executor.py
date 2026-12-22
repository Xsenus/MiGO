"""D6B4B narrowly versioned synthetic enrolled promotion on isolated PostgreSQL 18."""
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
from probe_enrolled_availability import MANIFEST as D6B3_MANIFEST, contract_matches, setup_profile
from probe_enrolled_prepare import MANIFEST as D6B4A_MANIFEST, guarded_acl, install_prepare
from probe_joined_session import CONTRACT as D2_CONTRACT, manifest_matches, metadata
from probe_resolver_acl import bootstrap, require
from run_stand import Database, ROOT, clean_env

ACTORS = ("migo_d6b4b_a", "migo_d6b4b_b")
READ_GUARD = "migo_d6b4b_guard"
WRITE_GUARD = "migo_d6b4b_write_guard"
ROLES = (*ACTORS, READ_GUARD, WRITE_GUARD)
LOGIN = ("migo_probe_resolver", *ACTORS, "migo_d6b4_a", "migo_d4_writer", "migo_d2_revoker_a")
MANIFEST = ROOT / "infra/stand/d6b4b-permissions-v1.json"
SQL = ROOT / "infra/stand"
EXEC = "migo_d6b4b_exec."


def exact_acl(db, baseline, spec, *, drift="", effects=False):
    expected = set()
    derivation = json.loads(json.dumps(baseline).replace("d6b3", "d6b4b"))
    derivation["reader"]["usage"].append(EXEC.rstrip("."))
    derivation["reader"]["execute"].extend(EXEC+name for name in spec["publicActorFunctions"])
    mutator = {"usage": spec["guardUsage"],
               "execute": ["migo_catalog.tenant_scope()", "migo_session_store.scope_uuid(text)", "migo_d6b4b_gate.allowed_org(uuid)"]
                          +[EXEC+x for x in (*spec["publicActorFunctions"], *spec["privateFunctions"])],
               "select": spec["guardSelect"], "update": spec["guardUpdate"], "insert": spec["guardInsert"]}
    if effects:
        mutator["usage"] = [*mutator["usage"], "migo_d6b5_effect"]
        mutator["execute"].append("migo_d6b5_effect.pending_same_xid()")
    for who, role in ((ACTORS[0],derivation["reader"]), (ACTORS[1],derivation["reader"]),
                      (READ_GUARD,derivation["guard"]), (WRITE_GUARD,mutator)):
        expected.update((who,p.upper(),x,"") for p in ("usage","execute") for x in role[p])
        expected.update((who,p.upper(),x,c) for p in ("select","insert","update")
                        for x,cols in role.get(p,{}).items() for c in cols.split())
        if who==WRITE_GUARD:
            expected.update((who,"TABLE DELETE",x,"") for x in spec["guardDelete"])
    actual=json.loads(bootstrap(db,"D6B4B actor/definer exact ACL",
                               f"BEGIN; {drift} {metadata(quoted_roles(ROLES))} ROLLBACK;"))
    secdef = "'lookup','apply','pending_valid','commit_guard'"
    exact = bootstrap(db,"D6B4B sealed operation/holder FK/precommit gate",f"""
        BEGIN; {drift}
        SELECT (SELECT count(*)=9 AND bool_and(p.proowner='{WRITE_GUARD}'::regrole
                      AND p.prosecdef=(p.proname IN ({secdef}))
                      AND p.proconfig=ARRAY['search_path=pg_catalog, pg_temp']
                      AND NOT EXISTS(SELECT FROM aclexplode(coalesce(p.proacl,acldefault('f',p.proowner))) a
                        WHERE a.grantee=0 OR (a.grantee NOT IN ('{WRITE_GUARD}'::regrole,'migo_d6b4b_a'::regrole,'migo_d6b4b_b'::regrole))))
                FROM pg_proc p WHERE p.pronamespace='migo_d6b4b_exec'::regnamespace)
          AND NOT has_schema_privilege('migo_api','migo_d6b4b_exec','USAGE,CREATE')
          AND NOT has_schema_privilege('migo_d4_writer','migo_d6b4b_exec','USAGE,CREATE')
          AND NOT has_schema_privilege('migo_d6b4_a','migo_d6b4b_exec','USAGE,CREATE')
          AND (SELECT convalidated AND condeferrable AND condeferred
                    AND pg_get_constraintdef(oid,false)='FOREIGN KEY (tenant_id, enrolled_promotion_booking_id, holder_account_id, enrolled_promotion_operation) REFERENCES migo_d4_confirm.receipt(tenant_id, booking_id, principal_id, operation) DEFERRABLE INITIALLY DEFERRED'
                FROM pg_constraint WHERE conname='d6b4b_enrolled_receipt' AND conrelid='migo_booking.booking'::regclass)
          AND (SELECT tgdeferrable AND tginitdeferred AND tgenabled='O'
                FROM pg_trigger WHERE tgname='d6b4b_precommit' AND tgrelid='migo_booking.booking'::regclass)
          AND (SELECT tgenabled='O' FROM pg_trigger WHERE tgname='d6b4b_receipt_operation'
                    AND tgrelid='migo_d4_confirm.receipt'::regclass)
          AND NOT EXISTS (SELECT FROM pg_class WHERE oid IN ('migo_booking.booking'::regclass,
                    'migo_booking.allocation'::regclass,'migo_d4_confirm.receipt'::regclass,
                    'migo_d6b4b_exec.pending_scope'::regclass)
                    AND NOT (relrowsecurity AND relforcerowsecurity));
        ROLLBACK;
    """)
    return (set(map(tuple,actual["rights"]))==expected and actual["actors"]==dict.fromkeys(ROLES,True)
            and not actual["memberships"] and actual["owners"] and actual["databaseOwner"]=="migo_owner" and exact=="t")


def live(db,dotnet):
    passwords={role:secrets.token_hex(24) for role in LOGIN}
    try:
        bootstrap(db,"D6B4B temporary fixture LOGIN","BEGIN;"+"".join(
            f"ALTER ROLE {r} LOGIN PASSWORD '{key}'; GRANT CONNECT ON DATABASE migo_stand TO {r};"
            for r,key in passwords.items())+"COMMIT;")
        got=subprocess.run([dotnet,SCHEDULE_READ_PROBE,"--execute-enrolled-hold",db.socket],
            cwd=ROOT,env=db.env,input="\n".join([*passwords.values(),db.owner_password])+"\n",
            text=True,capture_output=True,timeout=31)
        facts=[l for l in got.stdout.splitlines() if l.startswith("Enrolled executor D6B4B: ")]
        safe=next((l for l in got.stderr.splitlines() if l.startswith("Enrolled executor D6B4B runtime: ")
                   and len(l)<=240),"без безопасного сообщения")
        require(got.returncode==0 and len(facts)==4,f"D6B4B exit {got.returncode}: {safe}")
        print("\n".join(facts),flush=True)
    finally:
        bootstrap(db,"D6B4B close temporary LOGIN","BEGIN;"+"".join(
            f"ALTER ROLE {r} NOLOGIN PASSWORD NULL; REVOKE CONNECT ON DATABASE migo_stand FROM {r};"
            for r in LOGIN)+"COMMIT;")
        roles=quoted_roles((*LOGIN,READ_GUARD,WRITE_GUARD))
        require(bootstrap(db,"D6B4B no role access or backend",f"""
            SELECT NOT EXISTS(SELECT FROM pg_authid WHERE rolname IN ({roles})
             AND (rolcanlogin OR rolpassword IS NOT NULL OR has_database_privilege(oid,'migo_stand','CONNECT')))
             AND NOT EXISTS(SELECT FROM pg_stat_activity WHERE usename IN ({roles}));
        """)=="t","Остались D6B4B временные реквизиты/роль/backend.")


def install_executor(db,spec):
    bootstrap(db,"D6B4B narrow versioned invariants, no grants", "BEGIN; SET LOCAL ROLE migo_owner;\n"+
        (SQL/"d6b4b-enrolled-invariants-v1.sql").read_text(encoding="utf-8")+"\nCOMMIT;")
    require(bootstrap(db,"no actor by versioned DDL",f"""
       SELECT to_regnamespace('migo_d6b4b_exec') IS NULL
         AND NOT EXISTS(SELECT FROM pg_roles WHERE rolname IN ({quoted_roles(ROLES)}));
    """)=="t","Версионированный DDL неожиданно создал actor или executor.")
    bootstrap(db,"D6B4B distinct sealed fixture roles","".join(
        f"CREATE ROLE {r} NOLOGIN NOINHERIT NOSUPERUSER NOBYPASSRLS NOCREATEROLE NOCREATEDB NOREPLICATION;"
        for r in ROLES),database="postgres")
    bootstrap(db,"D6B4B synthetic-only executor closed in one transaction",
        "BEGIN; SET LOCAL ROLE migo_owner;\n"+render(execute=True)+
        (SQL/"d6b4b-executor-acl.sql").read_text(encoding="utf-8")+"\n"+
        (SQL/"d6b4b-executor.sql").read_text(encoding="utf-8")+"\nRESET ROLE;"+
        "".join(f"ALTER FUNCTION {f} OWNER TO {READ_GUARD};" for f in signatures(execute=True))+
        "".join(f"ALTER FUNCTION {EXEC}{f} OWNER TO {WRITE_GUARD};"
                for f in (*spec["publicActorFunctions"],*spec["privateFunctions"]))+"COMMIT;")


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
        baseline=json.loads(D6B3_MANIFEST.read_text(encoding="utf-8"))
        prepare=json.loads(D6B4A_MANIFEST.read_text(encoding="utf-8"))
        d2=json.loads(D2_CONTRACT.read_text(encoding="utf-8"))
        d4=json.loads(D4_CONTRACT.read_text(encoding="utf-8"))
        d5=json.loads(D5_MANIFEST.read_text(encoding="utf-8"))
        require(spec["version"]==1 and spec["postgresMajor"]==18 and spec["standOnly"]
                and spec["actors"]==list(ACTORS) and spec["writeGuard"]==WRITE_GUARD
                and spec["baseAvailabilityManifest"]==D6B3_MANIFEST.name and baseline["version"]==1,
                "Неизвестный D6B4B manifest.")
        with tempfile.TemporaryDirectory(prefix="migo-stand-") as folder:
            location=Path(folder)
            db=Database(args.pg_bin.resolve(),location,clean_env())
            db.initialize()
            with db.start():
                setup_profile(db,args.dotnet,d5)
                install_prepare(db)
                install_executor(db,spec)
                require(exact_acl(db,baseline,spec) and not exact_acl(db,baseline,spec,drift=
                    "GRANT UPDATE(state) ON migo_booking.booking TO migo_d6b4b_a;") and not exact_acl(db,baseline,spec,drift=
                    "ALTER TABLE migo_booking.booking DISABLE TRIGGER d6b4b_precommit;")
                    and exact_acl(db,baseline,spec) and guarded_acl(db,baseline,prepare)
                    and contract_matches(db,baseline) and effective(db,d5,d4) and manifest_matches(db,d2),
                    "D6B4B role/drift, exact precommit boundary or older-profile ACL before LOGIN mismatch.")
                print("Enrolled executor D6B4B: exact operation/holder FK, separate effective ACL and closed definer; actor UPDATE and disabled commit guard rejected.",flush=True)
                live(db,args.dotnet)
                require(bootstrap(db,"no retained session witness", "SELECT NOT EXISTS(SELECT FROM migo_d6b4b_exec.pending_scope);")=="t"
                        and exact_acl(db,baseline,spec) and guarded_acl(db,baseline,prepare)
                        and contract_matches(db,baseline) and effective(db,d5,d4) and manifest_matches(db,d2),
                        "D6B4B effective boundaries changed after probe.")
        require(not location.exists(),"Временный D6B4B кластер не удалён.")
        print("Enrolled executor D6B4B: temporary LOGIN/password/CONNECT/backends closed; disposable cluster removed.",flush=True)
    except KeyboardInterrupt:
        raise SystemExit(130) from None
    except (OSError,RuntimeError,ValueError,subprocess.SubprocessError) as error:
        raise SystemExit(str(error)) from None


if __name__=="__main__":
    main()
