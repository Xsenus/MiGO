"""D2: связанная D1/D2/C7 авторизация над собственным пустым PG18, без транспорта."""
import argparse
from contextlib import contextmanager
import json
import os
from pathlib import Path
import secrets
import signal
import subprocess
import tempfile

from check_catalog import A, A1, A2, B_ONLY, COURT, COURT2, MIGRATOR, SCHEDULE_READ_PROBE, apply_catalog, fixtures, owner_sql
from persistent_authority_proof import RESOLVER, DDL as READ_DDL, DATA as READ_DATA
from persistent_move_proof import DDL as MOVE_DDL, SEED as MOVE_DATA, RECEIPT, EFFECTS
from persistent_move_restore_proof import cluster_marker, quoted_roles
from probe_resolver_acl import bootstrap, require
from joined_access_contract import verify_joined_contract as check_joined
from joined_restore import restore_joined, restore_profiles
from probe_session_store import apply_sessions, fixture_roles as create_session_prerequisites
from run_stand import ROOT, Database, clean_env

DDL = ROOT / "infra/stand/d2-joined-session.sql"
CONTRACT = ROOT / "infra/stand/d2-permissions-v1.json"
CLIENT_DDL = ROOT / "infra/stand/d2-client-read.sql"
CLIENT_CONTRACT = ROOT / "infra/stand/d2-client-permissions-v1.json"
CLIENT = "migo_d2_client_reader"
COACH_DDL = ROOT / "infra/stand/d2-coach-read.sql"
COACH_CONTRACT = ROOT / "infra/stand/d2-coach-permissions-v1.json"
COACH_READER = "migo_d2_coach_reader"
PROFILE_ROLES = (CLIENT, COACH_READER)
LOGIN = ("migo_probe_resolver", "migo_d2_reader", "migo_d2_writer", "migo_d2_revoker_a")
DEFINER = "migo_d2_revoke_guard"
ACTORS = (*LOGIN[1:], DEFINER)
LEGACY = ("migo_c1_reader", "migo_c2_writer", "migo_c2_revoker_a", "migo_c2_revoker_b", "migo_c7_reader")


