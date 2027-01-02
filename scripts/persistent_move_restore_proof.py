"""C6: логическое восстановление соединённого синтетического контура на новом PG18."""

from copy import deepcopy
import json
from pathlib import Path
import re
import secrets
import subprocess
import tempfile

from joined_routines import EXECUTABLE_SQL, executable_metadata
from probe_resolver_acl import bootstrap, require, require_stand_marker, GUARD_QUERY
from run_stand import Database, ROOT

MANIFEST = ROOT / "infra/stand/c6-restore-manifest.json"
EFFECTIVE = ROOT / "infra/stand/c6-restore-effective.sql"


def quoted_roles(names):
    # Имена в версионированном manifest, но не пропускаем динамический SQL даже из fixture.
    require(bool(names) and all(re.fullmatch(r"migo_[a-z0-9_]+", name) for name in names),
            "Недопустимое имя роли C6.")
    return ",".join(f"'{name}'" for name in names)


def cluster_marker(db):
    require_stand_marker(bootstrap(db, "маркёр C6", GUARD_QUERY, database="postgres"), db.socket.name, "migo_bootstrap")
    require(bootstrap(db, "границы C6", """
        SELECT inet_server_addr() IS NULL AND inet_client_addr() IS NULL
          AND current_setting('listen_addresses')='' AND current_setting('server_version_num')::int/10000=18;
        """, database="postgres") == "t", "C6 допускает только собственный PG18 без TCP.")
    marker = bootstrap(db, "системная метка C6", "SELECT system_identifier FROM pg_control_system();", database="postgres")
    require(marker.isdecimal(), "Не подтверждена идентичность изолированного кластера.")
    return marker


def role_sql(known):
    roles = quoted_roles(known)
    return f"""
        SELECT jsonb_build_object(
          'roles', (SELECT jsonb_object_agg(rolname, jsonb_build_array(rolcanlogin,rolinherit,rolpassword IS NOT NULL))
                    FROM pg_authid WHERE rolname IN ({roles})),
          'privileged', EXISTS (SELECT FROM pg_roles WHERE rolname IN ({roles})
                                      AND (rolsuper OR rolcreatedb OR rolcreaterole OR rolreplication OR rolbypassrls)),
          'membership', (SELECT jsonb_agg(jsonb_build_array(g.rolname,m.rolname,a.admin_option,a.inherit_option,a.set_option))
                         FROM pg_auth_members a JOIN pg_roles g ON g.oid=a.roleid JOIN pg_roles m ON m.oid=a.member
                         WHERE g.rolname IN ({roles}) OR m.rolname IN ({roles})));
        """


def check_roles(db, contract, enabled):
    known = [*contract["offlineRoles"], *contract["standActors"]]
    state = json.loads(bootstrap(db, "роли и членства C6", role_sql(known), database="postgres"))
    expect = {role: [role in enabled, role in contract["inheritingRoles"], role in enabled] for role in known}
    require(state == {"roles": expect, "privileged": False, "membership": contract["membership"]},
            "C6 не подтвердил точный граф / LOGIN / отсутствие привилегированных ролей из manifest.")


class ManifestMismatch(RuntimeError):
    # Безопасное имя проверяемой категории, без фактических ACL, паролей или данных.
    pass


