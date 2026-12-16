"""C6: логическое восстановление соединённого синтетического контура на новом PG18."""

from copy import deepcopy
import json
from pathlib import Path
import re
import secrets
import subprocess
import tempfile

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


def check_roles(db, contract, enabled):
    known = [*contract["offlineRoles"], *contract["standActors"]]
    roles = quoted_roles(known)
    raw = bootstrap(db, "роли и членства C6", f"""
        SELECT jsonb_build_object(
          'roles', (SELECT jsonb_object_agg(rolname, jsonb_build_array(rolcanlogin,rolinherit,rolpassword IS NOT NULL))
                    FROM pg_authid WHERE rolname IN ({roles})),
          'privileged', EXISTS (SELECT FROM pg_roles WHERE rolname IN ({roles})
                                      AND (rolsuper OR rolcreatedb OR rolcreaterole OR rolreplication OR rolbypassrls)),
          'membership', (SELECT jsonb_agg(jsonb_build_array(g.rolname,m.rolname,a.admin_option,a.inherit_option,a.set_option))
                         FROM pg_auth_members a JOIN pg_roles g ON g.oid=a.roleid JOIN pg_roles m ON m.oid=a.member
                         WHERE g.rolname IN ({roles}) OR m.rolname IN ({roles})));
        """, database="postgres")
    state = json.loads(raw)
    expect = {role: [role in enabled, role in contract["inheritingRoles"], role in enabled] for role in known}
    require(state == {"roles": expect, "privileged": False, "membership": contract["membership"]},
            "C6 не подтвердил точный граф / LOGIN / отсутствие привилегированных ролей из manifest.")


def database_metadata(db, contract):
    raw = bootstrap(db, "owners/RLS/extensions C6", """
        WITH schemas AS (SELECT * FROM pg_namespace WHERE left(nspname,5)='migo_')
        SELECT jsonb_build_object(
          'owner', (SELECT pg_get_userbyid(datdba) FROM pg_database WHERE datname=current_database()),
          'schemas', (SELECT jsonb_object_agg(nspname,pg_get_userbyid(nspowner)) FROM schemas),
          'wrongOwner', EXISTS (
              SELECT FROM pg_class c JOIN schemas n ON n.oid=c.relnamespace
              WHERE c.relkind IN ('r','p','v','m','S','f') AND c.relowner<>n.nspowner
          ) OR EXISTS (SELECT FROM pg_proc p JOIN schemas n ON n.oid=p.pronamespace WHERE p.proowner<>n.nspowner),
          'rls', (SELECT jsonb_agg(n.nspname || '.' || c.relname ORDER BY n.nspname,c.relname)
                  FROM pg_class c JOIN schemas n ON n.oid=c.relnamespace
                  WHERE c.relrowsecurity AND c.relforcerowsecurity
                    AND EXISTS (SELECT FROM pg_policy WHERE polrelid=c.oid)),
          'policies', (SELECT jsonb_agg(jsonb_build_array(n.nspname || '.' || c.relname,p.polname,p.polcmd,
                           p.polpermissive,(SELECT array_agg(pg_get_userbyid(role_id) ORDER BY pg_get_userbyid(role_id))
                                           FROM unnest(p.polroles) role_id)) ORDER BY n.nspname,c.relname,p.polname)
                       FROM pg_policy p JOIN pg_class c ON c.oid=p.polrelid JOIN schemas n ON n.oid=c.relnamespace),
          'extends', (SELECT jsonb_agg(jsonb_build_array(extname,extversion) ORDER BY extname) FROM pg_extension),
          'defaults', (SELECT jsonb_agg(jsonb_build_array(pg_get_userbyid(d.defaclrole),d.defaclobjtype)
                            ORDER BY pg_get_userbyid(d.defaclrole),d.defaclobjtype)
                       FROM pg_default_acl d
                       WHERE d.defaclnamespace=0 AND d.defaclrole IN (SELECT nspowner FROM schemas)
                         AND NOT EXISTS (SELECT FROM aclexplode(d.defaclacl) p WHERE p.grantee=0 OR p.is_grantable)
          ),
          'definers', (
              SELECT count(*)=3 AND bool_and(p.prosecdef AND p.proconfig = CASE WHEN n.nspname='migo_resolver_gate'
                  THEN ARRAY['search_path=pg_catalog, migo_resolver_private, pg_temp']
                  ELSE ARRAY['search_path=pg_catalog, pg_temp'] END)
              FROM pg_proc p JOIN schemas n ON n.oid=p.pronamespace
              WHERE (n.nspname,p.proname) IN (
                  ('migo_resolver_gate','resolve_tenant'),('migo_c2_control','revoke_current_membership'),
                  ('migo_c1_read','advance_data_revision')
              )
          ));
        """)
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
        policies.append([relation, policy, "*", True, sorted(members)])
    expected = {
        "owner": contract["databaseOwner"], "schemas": contract["schemaOwners"], "wrongOwner": False,
        "rls": sorted(contract["rlsRelations"]), "policies": policies, "extends": contract["extensions"],
        "defaults": sorted(contract["globalClosedDefaults"]), "definers": True,
    }
    actual = json.loads(raw)
    # Печатаем только имя категории, не фактическое содержимое и не полномочия.
    for key, value in expected.items():
        require(actual.get(key) == value, f"C6 metadata manifest не совпал: {key}.")