def metadata(roles, *, profiles=False):
    # Измеряем effective access по всем пользовательским migo/public объектам, включая системные столбцы.
    # В протокол не возвращаем содержимое таблиц, ACL чужих подключений, пароли или параметры команд.
    # В у́зких D3/D6 профилях D2-схем нет; матрица прав остаётся пригодной, а D2 smoke всё равно требует true.
    sequence_rights = """
            UNION ALL
            SELECT 'SEQUENCE '||k,n.nspname||'.'||c.relname,''
            FROM pg_sequence s JOIN pg_class c ON c.oid=s.seqrelid JOIN names n ON n.oid=c.relnamespace
            CROSS JOIN unnest(ARRAY['SELECT','USAGE','UPDATE']) k
            WHERE has_sequence_privilege(r.oid,s.seqrelid,k)
    """ if profiles else ""
    profile_tables = (",'migo_d2_scope.client_admission','migo_d2_scope.coach_admission','migo_d2_scope.booking_coach'"
                      if profiles else "")
    return f"""
    WITH names AS (SELECT oid,nspname FROM pg_namespace WHERE left(nspname,5)='migo_' OR nspname='public'),
    relations AS (SELECT c.oid,n.nspname||'.'||c.relname AS label,c.relowner,c.relrowsecurity,c.relforcerowsecurity
                  FROM pg_class c JOIN names n ON n.oid=c.relnamespace WHERE c.relkind IN ('r','p','v','m','f')),
    routines AS (
        SELECT p.oid,n.nspname||'.'||p.proname||'('||replace(pg_catalog.oidvectortypes(p.proargtypes),' ','')||')' AS label,
               p.proowner,p.prosecdef,p.proconfig,p.proacl
        FROM pg_proc p JOIN names n ON n.oid=p.pronamespace),
    effective AS (
        SELECT r.rolname,
               p.permission,p.name,p.column_name
        FROM pg_roles r CROSS JOIN LATERAL (
            -- text, не тип name: иначе UNION урезает длинную identity signature routine до 63 байт.
            SELECT k AS permission,n.nspname::text AS name,''::text AS column_name FROM names n
            CROSS JOIN unnest(ARRAY['USAGE','CREATE','USAGE WITH GRANT OPTION','CREATE WITH GRANT OPTION']) k
            WHERE has_schema_privilege(r.oid,n.oid,k)
            UNION ALL
            SELECT 'EXECUTE',f.label,'' FROM routines f WHERE has_function_privilege(r.oid,f.oid,'EXECUTE')
            UNION ALL
            SELECT 'GRANT EXECUTE',f.label,'' FROM routines f
            WHERE f.proowner<>r.oid AND has_function_privilege(r.oid,f.oid,'EXECUTE WITH GRANT OPTION')
            UNION ALL
            SELECT 'TABLE '||k,c.label,'' FROM relations c
            CROSS JOIN unnest(ARRAY['SELECT','INSERT','UPDATE','DELETE','TRUNCATE','REFERENCES','TRIGGER','MAINTAIN',
                'SELECT WITH GRANT OPTION','INSERT WITH GRANT OPTION','UPDATE WITH GRANT OPTION']) k
            WHERE has_table_privilege(r.oid,c.oid,k)
            UNION ALL
            SELECT k,c.label,a.attname::text FROM relations c JOIN pg_attribute a ON a.attrelid=c.oid
            CROSS JOIN unnest(ARRAY['SELECT','INSERT','UPDATE','REFERENCES',
                'SELECT WITH GRANT OPTION','INSERT WITH GRANT OPTION','UPDATE WITH GRANT OPTION']) k
            WHERE a.attnum<>0 AND NOT a.attisdropped AND has_column_privilege(r.oid,c.oid,a.attnum,k)
            {sequence_rights}
        ) p WHERE r.rolname IN ({roles}))
    SELECT jsonb_build_object(
        'rights',COALESCE((SELECT jsonb_agg(jsonb_build_array(rolname,permission,name,column_name)) FROM effective),'[]'),
        'actors',(SELECT jsonb_object_agg(rolname,
            NOT (rolsuper OR rolbypassrls OR rolcanlogin OR rolcreatedb OR rolcreaterole OR rolreplication OR rolinherit)
            AND rolpassword IS NULL AND NOT has_database_privilege(oid,'migo_stand','CONNECT,TEMP,CREATE'))
            FROM pg_authid WHERE rolname IN ({roles})),
        'memberships', EXISTS (SELECT FROM pg_auth_members x JOIN pg_roles r ON r.oid=x.roleid OR r.oid=x.member
                             WHERE r.rolname IN ({roles})),
        'databaseOwner', (SELECT pg_get_userbyid(datdba) FROM pg_database WHERE datname=current_database()),
        'owners', (SELECT count(*)=0 FROM relations c JOIN pg_roles r ON r.oid=c.relowner WHERE r.rolname IN ({roles})),
        'definer', (SELECT jsonb_agg(jsonb_build_array(f.label,pg_get_userbyid(f.proowner),f.proconfig,f.prosecdef,
                        EXISTS (SELECT FROM aclexplode(COALESCE(f.proacl,acldefault('f',f.proowner))) a WHERE a.grantee=0)))
                    FROM routines f WHERE left(f.label,16)='migo_d2_control.'),
        'rls', (SELECT count(*)={13 if profiles else 10} AND bool_and(relrowsecurity AND relforcerowsecurity) FROM relations
            WHERE label IN ('migo_c1_read.tenant_state','migo_c1_read.venue_grant','migo_c1_read.venue_calendar_projection',
              'migo_c1_read.booking','migo_c3_receipt.move_receipt','migo_c7_effect.audit_transition','migo_c7_effect.outbox_event',
              'migo_session_store.membership_admission','migo_session_store.verified_session','migo_d2_scope.venue_admission'
              {profile_tables})),
        'migoApiClosed', COALESCE(NOT has_schema_privilege('migo_api',to_regnamespace('migo_d2_scope')::oid,'USAGE,CREATE'),false)
            AND COALESCE(NOT has_schema_privilege('migo_api',to_regnamespace('migo_d2_control')::oid,'USAGE,CREATE'),false)
            AND COALESCE(NOT has_schema_privilege('migo_api',to_regnamespace('migo_session_store')::oid,'USAGE,CREATE'),false)
    );
    """