def metadata_sql():
    return f"""
        WITH schemas AS (
            SELECT * FROM pg_namespace
            WHERE nspname NOT IN ('pg_catalog','information_schema','pg_toast')
              AND nspname !~ '^pg_(toast_)?temp_[0-9]+$'
        )
        SELECT jsonb_build_object(
          'owner', (SELECT pg_get_userbyid(datdba) FROM pg_database WHERE datname=current_database()),
          'schemas', (SELECT jsonb_object_agg(nspname,pg_get_userbyid(nspowner)) FROM schemas),
          'wrongOwner', EXISTS (
              SELECT FROM pg_class c JOIN schemas n ON n.oid=c.relnamespace
              WHERE c.relkind IN ('r','p','v','m','S','f') AND c.relowner<>n.nspowner
          ),
          'routineOwners', COALESCE((
              SELECT jsonb_agg(jsonb_build_array(n.nspname || '.' || p.proname || '(' ||
                         oidvectortypes(p.proargtypes) || ')',pg_get_userbyid(p.proowner)))
              FROM pg_proc p JOIN schemas n ON n.oid=p.pronamespace WHERE p.proowner<>n.nspowner
          ),'[]'),
          'rls', (SELECT jsonb_agg(n.nspname || '.' || c.relname ORDER BY n.nspname,c.relname)
                  FROM pg_class c JOIN schemas n ON n.oid=c.relnamespace
                  WHERE c.relrowsecurity AND c.relforcerowsecurity
                    AND EXISTS (SELECT FROM pg_policy WHERE polrelid=c.oid)),
          'policies', (SELECT jsonb_agg(jsonb_build_array(n.nspname || '.' || c.relname,p.polname,p.polcmd,
                           p.polpermissive,(SELECT array_agg(pg_get_userbyid(role_id) ORDER BY pg_get_userbyid(role_id))
                                           FROM unnest(p.polroles) role_id),
                           pg_get_expr(p.polqual,p.polrelid,false), pg_get_expr(p.polwithcheck,p.polrelid,false))
                           ORDER BY n.nspname,c.relname,p.polname)
                       FROM pg_policy p JOIN pg_class c ON c.oid=p.polrelid JOIN schemas n ON n.oid=c.relnamespace),
          'effectColumns', (
              SELECT jsonb_object_agg(rel, columns) FROM (
                  SELECT n.nspname || '.' || c.relname AS rel,
                         jsonb_agg(jsonb_build_array(a.attname, format_type(a.atttypid,a.atttypmod),a.attnotnull)
                                   ORDER BY a.attnum) AS columns
                  FROM pg_class c JOIN schemas n ON n.oid=c.relnamespace JOIN pg_attribute a ON a.attrelid=c.oid
                  WHERE n.nspname='migo_c7_effect' AND c.relkind='r' AND a.attnum>0 AND NOT a.attisdropped
                  GROUP BY n.nspname,c.relname
              ) effects
          ),
          'extends', (SELECT jsonb_agg(jsonb_build_array(extname,extversion) ORDER BY extname) FROM pg_extension),
          'defaults', (SELECT jsonb_agg(jsonb_build_array(COALESCE(n.nspname,'GLOBAL'),pg_get_userbyid(d.defaclrole),
                            d.defaclobjtype,pg_get_userbyid(a.grantor),
                            CASE WHEN a.grantee=0 THEN 'PUBLIC' ELSE pg_get_userbyid(a.grantee) END,
                            a.privilege_type,a.is_grantable))
                       FROM pg_default_acl d LEFT JOIN pg_namespace n ON n.oid=d.defaclnamespace
                       CROSS JOIN LATERAL aclexplode(d.defaclacl) a),
          'definers', (
              SELECT jsonb_agg(jsonb_build_array(n.nspname || '.' || p.proname || '(' || oidvectortypes(p.proargtypes) || ')',
                  pg_get_userbyid(p.proowner),p.proconfig))
              FROM pg_proc p JOIN schemas n ON n.oid=p.pronamespace
              WHERE p.prosecdef
          ),
          {EXECUTABLE_SQL});
        """


def expected_metadata(contract, *, joined=False, profiles=False):
    policies = []
    for relation in sorted(contract["rlsRelations"]):
        policy = "tenant_scope"
        members = ["migo_owner", "migo_c1_reader", "migo_c2_writer"]
        if relation.startswith("migo_catalog."):
            policy, members = "tenant_isolation", ["migo_owner", "migo_api"]
        elif relation == "migo_c1_read.booking_item":
            members = ["migo_owner"]
        elif relation == "migo_c3_receipt.move_receipt":
            policy, members = "scoped_receipt", ["migo_owner", "migo_c2_writer"]
        elif relation.startswith("migo_c7_effect."):
            policy, members = "scoped_effect", ["migo_owner", "migo_c2_writer", "migo_c7_reader"]
        variant = ("effect" if relation.startswith("migo_c7_effect.") else
                   "receipt" if relation == "migo_c3_receipt.move_receipt" else
                   "rootTenant" if relation == "migo_catalog.tenant" else "tenant")
        expression = contract["policyExpressions"][variant]
        policies.append([relation, policy, "*", True, sorted(members), expression, expression])
    expected = {
        "owner": contract["databaseOwner"], "schemas": dict(contract["schemaOwners"]), "wrongOwner": False,
        "routineOwners": [],
        "rls": sorted(contract["rlsRelations"]), "policies": policies, "extends": contract["extensions"],
        "effectColumns": contract["effectColumns"],
        "defaults": sorted(contract["defaultAcl"]), "definers": sorted(contract["securityDefiners"]),
        **executable_metadata(joined=joined, profiles=profiles),
    }
    return expected


