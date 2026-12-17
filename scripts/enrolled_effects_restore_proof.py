"""D6B6: logical recovery of the sealed synthetic enrolled booking fixture to a second PG18 cluster."""
import json
from pathlib import Path
import re
import stat
import subprocess
import tempfile

from enrolled_availability_profile import render
from persistent_move_restore_proof import ManifestMismatch, archive_command, check_roles, cluster_marker, quoted_roles
from probe_resolver_acl import bootstrap, require, sql_result
from run_stand import Database, ROOT

SQL = ROOT/"infra/stand"
MANIFEST = SQL/"d6b6-enrolled-restore-v1.json"
CATALOG = SQL/"d6b6-enrolled-restore-catalog.sql"
ACTORS = ("migo_probe_resolver","migo_d6b4b_a","migo_d6b4b_b","migo_d6b5_reader_a","migo_d6b5_reader_b")
DATA_SCHEMAS = ("migo_meta","migo_catalog","migo_session_store","migo_booking","migo_d4_confirm",
                "migo_d5_availability","migo_d2_scope","migo_d6b2_fixture","migo_d6b4b_exec","migo_d6b5_effect")
B = "10000000-0000-0000-0000-000000000002"
VENUE = "20000000-0000-0000-0000-000000000001"
TARGET = "80000000-0000-0000-0000-000000000086"
SNAPSHOT = "90000000-0000-0000-0000-000000000086"


def validate_contract():
    contract=json.loads(MANIFEST.read_text(encoding="utf-8"))
    require(contract["version"]==1 and contract["postgresMajor"]==18 and contract["standOnly"] is True
        and contract["database"]=="migo_stand" and contract["databaseOwner"]=="migo_owner"
        and tuple(contract["standActors"])==ACTORS and contract["inheritingRoles"]==["migo_owner"]
        and contract["membership"]==[["migo_owner","migo_migrator",False,False,True]]
        and contract["delivery"]=={"dispatch":False,"withoutExternalConfirmation":"unknown-no-resend"},
        "D6B6: неизвестный профиль, восстановление/dispatch запрещены.")
    return contract


def closed_roles(db,contract):
    check_roles(db,contract,[])
    roles=quoted_roles((*contract["offlineRoles"],*ACTORS))
    require(bootstrap(db,"D6B6 точный закрытый граф и нет подключения",f"""
        SELECT NOT EXISTS (SELECT FROM pg_authid WHERE rolname NOT IN ('migo_bootstrap',{roles})
                           AND left(rolname,3)<>'pg_')
          AND NOT EXISTS (SELECT FROM pg_authid WHERE rolname IN ({roles}) AND rolname<>'migo_owner'
                           AND (has_database_privilege(oid,'migo_stand','CONNECT,TEMP,CREATE')
                                OR pg_has_role(oid,'migo_owner','USAGE')))
          AND NOT EXISTS (SELECT FROM pg_stat_activity WHERE usename IN ({roles}));
    """,database="postgres")=="t","D6B6: лишняя роль, effective database privilege или открытый backend.")


def prepare_target(target,contract):
    roles=(*contract["offlineRoles"],*ACTORS)
    names=quoted_roles(roles)
    require(bootstrap(target,"D6B6 чистый кластер без fixture roles",f"""
        SELECT NOT EXISTS (SELECT FROM pg_roles WHERE rolname IN ({names}))
           AND NOT EXISTS (SELECT FROM pg_database WHERE datname='migo_stand');
    """,database="postgres")=="t","D6B6: целевой кластер не пуст.")
    bootstrap(target,"D6B6 offline fixture globals from v1","BEGIN;"+"".join(
        f"CREATE ROLE {role} NOLOGIN {'INHERIT' if role=='migo_owner' else 'NOINHERIT'} "
        "NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION NOBYPASSRLS;"
        for role in roles)+"GRANT migo_owner TO migo_migrator WITH ADMIN FALSE, INHERIT FALSE, SET TRUE; COMMIT;",database="postgres")
    bootstrap(target,"D6B6 fresh database without PUBLIC access","""
        CREATE DATABASE migo_stand TEMPLATE template0 OWNER migo_owner;
        REVOKE ALL ON DATABASE migo_stand,postgres,template1 FROM PUBLIC;
    """,database="postgres")
    closed_roles(target,contract)
    require(bootstrap(target,"D6B6 до restore нет пользовательской схемы", """
        SELECT ARRAY(SELECT nspname::text FROM pg_namespace
          WHERE nspname NOT IN ('pg_catalog','information_schema','pg_toast')
            AND nspname !~ '^pg_(toast_)?temp_[0-9]+$')=ARRAY['public'];
    """)=="t","D6B6: целевая предметная схема не пуста.")


