"""D6B5: immutable typed audit/outbox in the existing stand-only enrolled promotion XID."""
import argparse
from contextlib import contextmanager
import json
import os
from pathlib import Path
import secrets
import signal
import subprocess
import tempfile

from check_catalog import MIGRATOR, SCHEDULE_READ_PROBE
from enrolled_effects_restore_proof import verify_enrolled_restore
from persistent_move_restore_proof import quoted_roles
from probe_booking_hold import ORIGINAL
from probe_effective_availability import D4_CONTRACT, MANIFEST as D5_MANIFEST, effective
from probe_enrolled_availability import MANIFEST as D6B3_MANIFEST, contract_matches, setup_profile
from probe_enrolled_executor import LOGIN as BASE_LOGIN, MANIFEST as D6B4B_MANIFEST, exact_acl, install_executor
from probe_enrolled_prepare import MANIFEST as D6B4A_MANIFEST, guarded_acl, install_prepare
from probe_joined_session import CONTRACT as D2_CONTRACT, manifest_matches, metadata
from probe_resolver_acl import bootstrap, require, sql_result
from run_stand import Database, ROOT, clean_env

RECORDER = "migo_d6b5_recorder"
READERS = ("migo_d6b5_reader_a", "migo_d6b5_reader_b")
ROLES = (RECORDER,*READERS)
SQL = ROOT/"infra/stand"
VERSIONED = SQL/"d6b5-enrolled-effects-v1.sql"
MANIFEST = SQL/"d6b5-enrolled-effects-v1.json"


def exact_effects(db, spec, *, drift=""):
    expected=set()
    for role, label in ((RECORDER,"recorder"),(READERS[0],"reader"),(READERS[1],"reader")):
        expected.update((role,p.upper(),obj,"") for p in ("usage","execute")
                        for obj in spec[label+p.title()])
        expected.update((role,"SELECT",rel,c) for rel in spec["relations"] for c in spec[label+"Select"].split())
        if role==RECORDER:
            expected.update((role,"INSERT",rel,c) for rel in spec["relations"] for c in spec["recorderInsert"].split())
    actual = json.loads(bootstrap(db,"D6B5 exact effective stand roles",
                                 f"BEGIN; {drift} {metadata(quoted_roles(ROLES))} ROLLBACK;"))
    shape=bootstrap(db,"D6B5 exact typed FK graph + closed recorder",f"""
        BEGIN; {drift}
        WITH edges(n,rel,ref,def,ddl) AS (VALUES
            ('d6b5_receipt_requires_audit','migo_d4_confirm.receipt'::regclass,'migo_d6b5_effect.audit_transition'::regclass,true,
             'FOREIGN KEY (tenant_id, venue_id, enrolled_effect_booking_id, snapshot_id) REFERENCES migo_d6b5_effect.audit_transition(tenant_id, venue_id, booking_id, snapshot_id) DEFERRABLE INITIALLY DEFERRED'),
            ('d6b5_audit_requires_outbox','migo_d6b5_effect.audit_transition'::regclass,'migo_d6b5_effect.outbox_event'::regclass,true,
             'FOREIGN KEY (tenant_id, venue_id, booking_id, snapshot_id, event_kind, event_version) REFERENCES migo_d6b5_effect.outbox_event(tenant_id, venue_id, booking_id, snapshot_id, event_kind, event_version) DEFERRABLE INITIALLY DEFERRED'),
            ('d6b5_outbox_exact_audit','migo_d6b5_effect.outbox_event'::regclass,'migo_d6b5_effect.audit_transition'::regclass,false,
             'FOREIGN KEY (tenant_id, venue_id, booking_id, snapshot_id, event_kind, event_version) REFERENCES migo_d6b5_effect.audit_transition(tenant_id, venue_id, booking_id, snapshot_id, event_kind, event_version)'),
            ('d6b5_audit_exact_receipt','migo_d6b5_effect.audit_transition'::regclass,'migo_d4_confirm.receipt'::regclass,false,
             'FOREIGN KEY (tenant_id, venue_id, booking_id, snapshot_id, receipt_operation) REFERENCES migo_d4_confirm.receipt(tenant_id, venue_id, booking_id, snapshot_id, operation)')
        )
        SELECT NOT EXISTS (SELECT FROM edges e WHERE NOT EXISTS (SELECT FROM pg_constraint c
                WHERE c.conname=e.n AND c.conrelid=e.rel AND c.confrelid=e.ref AND c.convalidated
                  AND c.condeferrable=e.def AND c.condeferred=e.def AND pg_get_constraintdef(c.oid,false)=e.ddl))
           AND (SELECT a.attgenerated='s' AND regexp_replace(pg_get_expr(d.adbin,d.adrelid),'[[:space:]]','','g')=
                  'CASEWHEN(operation=''promote_enrolled_hold''::text)THENbooking_idELSENULL::uuidEND'
               FROM pg_attribute a JOIN pg_attrdef d ON d.adrelid=a.attrelid AND d.adnum=a.attnum
               WHERE a.attrelid='migo_d4_confirm.receipt'::regclass AND a.attname='enrolled_effect_booking_id')
           AND (SELECT count(*)=2 AND bool_and(relrowsecurity AND relforcerowsecurity AND relowner='migo_owner'::regrole)
                  FROM pg_class WHERE relnamespace='migo_d6b5_effect'::regnamespace AND relkind='r')
           AND (SELECT count(*)=2 AND bool_and(tgenabled='O')
                  FROM pg_trigger WHERE tgname='d6b5_immutable' AND tgrelid IN
                    ('migo_d6b5_effect.audit_transition'::regclass,'migo_d6b5_effect.outbox_event'::regclass))
           AND (SELECT tgenabled='O' AND tgfoid='migo_d6b5_effect.record_receipt()'::regprocedure
                  FROM pg_trigger WHERE tgname='d6b5_receipt_effects' AND tgrelid='migo_d4_confirm.receipt'::regclass)
           AND (SELECT count(*)=6 AND bool_and(
                 CASE WHEN p.proname IN ('record_receipt','pending_same_xid')
                      THEN p.prosecdef AND p.proowner='{RECORDER}'::regrole
                      ELSE NOT p.prosecdef AND p.proowner='migo_owner'::regrole END
                 AND p.proconfig=ARRAY['search_path=pg_catalog, pg_temp']
                 AND NOT EXISTS(SELECT FROM aclexplode(coalesce(p.proacl,acldefault('f',p.proowner))) acl WHERE grantee=0))
                  FROM pg_proc p WHERE p.pronamespace='migo_d6b5_effect'::regnamespace)
           AND NOT EXISTS (SELECT FROM pg_roles q
               WHERE q.rolname IN ({quoted_roles((*BASE_LOGIN,"migo_api"))})
                   AND has_schema_privilege(q.oid,'migo_d6b5_effect','USAGE,CREATE'));
        ROLLBACK;
    """)
    return (set(map(tuple,actual["rights"]))==expected and actual["actors"]==dict.fromkeys(ROLES,True)
            and not actual["memberships"] and actual["owners"] and actual["databaseOwner"]=="migo_owner" and shape=="t")