def validate_metadata(actual, contract):
    check_metadata(actual, expected_metadata(contract))


def check_metadata(actual, expected):
    for key in ("defaults", "definers"):
        actual[key] = sorted(actual[key] or [], key=lambda row: json.dumps(row))
        expected[key] = sorted(expected[key], key=lambda row: json.dumps(row))
    for key, value in expected.items():
        if actual.get(key) != value:
            raise ManifestMismatch(key)


def expected_permissions(contract):
    mapping = {"schema": ("schema", "USAGE"), "select": ("relation", "SELECT"), "execute": ("function", "EXECUTE"),
               "columnSelect": ("column", "SELECT"), "columnUpdate": ("column", "UPDATE"), "columnInsert": ("column", "INSERT")}
    required = set()
    for actor, rules in contract["standActors"].items():
        required.add((actor, "database", contract["database"], "CONNECT"))
        for rule, objects in rules.items():
            kind, privilege = mapping[rule]
            required.update((actor, kind, obj, privilege) for obj in objects)
    return required


def verify_target_manifest(db, contract, mutation=None):
    query = EFFECTIVE.read_text(encoding="utf-8").replace("__ACTORS__", quoted_roles(contract["standActors"]))
    inspected = bootstrap(db, "закрытая сверка manifest C6", f"""
        BEGIN;
        {mutation or ""}
        {metadata_sql()}
        {query}
        ROLLBACK;
        """).splitlines()
    require(len(inspected) == 2, "Некорректный ответ проверки manifest C6.")
    validate_metadata(json.loads(inspected[0]), contract)
    effective = json.loads(inspected[1])
    if (effective["publicOrDelegation"] or
            {tuple(row) for row in effective["effective"]} != expected_permissions(contract)):
        raise ManifestMismatch("effective")


def verify_drift_rejected(db, contract):
    # Все probes откатываются до включения LOGIN. Тот же gate обязан отклонить каждый снимок.
    for category, mutation in [
        ("schemas", "CREATE SCHEMA c6_unexpected_fixture AUTHORIZATION migo_owner;"),
        ("effectColumns", "ALTER TABLE migo_c7_effect.outbox_event ADD COLUMN c7_unexpected_payload text;"),
        ("effective", "GRANT SELECT ON migo_c3_receipt.move_receipt TO PUBLIC;"),
        ("policies", "ALTER POLICY scoped_receipt ON migo_c3_receipt.move_receipt WITH CHECK (true);"),
        ("defaults", "ALTER DEFAULT PRIVILEGES FOR ROLE migo_owner IN SCHEMA migo_c1_read "
                     "GRANT SELECT ON TABLES TO migo_c2_writer;"),
        ("definers", "ALTER FUNCTION migo_resolver_gate.resolve_tenant(text,text,text,text) "
                     "SET search_path = pg_catalog, pg_temp;"),
    ]:
        try:
            verify_target_manifest(db, contract, mutation)
        except ManifestMismatch as error:
            require(str(error) == category, f"Лишний drift C6 не подтверждён: {category}.")
        else:
            raise RuntimeError(f"Закрытый C6 gate не отклонил drift {category}.")
        verify_target_manifest(db, contract)