def versioned_bodies(contract):
    bodies={}
    for file,signatures in contract["functionBodySources"].items():
        require(re.fullmatch(r"(?:src/migrations/)?[A-Za-z0-9-]+\.sql(?:\.in)?",file),
                "D6B6: неизвестное расположение versioned SQL.")
        path=(ROOT if file.startswith("src/migrations/") else SQL)/file
        sql=render(execute=True) if file=="enrolled-hold-availability.sql.in" else path.read_text(encoding="utf-8")
        for signature in signatures:
            name=signature.split("(")[0]
            # Сверяем хранимое тело выбранных функций с исходным versioned SQL, не только с архивом.
            found=re.findall(r"(?im)^CREATE (?:OR REPLACE )?FUNCTION "+re.escape(name)
                             +r"\([^$]+?\bAS \$\$(.*?)\$\$;",sql,re.S)
            require(len(found)==1 and signature not in bodies,"D6B6: отсутствует однозначное тело versioned routine.")
            bodies[signature]=found[0].strip()
    return bodies


def verify_catalog(db,contract,bodies,expected=None,mutation=""):
    got=json.loads(bootstrap(db,"D6B6 exact sealed catalog",
        "BEGIN; SET LOCAL search_path=pg_catalog,pg_temp; SET LOCAL TimeZone='UTC';\n"+
        mutation+"\n"+CATALOG.read_text(encoding="utf-8")+"\nROLLBACK;"))
    for key,value in (("owner",contract["databaseOwner"]),("schemas",contract["schemaOwners"]),
                      ("extensions",contract["extensions"]),("publicAccess",False),("nativeRiActive",True)):
        if got[key]!=value:
            raise ManifestMismatch(key)
    if not all(name in got["routines"] and got["routines"][name][-1].strip()==body for name,body in bodies.items()):
        raise ManifestMismatch("routine-body")
    if expected is not None:
        for key,value in expected.items():
            if got[key]!=value:
                raise ManifestMismatch(key)
    return got


def reject_drift(target,contract,bodies,expected):
    for category,change in (
        ("publicAccess","GRANT SELECT ON migo_d6b5_effect.audit_transition TO PUBLIC;"),
        ("acl","GRANT SELECT(booking_id) ON migo_d6b5_effect.outbox_event TO migo_d6b5_reader_a;"),
        ("policies","ALTER POLICY d6b5_fixture_read ON migo_d6b5_effect.outbox_event USING (true);"),
        ("columns","ALTER TABLE migo_resolver_private.route_key ALTER COLUMN provider TYPE text COLLATE \"POSIX\";"),
        ("routine-body","""
            CREATE OR REPLACE FUNCTION migo_d6b5_effect.reader_scope(t uuid,v uuid) RETURNS boolean
            LANGUAGE sql STABLE SECURITY INVOKER SET search_path=pg_catalog,pg_temp AS $$ SELECT true $$;
        """),
        ("triggers","ALTER TABLE migo_d4_confirm.receipt DISABLE TRIGGER d6b5_receipt_effects;"),
        ("nativeRiActive","""
            DO $$
            DECLARE child_insert name;
            BEGIN
                SELECT t.tgname INTO STRICT child_insert
                FROM pg_trigger t JOIN pg_constraint c ON c.oid=t.tgconstraint
                WHERE c.conrelid='migo_d4_confirm.receipt'::regclass AND c.conname='d6b5_receipt_requires_audit'
                  AND t.tgrelid=c.conrelid AND t.tgisinternal AND t.tgtype=5 AND t.tgenabled='O';
                -- Только bootstrap на своей восстановленной копии; имя RI берётся из каталога и экранируется.
                EXECUTE format('ALTER TABLE migo_d4_confirm.receipt DISABLE TRIGGER %I',child_insert);
                IF NOT EXISTS (SELECT FROM pg_constraint WHERE conname='d6b5_receipt_requires_audit'
                               AND conrelid='migo_d4_confirm.receipt'::regclass AND convalidated AND conenforced
                               AND condeferrable AND condeferred) THEN
                    RAISE check_violation USING MESSAGE='D6B6 negative invalidated FK metadata, not only native trigger';
                END IF;
            END $$;
        """),
    ):
        try:
            verify_catalog(target,contract,bodies,expected,change)
        except ManifestMismatch as err:
            require(str(err)==category,f"D6B6: чужая причина отклонения проверки {category}.")
        else:
            raise RuntimeError(f"D6B6: проверка приняла drift {category}.")
        verify_catalog(target,contract,bodies,expected)


