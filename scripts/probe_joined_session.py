"""D2: связанная D1/D2/C7 авторизация над собственным пустым PG18, без транспорта."""
import argparse
import json
import os
from pathlib import Path
import secrets
import signal
import subprocess
import tempfile

from check_catalog import MIGRATOR, SCHEDULE_READ_PROBE, apply_catalog, fixtures
from persistent_authority_proof import RESOLVER, DDL as READ_DDL, DATA as READ_DATA
from persistent_move_proof import DDL as MOVE_DDL, SEED as MOVE_DATA, RECEIPT, EFFECTS
from persistent_move_restore_proof import cluster_marker, quoted_roles
from probe_resolver_acl import bootstrap, require
from probe_session_store import apply_sessions, fixture_roles as create_session_prerequisites
from run_stand import ROOT, Database, clean_env

DDL = ROOT / "infra/stand/d2-joined-session.sql"
CONTRACT = ROOT / "infra/stand/d2-permissions-v1.json"
CLIENT_DDL = ROOT / "infra/stand/d2-client-read.sql"
CLIENT_CONTRACT = ROOT / "infra/stand/d2-client-permissions-v1.json"
CLIENT = "migo_d2_client_reader"
LOGIN = ("migo_probe_resolver", "migo_d2_reader", "migo_d2_writer", "migo_d2_revoker_a")
DEFINER = "migo_d2_revoke_guard"
ACTORS = (*LOGIN[1:], DEFINER)
LEGACY = ("migo_c1_reader", "migo_c2_writer", "migo_c2_revoker_a", "migo_c2_revoker_b", "migo_c7_reader")


