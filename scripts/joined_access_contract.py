"""Stand D2 only. Attest C6, the session store and the joined roles in one database snapshot."""

import json

import persistent_move_restore_proof as c6
from check_catalog import CATALOG_ID
from probe_resolver_acl import bootstrap, require
from probe_session_store import MIGRATION, READER, REVOKER
from run_stand import BASELINE_ID

# The separate D1 revocation fixture is intentionally not installed in the joined D2 profile.
SESSION_READ = {
    "schema": ["migo_session_store"],
    "execute": ["migo_session_store.scope_uuid(text)"],
    "columnSelect": [
        "migo_session_store.membership_admission." + name
        for name in "tenant_id account_id admission_id admitted_at revoked_at".split()
    ] + [
        "migo_session_store.verified_session." + name
        for name in "tenant_id session_id account_id admission_id starts_at expires_at revoked_at".split()
    ],
}

HISTORY = """
    SELECT jsonb_build_object(
        'tables', (SELECT jsonb_agg(relname ORDER BY relname COLLATE "C")
                   FROM pg_class WHERE relnamespace='migo_meta'::regnamespace AND relkind IN ('r','p','v','m','f')),
        'baseline', (SELECT jsonb_agg("MigrationId") FROM migo_meta."__EFMigrationsHistory"),
        'catalog', (SELECT jsonb_agg("MigrationId") FROM migo_meta."__CatalogMigrationsHistory"),
        'sessions', (SELECT jsonb_agg("MigrationId") FROM migo_meta."__SessionStoreMigrationsHistory")
    );
"""
VERSIONS = {
    "tables": ["__CatalogMigrationsHistory", "__EFMigrationsHistory", "__SessionStoreMigrationsHistory"],
    "baseline": [BASELINE_ID], "catalog": [CATALOG_ID], "sessions": [MIGRATION],
}


# Expected pg_get_expr(..., false) on PG18. Keep these separate from the SQL installed
# by the fixture. Even the first comparison, before LOGIN, must use the full conditions.
PROFILE_TABLES = ("migo_d2_scope.client_admission", "migo_d2_scope.coach_admission",
                  "migo_d2_scope.booking_coach")


def profile_predicates():
    tenant = "(tenant_id = migo_catalog.tenant_scope())"
    subject = "(account_id = migo_session_store.scope_uuid('migo.session_subject_id'::text))"
    session = "(session_id = migo_session_store.scope_uuid('migo.d2_session_id'::text))"
    admission = (
        f"({tenant} AND {subject} AND (revoked_at IS NULL) AND "
        "((tenant_id, account_id, admission_id) IN ( SELECT s.tenant_id,\n    s.account_id,\n    s.admission_id\n"
        "   FROM ((migo_session_store.verified_session s\n"
        "     JOIN migo_session_store.membership_admission m USING (tenant_id, account_id, admission_id))\n"
        "     JOIN migo_c1_read.tenant_state t USING (tenant_id))\n"
        "  WHERE (t.enabled AND (m.revoked_at IS NULL) AND (s.revoked_at IS NULL) AND (m.admitted_at <= s.starts_at)"
        " AND (s.starts_at <= statement_timestamp()) AND (statement_timestamp() < s.expires_at)))))"
    )
    common = {
        "migo_session_store.verified_session": f"({tenant} AND {subject} AND {session})",
        "migo_session_store.membership_admission": f"({tenant} AND {subject})",
        "migo_c1_read.tenant_state": tenant,
    }
    client = {
        **common, "migo_d2_scope.client_admission": admission,
        "migo_c1_read.venue_calendar_projection": (
            f"({tenant} AND ((tenant_id, venue_id) IN ( SELECT c.tenant_id,\n"
            "    c.venue_id\n   FROM migo_d2_scope.client_admission c)))"),
        "migo_c1_read.booking": (
            f"({tenant} AND ((tenant_id, venue_id, client_id) IN ( SELECT c.tenant_id,\n"
            "    c.venue_id,\n    c.client_id\n   FROM migo_d2_scope.client_admission c)))"),
    }
    coach = {
        **common, "migo_d2_scope.coach_admission": admission,
        "migo_c1_read.venue_calendar_projection": (
            f"({tenant} AND ((tenant_id, venue_id) IN ( SELECT coach_admission.tenant_id,\n"
            "    coach_admission.venue_id\n   FROM migo_d2_scope.coach_admission)))"),
        "migo_d2_scope.booking_coach": (
            f"({tenant} AND ((tenant_id, venue_id, coach_id) IN ( SELECT coach_admission.tenant_id,\n"
            "    coach_admission.venue_id,\n    coach_admission.coach_id\n   FROM migo_d2_scope.coach_admission)))"),
        "migo_c1_read.booking": (
            f"({tenant} AND ( SELECT true\n   FROM migo_d2_scope.booking_coach c\n"
            "  WHERE ((c.tenant_id = booking.tenant_id) AND (c.venue_id = booking.venue_id) AND (c.id = booking.id))))"),
    }
    return sorted(
        [table, "d2_" + profile, "r", True, ["migo_d2_" + profile + "_reader"], condition, None]
        for profile, rules in (("client", client), ("coach", coach))
        for table, condition in rules.items()
    )