def snapshot(db):
    names=bootstrap(db,"D6B6 selected subject relations","""
        SELECT nspname||'.'||quote_ident(relname) FROM pg_class c JOIN pg_namespace n ON n.oid=c.relnamespace
        WHERE relkind='r' AND (nspname IN ("""+",".join(f"'{n}'" for n in DATA_SCHEMAS)+""")
          OR (nspname,relname) IN (('migo_resolver_private','route_key'),
                                  ('migo_c1_read','tenant_state'),('migo_c1_read','venue_grant'))) ORDER BY 1;
    """).splitlines()
    require(names and all(re.fullmatch(r'migo_[a-z0-9_]+\.(?:[a-z0-9_]+|"__[A-Za-z]+MigrationsHistory")',n)
                          for n in names),"D6B6: неожиданное имя selected relation.")
    # Не возвращаем даже синтетические raw route key и session identifier в процесс сравнения.
    masked={"migo_resolver_private.route_key":"exact_key","migo_session_store.verified_session":"session_id"}
    queries=[]
    for n in names:
        field=masked.get(n)
        j="to_jsonb(t)" if field is None else (f"(to_jsonb(t)-'{field}') || jsonb_build_object('{field}_sha256',"
                         f"encode(sha256(convert_to(t.{field}::text,'UTF8')),'hex'))")
        queries.append(f"SELECT COALESCE(jsonb_agg(j ORDER BY j::text COLLATE \"C\"),'[]') FROM (SELECT {j} j FROM {n} t) s;")
    sql="\n".join(queries)
    rows=bootstrap(db,"D6B6 typed source or target image","BEGIN READ ONLY; SET LOCAL TimeZone='UTC';\n"+sql+"\nCOMMIT;").splitlines()
    require(len(names)==len(rows),"D6B6: неполный снимок selected rows.")
    return {name:json.loads(row) for name,row in zip(names,rows,strict=True)}


def fixture_image(before):
    scope={
        ("10000000-0000-0000-0000-000000000001",VENUE,"80000000-0000-0000-0000-000000000001","90000000-0000-0000-0000-000000000001"),
        ("10000000-0000-0000-0000-000000000001","20000000-0000-0000-0000-000000000002",
         "80000000-0000-0000-0000-000000000081","90000000-0000-0000-0000-000000000081"),
        (B,VENUE,"80000000-0000-0000-0000-000000000001","90000000-0000-0000-0000-000000000001"),
    }
    cols=("tenant_id","venue_id","booking_id","snapshot_id")
    receipts=before["migo_d4_confirm.receipt"]
    require({tuple(r[c] for c in cols) for r in receipts if r["operation"]=="promote_enrolled_hold"}==scope and
            sum(r["operation"]=="promote_enrolled_hold" for r in receipts)==3 and
            sum(r["operation"]=="confirm_booking" for r in receipts)==2,"D6B6: нет всех exact A1/A2/B receipts или ordinary baseline.")
    for name in ("audit_transition","outbox_event"):
        rows=before[f"migo_d6b5_effect.{name}"]
        require(len(rows)==3 and {tuple(r[c] for c in cols) for r in rows}==scope and all(
            (r["event_kind"],r["event_version"])==("booking.enrolled_hold_confirmed",1) for r in rows),
            "D6B6: нет exact A1/A2/B типизированных эффектов.")
    revoked={(r["tenant_id"],r["account_id"],r["admission_id"])
             for r in before["migo_session_store.membership_admission"] if r["revoked_at"] is not None}
    roots=before["migo_booking.booking"]
    require(before["migo_d6b4b_exec.pending_scope"]==[] and any(
                r["state"]=="held" and (r["tenant_id"],r["holder_account_id"],r["holder_admission_id"]) in revoked
                for r in roots if r["tenant_id"]!=B) and any(
                (r["tenant_id"],r["id"],r["current_snapshot_id"],r["state"])==(B,TARGET,SNAPSHOT,"held") for r in roots),
            "D6B6: нет фактического held после committed A revoke / нового B hold либо есть pending witness.")