def manifest_matches(db, contract, *, drift=""):
    profiles = any(role in contract["roles"] for role in PROFILE_ROLES)
    actors = (*ACTORS, *PROFILE_ROLES) if profiles else ACTORS
    query = metadata(quoted_roles(actors), profiles=profiles)
    actual = json.loads(bootstrap(db, "effective D2 manifest", f"BEGIN; {drift} {query} ROLLBACK;"))
    return valid_d2(actual, contract)


def valid_d2(actual, contract):
    expected = set()
    for role, boundaries in contract["roles"].items():
        for permission in ("usage", "execute"):
            expected.update((role, permission.upper(), name, "") for name in boundaries.get(permission, []))
        for permission in ("select", "insert", "update"):
            for name, columns in boundaries.get(permission, {}).items():
                expected.update((role, permission.upper(), name, column) for column in columns.split())
    actors = (*ACTORS, *PROFILE_ROLES) if any(role in contract["roles"] for role in PROFILE_ROLES) else ACTORS
    definition = contract["definer"]
    actual = dict(actual)
    rights = {tuple(row) for row in actual.pop("rights")}
    return rights == expected and actual == {
        "actors": {role: True for role in actors}, "databaseOwner": contract["databaseOwner"], "owners": True,
        "memberships": False, "rls": True, "migoApiClosed": True,
        "definer": [[definition["name"],definition["owner"],["search_path="+definition["search_path"]],True,False]],
    }


def verify_joined_contract(db, contract, *, negative=False, restored=False):
    check_joined(db, contract, metadata(quoted_roles(ACTORS)), valid_d2, negative=negative, restored=restored)


def setup(db, *, profiles=False):
    # D4–D6 используют базовый профиль. Роли клиента и тренера открываются исключительно в D2.
    actors = (*ACTORS, *PROFILE_ROLES) if profiles else ACTORS
    bootstrap(db, "исходный resolver A", RESOLVER.read_text(encoding="utf-8"))
    bootstrap(db, "только закрытые роли D2 и prerequisites", "".join(
        f"CREATE ROLE {role} NOLOGIN NOINHERIT NOSUPERUSER NOBYPASSRLS NOCREATEDB NOCREATEROLE NOREPLICATION;"
        for role in (*actors,*LEGACY)
    ), database="postgres")
    artifacts = (READ_DDL, READ_DATA, MOVE_DDL, MOVE_DATA, RECEIPT, EFFECTS, DDL)
    if profiles:
        artifacts += (CLIENT_DDL, COACH_DDL)
    bootstrap(db, "fixture D2 без рабочих ACL", """
          BEGIN; SET LOCAL ROLE migo_owner;
        """ + "\n".join(path.read_text(encoding="utf-8") for path in artifacts) + f"""
          RESET ROLE;
          ALTER FUNCTION migo_d2_control.revoke_current(text,uuid,uuid) OWNER TO {DEFINER};
          GRANT USAGE ON SCHEMA migo_d2_control TO migo_d2_revoker_a;
          GRANT EXECUTE ON FUNCTION migo_d2_control.revoke_current(text,uuid,uuid) TO migo_d2_revoker_a;
          COMMIT;
        """)


def check_coach_links(db):
    # Один тренер в A1 и A2. Без занятия A2 отказ можно было бы ошибочно объяснить отсутствием строки.
    require(owner_sql(db, "назначения тренера на двух площадках A", """
        SELECT count(*)=2 AND count(DISTINCT venue_id)=2 FROM migo_d2_scope.booking_coach
        WHERE id='40000000-0000-0000-0000-000000000001' AND coach_id='30000000-0000-0000-0000-000000000003';
    """, tenant=A) == "t", "Не подтверждены исходные занятия тренера A1/A2.")
    for resource in (COURT, B_ONLY):
        owner_sql(db, "корт или ресурс из B вместо тренера A1", f"""
            INSERT INTO migo_d2_scope.booking_coach(tenant_id,venue_id,id,coach_id)
            VALUES ('{A}','{A1}','40000000-0000-0000-0000-000000000006','{resource}');
        """, tenant=A, rejected="23503")
    for kind, rejected in (("DEFAULT", "23503"), ("'court'", "23514")):
        owner_sql(db, "нельзя выдать тренерский допуск на корт A2 или изменить его тип", f"""
            INSERT INTO migo_d2_scope.coach_admission(tenant_id,account_id,admission_id,venue_id,coach_id,kind)
            VALUES ('{A}','30000000-0000-0000-0000-000000000010','70000000-0000-0000-0000-000000000010',
                    '{A2}','{COURT2}',{kind});
        """, tenant=A, rejected=rejected)