def joined_metadata(base, contract, *, profiles=False):
    """C6 plus the exact D1/D2 policies and the sole function with a separate owner."""
    result = c6.expected_metadata(base, joined=True, profiles=profiles)
    result["schemas"].update(dict.fromkeys(
        ("migo_session_store", "migo_d2_scope", "migo_d2_control"), base["databaseOwner"]))
    guard = contract["definer"]
    signature = guard["name"].replace(",", ", ")
    result["routineOwners"] = [[signature, guard["owner"]]]
    result["definers"].append([signature, guard["owner"], ["search_path=" + guard["search_path"]]])
    expr = base["policyExpressions"]
    tenant = expr["tenant"]
    subject = "(account_id = migo_session_store.scope_uuid('migo.session_subject_id'::text))"
    session = "(tenant_id = migo_session_store.scope_uuid('migo.tenant_id'::text))"
    revoke = f"((tenant_id = '10000000-0000-0000-0000-000000000001'::uuid) AND {tenant})"
    writers = ["migo_d2_writer"]
    readers = ["migo_d2_reader", *writers]

    def policy(table, name, roles, condition, command="*"):
        result["policies"].append([table, name, command, True, roles, condition,
                                   None if command == "r" else condition])

    venue = "migo_d2_scope.venue_admission"
    policy(venue, "owner_tenant", ["migo_owner"], tenant)
    for table in (venue, "migo_session_store.membership_admission", "migo_session_store.verified_session"):
        result["rls"].append(table)
        policy(table, "d2_subject", readers, f"({tenant} AND {subject})", "r")
        if table != venue:
            policy(table, "owner_tenant", ["migo_owner"], session)
            policy(table, "reader_scope", [READER], f"({session} AND {subject})", "r")
            policy(table, "d2_revoke_a", [guard["owner"]], revoke)
    for table in ("tenant_state", "venue_grant", "venue_calendar_projection"):
        policy("migo_c1_read." + table, "d2_tenant", readers, tenant, "r")
    policy("migo_c1_read.booking", "d2_tenant_read", readers, tenant, "r")
    policy("migo_c1_read.booking", "d2_tenant_write", writers, tenant, "w")
    policy("migo_c3_receipt.move_receipt", "d2_receipt", writers, expr["receipt"])
    for table in ("audit_transition", "outbox_event"):
        policy("migo_c7_effect." + table, "d2_effect", writers, expr["effect"])
    if profiles:
        result["rls"].extend(PROFILE_TABLES)
        for table in PROFILE_TABLES:
            policy(table, "owner_tenant", ["migo_owner"], tenant)
        result["policies"].extend(profile_predicates())
    result["rls"].sort()
    result["policies"].sort()
    return result


# Each mutation runs only inside a rolled-back bootstrap transaction in the disposable cluster.
# Reject a different failure category too. A SQL error or missing result never passes a negative control.
CONTROLS = (
    ("routines", "CREATE OR REPLACE FUNCTION migo_resolver_gate.default_function_probe() "
                 "RETURNS integer LANGUAGE sql AS 'SELECT 2';"),
    ("triggers", "ALTER TABLE migo_session_store.verified_session ENABLE ALWAYS TRIGGER revoke_session;"),
    ("D2", "GRANT SELECT (account_id) ON migo_c1_read.session TO migo_d2_writer;"),
    ("effective", "GRANT SELECT (account_id) ON migo_session_store.verified_session TO migo_probe_resolver;"),
    ("effective", "GRANT USAGE ON SCHEMA migo_session_store TO migo_c2_writer;"),
    ("effective", "GRANT UPDATE (revoked_at) ON migo_session_store.verified_session TO migo_session_probe_revoker;"),
    ("effective", "GRANT SELECT ON migo_meta.\"__CatalogMigrationsHistory\" TO migo_api;"),
    ("roles", "GRANT migo_c2_writer TO migo_probe_resolver WITH INHERIT FALSE, SET TRUE;"),
    ("policies", "ALTER POLICY d2_subject ON migo_session_store.verified_session USING (true);"),
    ("history", 'DELETE FROM migo_meta."__SessionStoreMigrationsHistory";'),
    ("history", 'UPDATE migo_meta."__CatalogMigrationsHistory" SET "MigrationId"=\'unexpected\';'),
    ("history", 'CREATE TABLE migo_meta.unexpected_history(id int); ALTER TABLE migo_meta.unexpected_history OWNER TO migo_owner;'),
)