def only_unrelated_effect(before,after):
    require(before.keys()==after.keys(),"D6B6: новые таблицы после команды.")
    # У root площадка зафиксирована в holder_venue_id (обычный D4 может иметь NULL).
    # Проверяем родной ключ каждой таблицы, а не подставляем venue_id/NULL для всех строк.
    changes={
        "migo_booking.booking":("id","holder_venue_id","current_snapshot_id",1),
        "migo_booking.allocation":("booking_id","venue_id","snapshot_id",2),
        "migo_d4_confirm.receipt":("booking_id","venue_id","snapshot_id",1),
        "migo_d6b5_effect.audit_transition":("booking_id","venue_id","snapshot_id",1),
        "migo_d6b5_effect.outbox_event":("booking_id","venue_id","snapshot_id",1),
    }
    require(changes.keys()<=before.keys(),"D6B6: снимок не содержит всех таблиц точной команды.")
    for table,old in before.items():
        if table not in changes:
            require(old==after[table],"D6B6: изменена независимая таблица.")
            continue
        identity,venue,snapshot_id,count=changes[table]
        new=after[table]
        require(all({identity,venue,snapshot_id,"tenant_id"}<=r.keys() for r in (*old,*new)),
                "D6B6: снимок строки не содержит колонок точного scope/snapshot.")
        def own(r):
            return (r["tenant_id"],r[venue],r[identity])==(B,VENUE,TARGET)
        selected=[r for r in new if own(r)]
        require([r for r in old if not own(r)]==[r for r in new if not own(r)] and
                len(selected)==count and all(r[snapshot_id]==SNAPSHOT for r in selected),
                "D6B6: затронут другой scope/snapshot или неверное число эффектов.")
        if table.startswith("migo_booking."):
            original=[r for r in old if own(r)]
            require(len(original)==count and all(r["state"]=="held" and r[snapshot_id]==SNAPSHOT for r in original)
                and all(r["state"]=="confirmed" for r in selected),"D6B6: нет прежней пары held → confirmed.")
        else:
            require(not any(own(r) for r in old),"D6B6: у независимого hold был старый эффект.")


def verify_interrupted_fixture_login(target,contract,login_scope):
    class FixtureAbort(Exception):
        pass

    # Настоящие временные LOGIN/CONNECT, но ни бизнес-запроса, ни широких прав.
    # Исключение проверяет закрытие scope harness, не моделирует отказ PostgreSQL.
    actor=ACTORS[0]
    try:
        with login_scope(target,(actor,)):
            check_roles(target,contract,[actor])
            require(bootstrap(target,"D6B6 временная роль resolver",f"""
                SELECT has_database_privilege('{actor}',current_database(),'CONNECT')
                   AND NOT has_database_privilege('{actor}',current_database(),'CREATE,TEMP');
            """)=="t","D6B6: не наблюдался отдельный ограниченный fixture LOGIN.")
            raise FixtureAbort
    except FixtureAbort:
        closed_roles(target,contract)
    print("Enrolled restore D6B6: intentional fixture abort released temporary LOGIN/password/CONNECT before runtime.",flush=True)