@contextmanager
def login_scope(db, roles):
    temp={role:secrets.token_hex(24) for role in roles}
    try:
        bootstrap(db,"D6B5 bounded fixture LOGIN","BEGIN;"+"".join(
            f"ALTER ROLE {r} LOGIN PASSWORD '{key}'; GRANT CONNECT ON DATABASE migo_stand TO {r};"
            for r,key in temp.items())+"COMMIT;")
        yield temp
    finally:
        bootstrap(db,"D6B5 close only temporary LOGIN","BEGIN;"+"".join(
            f"ALTER ROLE {r} NOLOGIN PASSWORD NULL; REVOKE CONNECT ON DATABASE migo_stand FROM {r};"
            for r in roles)+"COMMIT;")
        names=quoted_roles(roles)
        require(bootstrap(db,"D6B5 no temporary login/access/backend",f"""
            SELECT NOT EXISTS(SELECT FROM pg_authid WHERE rolname IN ({names})
              AND (rolcanlogin OR rolpassword IS NOT NULL OR has_database_privilege(oid,'migo_stand','CONNECT')))
              AND NOT EXISTS(SELECT FROM pg_stat_activity WHERE usename IN ({names}));
        """)=="t","D6B5 временные LOGIN/CONNECT/backend остались.")


def run(db,dotnet,mode,keys,*,expected):
    got=subprocess.run([dotnet,SCHEDULE_READ_PROBE,mode,db.socket],
                       cwd=ROOT,env=db.env,input="\n".join(keys)+"\n",text=True,capture_output=True,timeout=32)
    facts=[l for l in got.stdout.splitlines() if l.startswith(("Enrolled effects D6B5: ","Enrolled executor D6B4B: "))]
    safe=next((l for l in got.stderr.splitlines()
        if l.startswith(("Enrolled effects D6B5 runtime: ","Enrolled executor D6B4B runtime: ")) and len(l)<=255),
        "без безопасного сообщения")
    require(got.returncode==0 and len(facts)==expected,f"D6B5 {mode}: exit {got.returncode}: {safe}")
    print("\n".join(facts),flush=True)