# Дочерний процесс подтверждает этапы по одному разу в указанном порядке.
# Неизвестную строку не копируем в журнал даже при отказе.
D2_EVIDENCE = (
    ("scope-binding", "Joined session D2: reader and writer reject tenant changes; SQL error, savepoints, clean A to B pool reuse, cancellation and retry on a new backend verified."),
    ("revoke-first", "Joined session D2: A1/A2/B and no legacy fallback, latest PostgreSQL snapshot denies "
                     "read/replay/reconcile/new Move after committed admission revoke; observed PostgreSQL advisory ordering."),
    ("write-first", "Joined session D2: fresh incarnation requires new scoped venue membership, no ABA; "
                    "write-first observed before session revoke, exact A1/A2/B snapshots and reused clean backend."),
    ("post-write-expiry", "Joined session D2: EF, receipt, audit and outbox share one real pending PID/XID; "
                          "PostgreSQL expiry before final authority rolls all back, then authorized commit produces a single effect set."),
    ("live-read", "Joined session D2: live A reads A1 only, lost Move denies receipt and new commands, wrong subject and venue denied, B still authorized."),
)


PROFILE_EVIDENCE = (
    *D2_EVIDENCE[:2],
    ("venue-calendar", "Joined session D2: venue calendar pages, scoped cursors, invalid projection, "
                       "concurrent disable and 256-row limit verified."),
    ("calendar-window", "Joined session D2: calendar overlap before limit, window-bound cursors "
                        "and 256/257 in-window candidates verified."),
    ("calendar-history", "Joined session D2: 10000 historical bookings, two current rows and scoped window index verified."),
    ("client-own", "Joined session D2: client-only RLS, own card and pages, binding revoke and reissue verified."),
    ("coach-own", "Joined session D2: coach-only RLS, venue schedule, reassignment and concurrent revoke verified."),
    ("coach-plans", "Joined session D2: coach card, list and window avoid 1024 unrelated lessons in custom and generic plans."),
    ("coach-parallel", "Joined session D2: three simultaneous coach reads, dense 256/257 window, isolated revoke and clean reused backends verified."),
    *D2_EVIDENCE[2:],
)


RESTORED_EVIDENCE = (
    ("restored", "Joined session D2: restored A rejects old and renewed sessions, B reconciles and replays its own receipt, no EF update, clean pooled readers and writers."),
    ("restored-read", "Joined session D2: restored live A reads A1 only, cannot move or reconcile, unchanged A2 and independent B."),
)


def verified_evidence(stdout, *, restored=False, profiles=False):
    require(not (profiles and restored), "Неизвестный режим D2.")
    required = RESTORED_EVIDENCE if restored else PROFILE_EVIDENCE if profiles else D2_EVIDENCE
    by_line = {line: phase for phase, line in required}
    phases = []
    for line in stdout.splitlines():
        if "Joined session D2:" not in line:
            continue
        phase = by_line.get(line)
        require(phase is not None, "D2: unrecognized evidence line.")
        require(phase not in phases, f"D2: duplicate evidence phase: {phase}.")
        phases.append(phase)

    expected = [phase for phase, _ in required]
    missing = [phase for phase in expected if phase not in phases]
    require(not missing, "D2: missing evidence phase: " + ", ".join(missing) + ".")
    require(phases == expected, "D2: evidence phases out of order.")
    return [line for _, line in required]