def verify_enrolled_restore(source,dotnet,probe,previous_profiles,login_scope,verify_immutable):
    contract=validate_contract()
    bodies=versioned_bodies(contract)
    # Закрываем только bootstrap smoke LOGIN на своём исходнике после всех прежних checks.
    bootstrap(source,"D6B6 seal synthetic source before dump","""
        BEGIN; ALTER ROLE migo_api NOLOGIN PASSWORD NULL; REVOKE CONNECT ON DATABASE migo_stand FROM migo_api; COMMIT;
    """)
    source_marker=cluster_marker(source)
    source_dir=source.data.stat()
    source_postmaster=bootstrap(source,"D6B6 captured original postmaster","SELECT pg_postmaster_start_time();")
    closed_roles(source,contract)
    require(previous_profiles(source),"D6B6: effective ACL исходника не совпадает с версиями D2–D6B5.")
    reference=verify_catalog(source,contract,bodies)
    before=snapshot(source)
    fixture_image(before)
    with tempfile.TemporaryDirectory(prefix="migo-stand-") as folder:
        location=Path(folder)
        target=Database(source.bin,location,source.env)
        archive=location/"enrolled.fixture.dump"
        archive_command(source,"D6B6 own custom dump","pg_dump","--format=custom","--file",archive)
        with archive.open("rb") as stream:
            require(stat.S_IMODE(archive.stat().st_mode)==0o600 and stream.read(5)==b"PGDMP",
                    "D6B6: нет закрытого custom archive.")
        target.initialize()
        with target.start():
            require(target.socket!=source.socket and target.data.stat().st_ino!=source_dir.st_ino and
                    cluster_marker(target)!=source_marker,"D6B6: нужен второй физически отдельный PG18 кластер.")
            prepare_target(target,contract)
            archive_command(target,"D6B6 own seeded dump to fresh cluster","pg_restore","--single-transaction","--exit-on-error",archive)
            closed_roles(target,contract)
            verify_catalog(target,contract,bodies,reference)
            require(previous_profiles(target),"D6B6: effective ACL восстановленной копии не совпадает с принятыми профилями.")
            reject_drift(target,contract,bodies,reference)
            print("Enrolled restore D6B6: custom dump to independent PG18; restored ownership, FORCE RLS, routine bodies, resolved collations and exact ACL before LOGIN; PUBLIC, column ACL/collation, RLS predicate, function body, recorder and disabled native RI trigger with intact FK metadata refused.",flush=True)
            require(snapshot(target)==before,"D6B6: выбранные типизированные rows восстановлены не точно.")
            fk=target.psql("migo_bootstrap","migo_stand",sql=f"""
                BEGIN;
                INSERT INTO migo_d6b5_effect.outbox_event(tenant_id,venue_id,booking_id,snapshot_id)
                  VALUES ('{B}','{VENUE}','{TARGET}','{SNAPSHOT}');
                COMMIT;
            """,timeout=8)
            sql_result(fk,"D6B6 restored outbox with no audit",expected_failure="23503")
            require("d6b5_outbox_exact_audit" in fk.stderr,"D6B6: восстановленный FK не отклонил outbox без audit.")
            verify_immutable(target)
            require(snapshot(target)==before,"D6B6: FK/immutability negative изменили business image.")
            closed_roles(target,contract)
            verify_interrupted_fixture_login(target,contract,login_scope)
            with login_scope(target,ACTORS) as passwords:
                result=subprocess.run([dotnet,probe,"--restore-enrolled-hold-effects",target.socket],
                    cwd=ROOT,env=target.env,input="\n".join([*(passwords[r] for r in ACTORS),target.owner_password])+"\n",
                    text=True,capture_output=True,timeout=19)
                lines=[l for l in result.stdout.splitlines() if l.startswith("Enrolled restore D6B6: ")]
                err=next((l for l in result.stderr.splitlines()
                          if l.startswith("Enrolled restore D6B6 runtime: ") and len(l)<=260),"нет безопасной диагностики")
                require(result.returncode==0 and len(lines)==2,f"D6B6 runtime: exit {result.returncode}: {err}")
                print("\n".join(lines),flush=True)
            closed_roles(target,contract)
            verify_catalog(target,contract,bodies,reference)
            require(previous_profiles(target),"D6B6: ACL изменились после роли.")
            only_unrelated_effect(before,snapshot(target))
            require(cluster_marker(source)==source_marker and
                bootstrap(source,"D6B6 original postmaster still running","SELECT pg_postmaster_start_time();")==source_postmaster and
                source.data.stat().st_ino==source_dir.st_ino and source.data.stat().st_dev==source_dir.st_dev,
                "D6B6: исходный физический кластер подменён.")
            closed_roles(source,contract)
            verify_catalog(source,contract,bodies,reference)
            require(previous_profiles(source) and snapshot(source)==before,"D6B6: source profile или rows изменились.")
    require(not location.exists(),"D6B6: временный архив/target не убраны.")
    print("Enrolled restore D6B6: FK and append-only checks live in restored PG18; all selected source rows and original cluster unchanged; target LOGIN/password/backend and archive removed; unknown delivery never resent.",flush=True)