def reject_prerequisite_drift(db, ddl, prior):
    # Оба штатных объекта существуют и совпадают по именам; меняем только их каталог в откатываемой транзакции.
    shapes=(
        """
        ALTER TABLE migo_booking.booking DROP CONSTRAINT d6b4b_enrolled_receipt;
        ALTER TABLE migo_booking.booking ADD CONSTRAINT d6b4b_enrolled_receipt
            FOREIGN KEY (tenant_id,holder_account_id,enrolled_promotion_booking_id,enrolled_promotion_operation)
            REFERENCES migo_d4_confirm.receipt(tenant_id,principal_id,booking_id,operation)
            DEFERRABLE INITIALLY DEFERRED;
        """,
        """
        DROP TRIGGER d6b4b_precommit ON migo_booking.booking;
        CREATE FUNCTION migo_d6b4b_exec.d6b5_negative_fixture() RETURNS trigger
        LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$ BEGIN RETURN NULL; END; $$;
        ALTER FUNCTION migo_d6b4b_exec.d6b5_negative_fixture() OWNER TO migo_d6b4b_write_guard;
        CREATE CONSTRAINT TRIGGER d6b4b_precommit AFTER UPDATE ON migo_booking.booking
        DEFERRABLE INITIALLY DEFERRED FOR EACH ROW
        WHEN (OLD.state='held' AND NEW.state='confirmed' AND NEW.holder_account_id IS NOT NULL)
        EXECUTE FUNCTION migo_d6b4b_exec.d6b5_negative_fixture();
        """,
    )
    for shape in shapes:
        result=db.psql("migo_bootstrap","migo_stand",sql="BEGIN;\n"+shape+ddl+"\nCOMMIT;",timeout=12)
        sql_result(result,"reject same-name D6B4B prerequisite drift",expected_failure="23514")
        require("D6B5 requires the versioned D6B4B receipt and commit guard" in result.stderr
            and bootstrap(db,"no D6B5 schema or generated FK column after prerequisite reject","""
                SELECT to_regnamespace('migo_d6b5_effect') IS NULL AND NOT EXISTS
                    (SELECT FROM pg_attribute WHERE attrelid='migo_d4_confirm.receipt'::regclass
                      AND attname='enrolled_effect_booking_id' AND NOT attisdropped);
            """)=="t" and prior_receipt(db)==prior,"D6B5 drift guard was late or left partial DDL/data.")
    print("Enrolled effects D6B5: same-name reordered prior FK and replaced exact prior trigger function each reject before DDL, no partial schema or receipt edit.",flush=True)


def prior_receipt(db):
    # Не выводим даже содержимое синтетического fingerprint/receipt; строка сравнивается внутри harness.
    return bootstrap(db,"preexisting ordinary receipt exact image","""
        SELECT coalesce(jsonb_agg(to_jsonb(r)-'enrolled_effect_booking_id')::text,'')
        FROM migo_d4_confirm.receipt r WHERE command_key='fixture-prior-d4-effects';
    """)


def add_prior(db):
    bootstrap(db,"seed prior ordinary committed D4 receipt","""
        BEGIN; SET LOCAL ROLE migo_owner;
        SET LOCAL migo.tenant_id='10000000-0000-0000-0000-000000000001';
    """+ORIGINAL+"""
        INSERT INTO migo_d4_confirm.receipt(tenant_id,principal_id,operation,command_key,fingerprint,venue_id,booking_id,snapshot_id)
        VALUES ('10000000-0000-0000-0000-000000000001','30000000-0000-0000-0000-000000000006','confirm_booking',
                'fixture-prior-d4-effects',sha256('fixture'::bytea),'20000000-0000-0000-0000-000000000001',
                '40000000-0000-0000-0000-000000000099','50000000-0000-0000-0000-000000000099');
        COMMIT;
    """)
    image=prior_receipt(db)
    require(bool(image),"Нет существующей ordinary exact receipt до D6B5.")
    return image