PROFILE_CONTROLS = (
    ("triggers", "ALTER TABLE migo_d2_scope.coach_admission ENABLE ALWAYS TRIGGER revoke_coach;"),
    ("policies", "ALTER POLICY d2_client ON migo_c1_read.booking USING (true);"),
    ("policies", "ALTER POLICY d2_coach ON migo_d2_scope.booking_coach USING (true);"),
    ("policies", "ALTER POLICY d2_client ON migo_session_store.verified_session "
                 "USING (tenant_id=migo_catalog.tenant_scope() "
                 "AND account_id=migo_session_store.scope_uuid('migo.session_subject_id'));"),
    ("policies", "ALTER POLICY d2_coach ON migo_c1_read.booking USING (tenant_id=migo_catalog.tenant_scope());"),
)


def verify_joined_contract(db, contract, d2_sql, valid_d2, *, negative, restored=False, profiles=False):
    require(not (negative and restored), "D2 negative controls are source-only.")
    base = json.loads(c6.MANIFEST.read_text(encoding="utf-8"))
    require(base["version"] == 2 and base["database"] == "migo_stand"
            and base["postgresMajor"] == contract["postgresMajor"] == 18, "Unsupported joined stand manifest.")
    actors = {**base["standActors"], READER: SESSION_READ, REVOKER: {}}
    known = [*base["offlineRoles"], *actors, *contract["roles"]]
    active = set() if restored else {"migo_api"}
    expected_roles = {
        "roles": {name: [name in active, name in base["inheritingRoles"], name in active] for name in known},
        "privileged": False, "membership": base["membership"],
    }
    # C6 assumes temporary LOGIN for restored actors. D2 has only the catalog API connected at rest.
    permissions = c6.expected_permissions({**base, "standActors": actors})
    expected_acl = {p for p in permissions if p[1] != "database" or p[0] == "migo_api"}
    effective = c6.EFFECTIVE.read_text(encoding="utf-8").replace(
        "__ACTORS__", c6.quoted_roles([*actors, "migo_migrator"]))
    expected_objects = joined_metadata(base, contract, profiles=profiles)

    def verify(mutation=""):
        rows = bootstrap(db, "D2 joined contract", f"""
            BEGIN ISOLATION LEVEL REPEATABLE READ;
            {mutation}
            {HISTORY}
            {c6.role_sql(known)}
            {d2_sql}
            {effective}
            {c6.metadata_sql()}
            ROLLBACK;
        """).splitlines()
        require(len(rows) == 5, "Incomplete joined stand metadata.")
        history, roles, d2, acl, objects = map(json.loads, rows)
        if history != VERSIONS:
            raise c6.ManifestMismatch("history")
        if roles != expected_roles:
            raise c6.ManifestMismatch("roles")
        if not valid_d2(d2, contract):
            raise c6.ManifestMismatch("D2")
        if acl["publicOrDelegation"] or {tuple(row) for row in acl["effective"]} != expected_acl:
            raise c6.ManifestMismatch("effective")
        c6.check_metadata(objects, expected_objects)

    verify()
    if negative:
        controls = PROFILE_CONTROLS if profiles else CONTROLS
        for category, mutation in controls:
            try:
                verify(mutation)
            except c6.ManifestMismatch as error:
                require(error.args == (category,), "Unexpected joined stand mismatch category.")
            else:
                raise RuntimeError(f"Joined stand accepted drift: {category}.")
        verify()
        print(f"Joined session D2: {len(controls)} negative controls rejected and rolled back.", flush=True)
    if restored:
        print(f"Joined session D2: restored {len(expected_objects['routines'])} function bodies and "
              f"{len(expected_objects['triggers'])} trigger bindings verified.", flush=True)