def run_proof(db, dotnet, *, restored=False, profiles=False):
    require(not (profiles and restored), "Неизвестный режим D2.")
    logins = ("migo_probe_resolver", "migo_d2_reader", "migo_d2_writer") if restored else LOGIN
    mode = "--joined-restored-session" if restored else "--joined-durable-session"
    if profiles:
        logins = (*LOGIN, *PROFILE_ROLES)
        mode = "--joined-profile-session"
    with temporary_logins(db, logins) as passwords:
        result = subprocess.run([dotnet, SCHEDULE_READ_PROBE, mode, db.socket], cwd=ROOT, env=db.env,
                                input="\n".join([*passwords, db.owner_password])+"\n",
                                text=True, capture_output=True, timeout=26)
        diagnostic = next((line for line in result.stderr.splitlines() if line.startswith("Joined session: ")
                           and len(line)<=230), "без безопасного сообщения")
        require(result.returncode == 0, f"D2 не подтверждён (код {result.returncode}): {diagnostic}")
        print("\n".join(verified_evidence(result.stdout, restored=restored, profiles=profiles)), flush=True)


@contextmanager
def temporary_logins(db, logins):
    identities = quoted_roles(logins)
    passwords = [secrets.token_hex(24) for _ in logins]
    try:
        bootstrap(db, "одноразовые LOGIN только после сверки", "BEGIN;" + "".join(
            f"ALTER ROLE {role} LOGIN PASSWORD '{password}'; GRANT CONNECT ON DATABASE migo_stand TO {role};"
            for role,password in zip(logins,passwords,strict=True)) + "COMMIT;")
        yield passwords
    finally:
        bootstrap(db, "закрытие временных D2 LOGIN", "BEGIN;" + "".join(
            f"ALTER ROLE {role} NOLOGIN PASSWORD NULL; REVOKE CONNECT ON DATABASE migo_stand FROM {role};"
            for role in logins) + "COMMIT;")
        require(bootstrap(db, "роль, пароль, CONNECT и физические сессии закрыты", f"""
            SELECT NOT EXISTS (SELECT FROM pg_authid WHERE rolname IN ({identities})
                AND (rolcanlogin OR rolpassword IS NOT NULL OR has_database_privilege(oid,'migo_stand','CONNECT')))
               AND NOT EXISTS (SELECT FROM pg_stat_activity WHERE usename IN ({identities}));
        """) == "t", "LOGIN или физическая сессия D2 осталась.")


PROFILE_COPY_EVIDENCE = (
    "Joined session D2: restored client reads A1 and B1 at distinct times after reissue, A2 and mismatched contexts denied.",
    "Joined session D2: restored coach reads A1 only, A2 and both revoked B1 grants denied.",
    "Joined session D2: both B1 coach sessions remain current around denial, no visible grants, assignments or bookings.",
    "Joined session D2: restored client A1/B1/A1 and coach A1/A1 verified 20 half-open 1 us windows, 10 matching and 10 empty.",
    "Joined session D2: restored profile pools remain distinct and clean after A to B to A reuse.",
)


def read_restored_profiles(db, dotnet):
    # The restored copy is already verified. Only these three read-only roles get a temporary login.
    with temporary_logins(db, ("migo_probe_resolver", CLIENT, COACH_READER)) as passwords:
        result = subprocess.run([dotnet, SCHEDULE_READ_PROBE, "--joined-restored-profiles", db.socket],
                                cwd=ROOT, env=db.env, input="\n".join(passwords) + "\n",
                                text=True, capture_output=True, timeout=26)
        if result.returncode:
            stage = next((name for name in ("connections", "client", "client-window", "coach", "coach-window", "coach-scope", "cleanup")
                          if result.stderr.strip() == f"D2 restored profile failure: {name}"), "child")
            raise RuntimeError(f"D2 restored profiles failed at {stage}.")
        require(tuple(result.stdout.splitlines()) == PROFILE_COPY_EVIDENCE and not result.stderr,
                "Invalid D2 restored profile evidence.")
    print("\n".join(PROFILE_COPY_EVIDENCE), flush=True)


def exercise(db, contract, dotnet):
    setup(db)
    verify_joined_contract(db, contract, negative=True)
    print("Joined session D2: roles, grants, policies and migrations verified before LOGIN.", flush=True)
    run_proof(db, dotnet)
    verify_joined_contract(db, contract)
    print("Joined session D2: same contract after revocation and connection shutdown.", flush=True)
    restore_joined(db, contract, dotnet, verify_joined_contract, run_proof)