def verify_immutable(db):
    shape = """
      SELECT jsonb_build_array(
           (SELECT jsonb_agg(to_jsonb(a) ORDER BY tenant_id,booking_id) FROM migo_d6b5_effect.audit_transition a),
           (SELECT jsonb_agg(to_jsonb(o) ORDER BY tenant_id,booking_id) FROM migo_d6b5_effect.outbox_event o))::text;
    """
    before=bootstrap(db,"committed exact effects image",shape)
    for sql in (
        "UPDATE migo_d6b5_effect.audit_transition SET recorded_at=recorded_at WHERE tenant_id='10000000-0000-0000-0000-000000000001';",
        "DELETE FROM migo_d6b5_effect.outbox_event WHERE tenant_id='10000000-0000-0000-0000-000000000001';",
    ):
        out=db.psql("migo_bootstrap","migo_stand",sql="BEGIN; "+sql+" ROLLBACK;",timeout=12)
        sql_result(out,"immutable actual committed effect",expected_failure="23514")
        require("D6B5 typed effects are append only" in out.stderr,"Mutation failed for a reason other than append-only.")
    require(bootstrap(db,"after immutable negative effect attempts",shape)==before,"Stored effects were edited.")
    print("Enrolled effects D6B5: real UPDATE/DELETE on committed typed effects rejected with 23514; unchanged exact image.",flush=True)