def metadata(roles, *, client=False):
    # Измеряем effective access по всем пользовательским migo/public объектам, включая системные столбцы.
    # В протокол не возвращаем содержимое таблиц, ACL чужих подключений, пароли или параметры команд.
    # В у́зких D3/D6 профилях D2-схем нет; матрица прав остаётся пригодной, а D2 smoke всё равно требует true.
    sequence_rights = """
            UNION ALL
            SELECT 'SEQUENCE '||k,n.nspname||'.'||c.relname,''
            FROM pg_sequence s JOIN pg_class c ON c.oid=s.seqrelid JOIN names n ON n.oid=c.relnamespace
            CROSS JOIN unnest(ARRAY['SELECT','USAGE','UPDATE']) k
            WHERE has_sequence_privilege(r.oid,s.seqrelid,k)
    """ if client else ""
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
        'rls', (SELECT count(*)={11 if client else 10} AND bool_and(relrowsecurity AND relforcerowsecurity) FROM relations
            WHERE label IN ('migo_c1_read.tenant_state','migo_c1_read.venue_grant','migo_c1_read.venue_calendar_projection',
              'migo_c1_read.booking','migo_c3_receipt.move_receipt','migo_c7_effect.audit_transition','migo_c7_effect.outbox_event',
              'migo_session_store.membership_admission','migo_session_store.verified_session','migo_d2_scope.venue_admission'
              {",'migo_d2_scope.client_admission'" if client else ""})),
        'migoApiClosed', COALESCE(NOT has_schema_privilege('migo_api',to_regnamespace('migo_d2_scope')::oid,'USAGE,CREATE'),false)
            AND COALESCE(NOT has_schema_privilege('migo_api',to_regnamespace('migo_d2_control')::oid,'USAGE,CREATE'),false)
            AND COALESCE(NOT has_schema_privilege('migo_api',to_regnamespace('migo_session_store')::oid,'USAGE,CREATE'),false)
    );
    """


def manifest_matches(db, contract, *, drift=""):
    expected = set()
    for role, boundaries in contract["roles"].items():
        for permission in ("usage", "execute"):
            expected.update((role, permission.upper(), name, "") for name in boundaries.get(permission, []))
        for permission in ("select", "insert", "update"):
            for name, columns in boundaries.get(permission, {}).items():
                expected.update((role, permission.upper(), name, column) for column in columns.split())
    client = CLIENT in contract["roles"]
    actors = (*ACTORS, CLIENT) if client else ACTORS
    query = metadata(quoted_roles(actors), client=client)
    actual = json.loads(bootstrap(db, "effective D2 manifest", f"BEGIN; {drift} {query} ROLLBACK;"))
    definition = contract["definer"]
    rights = {tuple(row) for row in actual.pop("rights")}
    return rights == expected and actual == {
        "actors": {role: True for role in actors}, "databaseOwner": contract["databaseOwner"], "owners": True,
        "memberships": False, "rls": True, "migoApiClosed": True,
        "definer": [[definition["name"],definition["owner"],["search_path="+definition["search_path"]],True,False]],
    }


def setup(db, *, client=False):
    # D4–D6 используют только базовый профиль. Роль чтения клиента открывается исключительно в D2.
    actors = (*ACTORS, CLIENT) if client else ACTORS
    bootstrap(db, "исходный resolver A", RESOLVER.read_text(encoding="utf-8"))
    bootstrap(db, "только закрытые роли D2 и prerequisites", "".join(
        f"CREATE ROLE {role} NOLOGIN NOINHERIT NOSUPERUSER NOBYPASSRLS NOCREATEDB NOCREATEROLE NOREPLICATION;"
        for role in (*actors,*LEGACY)
    ), database="postgres")
    artifacts = (READ_DDL, READ_DATA, MOVE_DDL, MOVE_DATA, RECEIPT, EFFECTS, DDL)
    if client:
        artifacts += (CLIENT_DDL,)
    bootstrap(db, "fixture D2 без рабочих ACL", """
          BEGIN; SET LOCAL ROLE migo_owner;
        """ + "\n".join(path.read_text(encoding="utf-8") for path in artifacts) + f"""
          RESET ROLE;
          ALTER FUNCTION migo_d2_control.revoke_current(text,uuid,uuid) OWNER TO {DEFINER};
          GRANT USAGE ON SCHEMA migo_d2_control TO migo_d2_revoker_a;
          GRANT EXECUTE ON FUNCTION migo_d2_control.revoke_current(text,uuid,uuid) TO migo_d2_revoker_a;
          COMMIT;
        """)


# Дочерний процесс подтверждает этапы по одному разу в указанном порядке.
# Неизвестную строку не копируем в журнал даже при отказе.
D2_EVIDENCE = (
    ("revoke-first", "Joined session D2: A1/A2/B and no legacy fallback, latest PostgreSQL snapshot denies "
                     "read/replay/reconcile/new Move after committed admission revoke; observed PostgreSQL advisory ordering."),
    ("venue-calendar", "Joined session D2: venue calendar pages, scoped cursors, invalid projection, "
                       "concurrent disable and 256-row limit verified."),
    ("calendar-window", "Joined session D2: calendar overlap before limit, window-bound cursors "
                        "and 256/257 in-window candidates verified."),
    ("calendar-history", "Joined session D2: 10000 historical bookings, two current rows and scoped window index verified."),
    ("client-own", "Joined session D2: client-only RLS, own card and pages, binding revoke and reissue verified."),
    ("write-first", "Joined session D2: fresh incarnation requires new scoped venue membership, no ABA; "
                    "write-first observed before session revoke, exact A1/A2/B snapshots and reused clean backend."),
    ("post-write-expiry", "Joined session D2: EF, receipt, audit and outbox share one real pending PID/XID; "
                          "PostgreSQL expiry before final authority rolls all back, then authorized commit produces a single effect set."),
)


def verified_evidence(stdout):
    by_line = {line: phase for phase, line in D2_EVIDENCE}
    phases = []
    for line in stdout.splitlines():
        if "Joined session D2:" not in line:
            continue
        phase = by_line.get(line)
        require(phase is not None, "D2: unrecognized evidence line.")
        require(phase not in phases, f"D2: duplicate evidence phase: {phase}.")
        phases.append(phase)

    expected = [phase for phase, _ in D2_EVIDENCE]
    missing = [phase for phase in expected if phase not in phases]
    require(not missing, "D2: missing evidence phase: " + ", ".join(missing) + ".")
    require(phases == expected, "D2: evidence phases out of order.")
    return [line for _, line in D2_EVIDENCE]


def run_proof(db, dotnet):
    logins = (*LOGIN, CLIENT)
    identities = quoted_roles(logins)
    passwords = [secrets.token_hex(24) for _ in logins]
    try:
        bootstrap(db, "одноразовые LOGIN только после сверки", "BEGIN;" + "".join(
            f"ALTER ROLE {role} LOGIN PASSWORD '{password}'; GRANT CONNECT ON DATABASE migo_stand TO {role};"
            for role,password in zip(logins,passwords,strict=True)) + "COMMIT;")
        result = subprocess.run([dotnet, SCHEDULE_READ_PROBE, "--joined-durable-session", db.socket], cwd=ROOT, env=db.env,
                                input="\n".join([*passwords, db.owner_password])+"\n",
                                text=True, capture_output=True, timeout=26)
        diagnostic = next((line for line in result.stderr.splitlines() if line.startswith("Joined session: ")
                           and len(line)<=230), "без безопасного сообщения")
        require(result.returncode == 0, f"D2 не подтверждён (код {result.returncode}): {diagnostic}")
        print("\n".join(verified_evidence(result.stdout)), flush=True)
    finally:
        bootstrap(db, "закрытие временных D2 LOGIN", "BEGIN;" + "".join(
            f"ALTER ROLE {role} NOLOGIN PASSWORD NULL; REVOKE CONNECT ON DATABASE migo_stand FROM {role};"
            for role in logins) + "COMMIT;")
        require(bootstrap(db, "роль, пароль, CONNECT и физические сессии закрыты", f"""
            SELECT NOT EXISTS (SELECT FROM pg_authid WHERE rolname IN ({identities})
                AND (rolcanlogin OR rolpassword IS NOT NULL OR has_database_privilege(oid,'migo_stand','CONNECT')))
               AND NOT EXISTS (SELECT FROM pg_stat_activity WHERE usename IN ({identities}));
        """) == "t", "LOGIN или физическая сессия D2 осталась.")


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
        contract = json.loads(CONTRACT.read_text(encoding="utf-8"))
        require(contract["version"] == 1 and contract["standOnly"] and contract["postgresMajor"] == 18
                and set(contract["roles"]) == set(ACTORS), "Неизвестный D2 manifest.")
        client = json.loads(CLIENT_CONTRACT.read_text(encoding="utf-8"))
        require(client["version"] == 1 and client["standOnly"] and client["postgresMajor"] == 18
                and set(client["roles"]) == {CLIENT}, "Неизвестный D2 client manifest.")
        contract["roles"].update(client["roles"])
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
                setup(db, client=True)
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
                require(manifest_matches(db, contract), "Лишний grant остался после rollback.")
                print("Joined session D2: exact actor/definer and client manifests v1; excess grants rejected before LOGIN.",
                      flush=True)
                run_proof(db, args.dotnet)
                require(manifest_matches(db, contract), "D2 fixture ACL изменились после сценария.")
        require(not location.exists(), "Временный D2 кластер не удалён.")
        print("Joined session D2: temporary logins, backends and disposable cluster removed.", flush=True)
    except KeyboardInterrupt:
        raise SystemExit(130) from None
    except (OSError,RuntimeError,ValueError,subprocess.SubprocessError) as error:
        raise SystemExit(str(error)) from None


if __name__ == "__main__":
    main()