def prepare_target(db, contract):
    actors = list(contract["standActors"])
    roles = [*contract["offlineRoles"], *actors]
    names = quoted_roles(roles)
    # На старте нет ни приложений, ни ролей из pg_dumpall: это другой пустой кластер.
    require(bootstrap(db, "отсутствующие prerequisites C6", f"""
        SELECT NOT EXISTS (SELECT FROM pg_roles WHERE rolname IN ({names}))
               AND NOT EXISTS (SELECT FROM pg_database WHERE datname='migo_stand');
        """, database="postgres") == "t", "C6 не получил пустую установку без fixture-ролей.")
    statements = ["BEGIN;"]
    statements.extend(f"CREATE ROLE {role} NOLOGIN {'INHERIT' if role in contract['inheritingRoles'] else 'NOINHERIT'} "
                      "NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION NOBYPASSRLS;" for role in roles)
    for granted, member, admin, inherit, can_set in contract["membership"]:
        require(granted in roles and member in roles, "Членство C6 ссылается на роль вне manifest.")
        statements.append(f"GRANT {granted} TO {member} WITH ADMIN {str(admin)}, INHERIT {str(inherit)}, SET {str(can_set)};")
    statements.append("COMMIT;")
    bootstrap(db, "реконструкция globals C6", "\n".join(statements), database="postgres")
    check_roles(db, contract, [])
    bootstrap(db, "пустая целевая БД C6", f"""
        CREATE DATABASE migo_stand TEMPLATE template0 OWNER {contract['databaseOwner']};
        REVOKE ALL ON DATABASE migo_stand, postgres, template1 FROM PUBLIC;
        GRANT CONNECT ON DATABASE migo_stand TO {','.join(actors)};
        """, database="postgres")
    require(bootstrap(db, "пустая предметная схема C6", """
        SELECT ARRAY(SELECT nspname::text FROM pg_namespace
                     WHERE nspname NOT IN ('pg_catalog','information_schema','pg_toast')
                       AND nspname !~ '^pg_(toast_)?temp_[0-9]+$')=ARRAY['public'];
        """) == "t", "Целевая БД C6 не пуста перед pg_restore.")


def archive_command(db, label, program, *args):
    result = subprocess.run(
        [db.bin / program, "--no-password", "--host", db.socket, "--port", "5432", "--username", "migo_bootstrap",
         "--dbname", "migo_stand", *args],
        env={**db.env, "PGPASSWORD": db.owner_password, "PGCONNECT_TIMEOUT": "2"},
        stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, timeout=30, umask=0o077,
    )
    require(result.returncode == 0, f"Не пройден этап C6: {label} (код {result.returncode}).")


def with_effect_snapshot(expected):
    # Независимое ожидаемое отображение каждого успешного receipt на одну пару audit/outbox.
    # В этом наборе лишь одна исходная квитанция C2 относится к другой карточке.
    effects = [["10000000-0000-0000-0000-000000000002", "20000000-0000-0000-0000-000000000001",
                "40000000-0000-0000-0000-000000000006", 2, "booking.item_moved", 1]]
    effects.extend([row[0], row[1], "40000000-0000-0000-0000-000000000007", row[4], "booking.item_moved", 1]
                   for row in expected["receipts"])
    require(len(effects) == expected["all_receipts"], "Ожидаемые пары переходов не согласованы с числом команд.")
    return {**expected, "audit": sorted(effects), "outbox": sorted(effects)}