def expected_permissions(contract):
    mapping = {"schema": ("schema", "USAGE"), "select": ("relation", "SELECT"), "execute": ("function", "EXECUTE"),
               "columnUpdate": ("column", "UPDATE"), "columnInsert": ("column", "INSERT")}
    required = set()
    for actor, rules in contract["standActors"].items():
        required.add((actor, "database", contract["database"], "CONNECT"))
        for rule, objects in rules.items():
            kind, privilege = mapping[rule]
            required.update((actor, kind, obj, privilege) for obj in objects)
    return required


def assert_effective(db, contract):
    query = EFFECTIVE.read_text(encoding="utf-8").replace("__ACTORS__", quoted_roles(contract["standActors"]))
    expected = expected_permissions(contract)
    first = json.loads(bootstrap(db, "точная ACL C6", query))
    require(not first["publicOrDelegation"] and {tuple(row) for row in first["effective"]} == expected,
            "C6 не подтвердил точную effective ACL из manifest.")
    # Сверхгрант проверяется только внутри отдельной откатываемой транзакции; логины ещё выключены.
    negative = json.loads(bootstrap(db, "отрицательный ACL C6", f"""
        BEGIN;
        GRANT SELECT ON migo_c3_receipt.move_receipt TO PUBLIC;
        {query}
        ROLLBACK;
        """))
    require(negative["publicOrDelegation"] and {tuple(row) for row in negative["effective"]} > expected,
            "Проверка C6 пропустила лишнее право PUBLIC.")
    require(json.loads(bootstrap(db, "откат отрицательной ACL C6", query)) == first,
            "Отрицательная ACL-проба изменила закрытый контур.")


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
        SELECT NOT EXISTS (SELECT FROM pg_namespace WHERE left(nspname,5)='migo_');
        """) == "t", "Целевая БД C6 не пуста перед pg_restore.")


def archive_command(db, label, program, *args):
    result = subprocess.run(
        [db.bin / program, "--no-password", "--host", db.socket, "--port", "5432", "--username", "migo_bootstrap",
         "--dbname", "migo_stand", *args],
        env={**db.env, "PGPASSWORD": db.owner_password, "PGCONNECT_TIMEOUT": "2"},
        stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, timeout=30, umask=0o077,
    )
    require(result.returncode == 0, f"Не пройден этап C6: {label} (код {result.returncode}).")


def verify_joined_restore(source, dotnet, probe, snapshot, expected):
    contract = json.loads(MANIFEST.read_text(encoding="utf-8"))
    require(contract["version"] == 1 and contract["database"] == "migo_stand" and contract["postgresMajor"] == 18 and
            contract["databaseOwner"] in contract["offlineRoles"] and
            contract["activateForProbe"] == ["migo_probe_resolver", "migo_c1_reader", "migo_c2_writer"],
            "Неподдерживаемый manifest восстановления C6.")
    source_marker = cluster_marker(source)
    check_roles(source, contract, [*contract["standActors"]])
    database_metadata(source, contract)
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
            database_metadata(target, contract)
            assert_effective(target, contract)
            require(json.loads(bootstrap(target, "точный восстановленный снимок C6", snapshot)) == expected,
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
                require(json.loads(bootstrap(target, "новый точный снимок после restore C6", snapshot)) == actual and
                        json.loads(bootstrap(source, "исходник неизменён C6", snapshot)) == expected,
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
    require(not location.exists(), "Архив и временный целевой кластер C6 не удалены.")
    print("Persistent receipt 105-05C6: custom dump to fresh PostgreSQL cluster; versioned roles, ownership and effective ACL, "
          "source unchanged; temporary archive and target removed.", flush=True)