def exercise_profiles(db, contract, dotnet):
    setup(db, profiles=True)
    check_coach_links(db)
    d2_sql = metadata(quoted_roles((*ACTORS, *PROFILE_ROLES)), profiles=True)

    def verify(cluster, *, restored=False, negative=False):
        check_joined(cluster, contract, d2_sql, valid_d2, negative=negative,
                     restored=restored, profiles=True)

    verify(db, negative=True)
    require(manifest_matches(db, contract), "Effective grants/owner/RLS D2 не совпали с manifest v1.")
    require(not manifest_matches(db, contract, drift="""
        GRANT SELECT (account_id) ON migo_c1_read.session TO migo_d2_writer;
    """), "Manifest D2 не выявил избыточный legacy grant.")
    require(not manifest_matches(db, contract, drift="""
        GRANT SELECT (move_allowed) ON migo_c1_read.venue_grant TO migo_d2_client_reader;
    """), "Manifest D2 не выявил избыточный доступ клиента к правам администратора.")
    require(not manifest_matches(db, contract, drift="""
        GRANT USAGE ON SEQUENCE migo_d2_scope.client_admission_grant_id_seq TO migo_d2_client_reader;
    """), "Manifest D2 не выявил лишнее право клиента на последовательность.")
    require(not manifest_matches(db, contract, drift="""
        GRANT SELECT (client_id) ON migo_c1_read.booking TO migo_d2_coach_reader;
    """), "Manifest D2 не выявил доступ тренера к ID клиента.")
    require(manifest_matches(db, contract), "Лишний grant остался после rollback.")
    print("Joined session D2: actor, client and coach manifests v1 and coach FKs verified before LOGIN.",
          flush=True)
    run_proof(db, dotnet, profiles=True)
    require(manifest_matches(db, contract), "Права профилей изменились после закрытия входа.")
    verify(db)
    restore_profiles(db, contract, verify, lambda target: read_restored_profiles(target, dotnet))


def run_stand_case(args, *, profiles):
    # The base and profile branches each own a source and an independent restore target.
    contract = json.loads(CONTRACT.read_text(encoding="utf-8"))
    require(contract["version"] == 1 and contract["standOnly"] and contract["postgresMajor"] == 18
            and set(contract["roles"]) == set(ACTORS), "Неизвестный D2 manifest.")
    if profiles:
        for role, path in ((CLIENT, CLIENT_CONTRACT), (COACH_READER, COACH_CONTRACT)):
            profile = json.loads(path.read_text(encoding="utf-8"))
            require(profile["version"] == 1 and profile["standOnly"] and profile["postgresMajor"] == 18
                    and set(profile["roles"]) == {role}, f"Неизвестный D2 manifest для {role}.")
            contract["roles"].update(profile["roles"])
    with tempfile.TemporaryDirectory(prefix="migo-stand-") as folder:
        location = Path(folder)
        db = Database(args.pg_bin.resolve(), location, clean_env())
        db.initialize()
        with db.start():
            cluster_marker(db)
            db.bootstrap()
            db.migrate(args.dotnet, MIGRATOR, prove_failure=False)
            apply_catalog(db, args.dotnet)
            fixtures(db)
            create_session_prerequisites(db)
            apply_sessions(db, args.dotnet)
            if profiles:
                exercise_profiles(db, contract, args.dotnet)
            else:
                exercise(db, contract, args.dotnet)
    require(not location.exists(), "Временный D2 кластер не удалён.")
    print("Joined session D2: temporary logins, backends and disposable cluster removed.", flush=True)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--pg-bin", type=Path, default=Path("/usr/lib/postgresql/18/bin"))
    parser.add_argument("--dotnet", default="dotnet")
    args = parser.parse_args()
    if (os.name != "posix" or os.uname().sysname != "Linux" or os.geteuid() == 0 or
            not MIGRATOR.is_file() or not SCHEDULE_READ_PROBE.is_file()):
        parser.error("Нужны непривилегированный Linux, PG18 и Release мигратора/пробы.")
    def interrupted(_signal, _frame):
        raise KeyboardInterrupt

    signal.signal(signal.SIGTERM, interrupted)
    try:
        run_stand_case(args, profiles=False)
        run_stand_case(args, profiles=True)
    except KeyboardInterrupt:
        raise SystemExit(130) from None
    except (OSError,RuntimeError,ValueError,subprocess.SubprocessError) as error:
        raise SystemExit(str(error)) from None


if __name__ == "__main__":
    main()