def install_recorder(db):
    bootstrap(db,"D6B5 fixture roles initially NOLOGIN","".join(
        f"CREATE ROLE {r} NOLOGIN NOINHERIT NOSUPERUSER NOBYPASSRLS NOCREATEROLE NOCREATEDB NOREPLICATION;" for r in ROLES),
        database="postgres")
    bootstrap(db,"D6B5 protected effect recorder and test-only deferred rejection",
        "BEGIN; SET LOCAL ROLE migo_owner;\n"+(SQL/"d6b5-enrolled-effects-fixture.sql").read_text(encoding="utf-8")+"""
        CREATE FUNCTION migo_d6b5_effect.fixture_reject() RETURNS trigger
        LANGUAGE plpgsql SECURITY INVOKER SET search_path=pg_catalog,pg_temp AS $$
        BEGIN
            RAISE check_violation USING MESSAGE='synthetic deferred outbox rejection', CONSTRAINT='d6b5_fixture_outbox_reject';
        END;
        $$;
        REVOKE ALL ON FUNCTION migo_d6b5_effect.fixture_reject() FROM PUBLIC;
        CREATE CONSTRAINT TRIGGER d6b5_fixture_reject AFTER INSERT ON migo_d6b5_effect.outbox_event
           DEFERRABLE INITIALLY DEFERRED FOR EACH ROW
           WHEN (NEW.booking_id='80000000-0000-0000-0000-000000000004'
             AND NEW.tenant_id='10000000-0000-0000-0000-000000000001')
           EXECUTE FUNCTION migo_d6b5_effect.fixture_reject();
        RESET ROLE;
        """+f"ALTER FUNCTION migo_d6b5_effect.record_receipt() OWNER TO {RECORDER};"
           +f"ALTER FUNCTION migo_d6b5_effect.pending_same_xid() OWNER TO {RECORDER};"
           +(SQL/"d6b5-pending-overlay.sql").read_text(encoding="utf-8")+"\nCOMMIT;")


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
        b4b=json.loads(D6B4B_MANIFEST.read_text(encoding="utf-8"))
        b4a=json.loads(D6B4A_MANIFEST.read_text(encoding="utf-8"))
        b3=json.loads(D6B3_MANIFEST.read_text(encoding="utf-8"))
        d2=json.loads(D2_CONTRACT.read_text(encoding="utf-8"))
        d4=json.loads(D4_CONTRACT.read_text(encoding="utf-8"))
        d5=json.loads(D5_MANIFEST.read_text(encoding="utf-8"))
        require(spec["version"]==1 and spec["postgresMajor"]==18 and spec["standOnly"]
            and spec["recorder"]==RECORDER and spec["scopedReaders"]==list(READERS)
            and spec["event"]=="booking.enrolled_hold_confirmed" and spec["eventVersion"]==1,"Неизвестный D6B5 manifest.")
        ddl="BEGIN;\n"+VERSIONED.read_text(encoding="utf-8")+"\nCOMMIT;"
        with tempfile.TemporaryDirectory(prefix="migo-stand-") as folder:
            location=Path(folder)
            db=Database(args.pg_bin.resolve(),location,clean_env())
            db.initialize()
            with db.start():
                setup_profile(db,args.dotnet,d5)
                install_prepare(db)
                install_executor(db,b4b)
                before=add_prior(db)
                reject_prerequisite_drift(db,VERSIONED.read_text(encoding="utf-8"),before)
                bootstrap(db,"D6B5 one explicit versioned up",ddl)
                require(prior_receipt(db)==before and bootstrap(db,"no product grant/backfill after Up",f"""
                    SELECT NOT EXISTS(SELECT FROM pg_roles WHERE rolname IN ({quoted_roles(ROLES)}))
                      AND NOT EXISTS(SELECT FROM migo_d6b5_effect.audit_transition)
                      AND NOT EXISTS(SELECT FROM migo_d6b5_effect.outbox_event)
                      AND NOT EXISTS(SELECT FROM pg_trigger WHERE tgname='d6b5_receipt_effects');
                """)=="t" and exact_acl(db,b3,b4b),"D6B5 Up выполнил backfill, выдал роли либо изменил прежний receipt.")
                with login_scope(db,("migo_d6b4b_a",)) as secrets:
                    run(db,args.dotnet,"--enrolled-hold-without-recorder",[secrets["migo_d6b4b_a"],db.owner_password],expected=1)
                install_recorder(db)
                require(exact_effects(db,spec) and not exact_effects(db,spec,drift=
                    "GRANT SELECT(booking_id) ON migo_d6b5_effect.audit_transition TO migo_d6b5_reader_a;")
                    and not exact_effects(db,spec,drift="ALTER TABLE migo_d4_confirm.receipt DISABLE TRIGGER d6b5_receipt_effects;")
                    and exact_effects(db,spec) and exact_acl(db,b3,b4b,effects=True)
                    and guarded_acl(db,b3,b4a) and contract_matches(db,b3) and effective(db,d5,d4) and manifest_matches(db,d2),
                    "D6B5 exact ACL/RLS/trigger, negative drift or accepted profiles before LOGIN mismatch.")
                print("Enrolled effects D6B5: exact reciprocal FK/closed recorder manifests; prior ordinary receipt untouched, no backfill or raw LOGIN effect privileges.",flush=True)
                with login_scope(db,(*BASE_LOGIN,*READERS)) as secrets:
                    run(db,args.dotnet,"--enrolled-hold-effects",
                         [secrets[r] for r in BASE_LOGIN]+[db.owner_password]+[secrets[r] for r in READERS],expected=8)
                verify_immutable(db)
                prior=db.psql("migo_bootstrap","migo_stand",sql=ddl,timeout=12)
                sql_result(prior,"reject implicit retrospective enrolled audit/outbox",expected_failure="23514")
                require("D6B5 will not backfill older enrolled receipts" in prior.stderr and prior_receipt(db)==before
                    and exact_effects(db,spec) and exact_acl(db,b3,b4b,effects=True) and guarded_acl(db,b3,b4a)
                    and contract_matches(db,b3) and effective(db,d5,d4) and manifest_matches(db,d2),
                    "D6B5 неверный preexisting-data отказ или changed ACL/ordinary receipt.")
                def previous_profiles(profile):
                    return (exact_effects(profile,spec) and exact_acl(profile,b3,b4b,effects=True)
                        and guarded_acl(profile,b3,b4a) and contract_matches(profile,b3)
                        and effective(profile,d5,d4) and manifest_matches(profile,d2))

                verify_enrolled_restore(db,args.dotnet,SCHEDULE_READ_PROBE,previous_profiles,login_scope,verify_immutable)
        require(not location.exists(),"Временный D6B5 кластер не удалён.")
        print("Enrolled effects D6B5: enrollment history is never backfilled; prior ordinary receipt retained; temporary fixture LOGIN/password/CONNECT/backend and cluster removed.",flush=True)
    except KeyboardInterrupt:
        raise SystemExit(130) from None
    except (OSError,RuntimeError,ValueError,subprocess.SubprocessError) as error:
        raise SystemExit(str(error)) from None


if __name__=="__main__":
    main()