def verify_joined_restore(source, dotnet, probe, snapshot, expected):
    contract = json.loads(MANIFEST.read_text(encoding="utf-8"))
    require(contract["version"] == 2 and contract["database"] == "migo_stand" and contract["postgresMajor"] == 18 and
            contract["databaseOwner"] in contract["offlineRoles"] and
            contract["activateForProbe"] == ["migo_probe_resolver", "migo_c1_reader", "migo_c2_writer"] and
            contract["inactiveSourceActors"] == ["migo_c7_reader"],
            "Неподдерживаемый manifest восстановления C6.")
    source_marker = cluster_marker(source)
    check_roles(source, contract, set(contract["standActors"]) - set(contract["inactiveSourceActors"]))
    validate_metadata(json.loads(bootstrap(source, "manifest исходного кластера C6", metadata_sql())), contract)
    with tempfile.TemporaryDirectory(prefix="migo-stand-") as folder:
        location = Path(folder)
        target = Database(source.bin, location, source.env)
        archive = location / "fixture.dump"
        archive_command(source, "pg_dump custom", "pg_dump", "--format=custom", "--file", archive)
        require(archive.stat().st_mode & 0o777 == 0o600 and archive.stat().st_size > 5,
                "Нужен закрытый непустой архив C6.")
        target.initialize()
        with target.start():
            require(target.socket != source.socket and cluster_marker(target) != source_marker,
                    "C6 требует отдельный PostgreSQL кластер.")
            prepare_target(target, contract)
            # Не пропускаем ownership и ACL из архива. Никаких globals или credentials из исходника.
            archive_command(target, "pg_restore в чистый кластер", "pg_restore", "--single-transaction",
                            "--exit-on-error", archive)
            check_roles(target, contract, [])
            verify_target_manifest(target, contract)
            verify_drift_rejected(target, contract)
            print("Persistent receipt 105-05C6: same manifest gate rejects an unexpected namespace, PUBLIC grant, "
                  "WITH CHECK drift, schema default ACL, definer search_path and unexpected effect column; all rolled back before LOGIN.", flush=True)
            require(json.loads(bootstrap(target, "точный восстановленный снимок C6", snapshot)) == with_effect_snapshot(expected),
                    "Архив не восстановил выбранные связи, ревизии и квитанции точно.")
            check_roles(target, contract, [])
            enabled = contract["activateForProbe"]
            passwords = {role: secrets.token_hex(24) for role in enabled}
            try:
                bootstrap(target, "активация только actor C6", "BEGIN;" + "".join(
                    f"ALTER ROLE {role} LOGIN PASSWORD '{passwords[role]}';" for role in enabled
                ) + "COMMIT;", database="postgres")
                check_roles(target, contract, enabled)
                result = subprocess.run(
                    [dotnet, probe, "--restore-joined-move", target.socket], cwd=ROOT, env=target.env,
                    input="\n".join([*(passwords[role] for role in enabled), target.owner_password]) + "\n",
                    text=True, capture_output=True, timeout=24,
                )
                marker = "Persistent receipt 105-05C6: restored roles and joined path"
                line = next((item for item in result.stdout.splitlines() if item.startswith(marker)), None)
                error = next((item for item in result.stderr.splitlines()
                              if item.startswith("Persistent receipt: ") and len(item) <= 190), "без безопасного сообщения")
                require(result.returncode == 0 and line is not None, f"C6 после restore не подтверждён: {error}")
                actual = deepcopy(expected)
                last = actual["bookings"][-1]
                last[2:] = ["60000000-0000-0000-0000-000000000004", 5]
                actual["receipts"].append([*last[:2], "30000000-0000-0000-0000-000000000007", last[2], 5,
                                           "move_booking_item", "fixture-restore-b", 32])
                actual["receipts"].sort(key=lambda row: (row[0], row[1], row[2], row[6]))
                actual["all_receipts"] += 1
                require(json.loads(bootstrap(target, "новый точный снимок после restore C6", snapshot)) == with_effect_snapshot(actual) and
                        json.loads(bootstrap(source, "исходник неизменён C6", snapshot)) == with_effect_snapshot(expected),
                        "Новый эффект отсутствует, продублирован или вышел за пределы восстановленного кластера.")
                print(line, flush=True)
            finally:
                bootstrap(target, "отзыв временных LOGIN C6", "BEGIN;" + "".join(
                    f"ALTER ROLE {role} NOLOGIN PASSWORD NULL;" for role in enabled
                ) + "COMMIT;", database="postgres")
                check_roles(target, contract, [])
                require(bootstrap(target, "нет сессий после C6", f"""
                    SELECT NOT EXISTS (SELECT FROM pg_stat_activity WHERE usename IN ({quoted_roles(enabled)}));
                    """, database="postgres") == "t", "После C6 сохранилась временная акторская сессия.")
            verify_target_manifest(target, contract)
            print("Persistent receipt 105-05C6: restored function bodies and triggers verified before and "
                  "after temporary access.", flush=True)
    require(not location.exists(), "Архив и временный целевой кластер C6 не удалены.")
    print("Persistent receipt 105-05C6: custom dump to fresh PostgreSQL cluster; versioned roles, ownership and effective ACL, "
          "source unchanged; temporary archive and target removed.", flush=True)
