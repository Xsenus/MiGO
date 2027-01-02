"""Independent PG18 expectations for disposable restore checks.

Pin the exact UTF-8 bytes between function delimiters in the LF checkout.
Never learn the reference from the source cluster, restore or installer at runtime.
"""

from copy import deepcopy

PATH = "pg_catalog, pg_temp"


def routine(name, digest, *, result="trigger", language="plpgsql", arguments="", stable=False,
            strict=False, definer=False, path=PATH, owner="migo_owner", outputs=()):
    params = [item.split() for item in arguments.split(", ")] if arguments else []
    return {
        "name": name, "body": digest, "language": language, "result": result, "owner": owner,
        "arguments": ", ".join(kind for _, kind in params),
        "names": [key for key, _ in (*params, *outputs)] or None, "set": bool(outputs),
        "modes": ["i"] * len(params) + ["t"] * len(outputs) if outputs else None,
        "types": [kind for _, kind in (*params, *outputs)] if outputs else None,
        "strict": strict, "volatility": "s" if stable else "v", "definer": definer,
        "config": ["search_path=" + path] if path else None, "ordinary": True,
    }


COMMON = (
    routine("migo_catalog.tenant_scope",
            "d69440da0be545ca546f64b62117ac3fa72b64b9f74a03f4083a9ea107df32f4",
            result="uuid", language="sql", stable=True),
    routine("migo_catalog.valid_iana_zone",
            "5c2fe85dbc74f61b09a2037d6db0b6bdbe83afc1fe11af06e5485b2a4098eb80",
            result="boolean", language="sql", arguments="zone_name text", stable=True, strict=True),
    routine("migo_c1_read.advance_authority_revision",
            "e3e67ec79d02aabc34a6f03b728b807331fc2f99a9e3b05af5b179ad80cad752"),
    # C2 changes this C1 function to SECURITY DEFINER.
    routine("migo_c1_read.advance_data_revision",
            "749c07aaf507a608ef6114f2b750a9a90193d1f9ac4cbd9c7ad2f33e2574fb62", definer=True),
    routine("migo_c2_gate.lock_current_tenant",
            "814fe07f05d95633f4e3d14af656c9b24282870c4ff686ab9a335fd3c444193c", result="boolean"),
    routine("migo_c2_control.revoke_current_membership",
            "2cbdd34ce6982241ac84014c2c3a03e3be67d70f376f3b406dcc5585c2455179",
            result="boolean", arguments="subject uuid", definer=True),
    routine("migo_c3_receipt.bump_booking_revision",
            "5e64059622822242594e1b0b6f80286049c53a57c2e4aa93ce6ae5332f762569"),
    routine("migo_c3_receipt.scope_uuid",
            "b550d4a73df6b77e86f7a0bcd12a0e7d39ac667112cd9e8d1bafa02743485b49",
            result="uuid", language="sql", arguments="setting_name text", stable=True),
    routine("migo_resolver_gate.resolve_tenant",
            "8d77b744a42181914f7388e257e16d25dd123c23f0ebbbecb2a9501d92c5521b",
            result="uuid", language="sql", arguments="route_kind text, provider text, environment text, exact_key text",
            stable=True, strict=True, definer=True, path="pg_catalog, migo_resolver_private, pg_temp",
            owner="migo_probe_route_owner"),
    routine("migo_resolver_gate.default_function_probe",
            "e004ebd5b5532a4b85984a62f8ad48a81aa3460c1ca07701f386135d72cdecf5",
            result="integer", language="sql", path=None, owner="migo_probe_route_owner"),
)
RECEIPT = (
    routine("migo_c3_receipt.fixture_reject_commit",
            "b3c658f6afe3292f5fd7bcb015dc881cb410733b009fd59a1c0eb2d059ceeeb6"),
)
SESSIONS = (
    routine("migo_session_store.scope_uuid",
            "e28f24bddeeb7606b0f7df217d91e4aff37955e5bfc04cd2eae363650ceb9107",
            result="uuid", language="sql", arguments="setting_name text", stable=True),
    routine("migo_session_store.one_way_revocation",
            "d33b1428bb177b270a41a6755e5ec56b4b8ed546f2956d958210687759c035d7"),
    routine("migo_d2_control.revoke_current",
            "c80d1ddda13569c9e2611cdd0bd860366a0838c274e8683b7a6b481ec9fc094e",
            result="boolean", arguments="target_kind text, subject uuid, target_id uuid", definer=True,
            owner="migo_d2_revoke_guard"),
)


# PG tgtype flags: ROW=1, BEFORE=2, INSERT=4, DELETE=8, UPDATE=16.
BEFORE_UPDATE = 1 | 2 | 16
AFTER_CHANGE = 1 | 4 | 8 | 16
AFTER_INSERT = 1 | 4
AUTHORITY = "migo_c1_read.advance_authority_revision"
DATA = "migo_c1_read.advance_data_revision"
REVOCATION = "migo_session_store.one_way_revocation"


def trigger(table, name, function, *args, events=BEFORE_UPDATE, deferred=False):
    return {
        "table": table, "name": name, "function": function, "events": events, "enabled": "O",
        "constraint": deferred, "deferrable": deferred, "deferred": deferred, "unconditional": True,
        "count": len(args), "args": b"".join(arg.encode() + b"\0" for arg in args).hex(),
    }


REVISIONS = (
    trigger("migo_c1_read.tenant_state", "tenant_revision", AUTHORITY, "enabled"),
    trigger("migo_c1_read.membership", "member_revision", AUTHORITY, "active"),
    trigger("migo_c1_read.session", "session_revision", AUTHORITY, "revoked_at", "starts_at", "expires_at"),
    trigger("migo_c1_read.venue_grant", "grant_revision", AUTHORITY, "active", "move_allowed"),
    trigger("migo_c1_read.booking", "booking_revision", DATA, events=AFTER_CHANGE),
    trigger("migo_c1_read.booking", "c3_booking_revision", "migo_c3_receipt.bump_booking_revision"),
)
REJECT = (
    trigger("migo_c3_receipt.move_receipt", "c3_fixture_reject_commit", "migo_c3_receipt.fixture_reject_commit",
            events=AFTER_INSERT, deferred=True),
)
REVOKE = (
    trigger("migo_session_store.membership_admission", "revoke_admission", REVOCATION),
    trigger("migo_session_store.verified_session", "revoke_session", REVOCATION),
)
PROFILES = (
    trigger("migo_d2_scope.client_admission", "revoke_client", REVOCATION),
    trigger("migo_d2_scope.coach_admission", "revoke_coach", REVOCATION),
    trigger("migo_d2_scope.booking_coach", "coach_revision", DATA, events=AFTER_CHANGE),
)


def inventory(functions, bindings):
    return deepcopy({
        "routines": sorted(functions, key=lambda row: row["name"]),
        "triggers": sorted(bindings, key=lambda row: (row["table"], row["name"])),
    })


def executable_metadata(*, joined=False, profiles=False):
    functions = COMMON + (SESSIONS if joined else RECEIPT)
    bindings = REVISIONS + (REVOKE if joined else REJECT) + (PROFILES if profiles else ())
    return inventory(functions, bindings)


SCHEMAS_SQL = """
        WITH schemas AS (
            SELECT * FROM pg_namespace
            WHERE nspname NOT IN ('pg_catalog','information_schema','pg_toast')
              AND nspname !~ '^pg_(toast_)?temp_[0-9]+$'
        )
"""


# Fragment of the same single metadata query, including every user schema.
# Keep arrays, so an extra overload or a duplicate cannot replace another row.
# Only SHA-256 of prosrc leaves PostgreSQL. Never call any inspected routine.
EXECUTABLE_SQL = """
          'routines', (SELECT jsonb_agg(jsonb_build_object(
              'name', format('%I.%I', n.nspname, p.proname),
              'owner', pg_get_userbyid(p.proowner),
              'body', encode(sha256(convert_to(p.prosrc, 'UTF8')), 'hex'),
              'language', l.lanname, 'result', format_type(p.prorettype, NULL),
              'arguments', oidvectortypes(p.proargtypes), 'names', p.proargnames,
              'strict', p.proisstrict, 'volatility', p.provolatile, 'definer', p.prosecdef, 'config', p.proconfig,
              'set', p.proretset, 'modes', p.proargmodes,
              'types', (SELECT jsonb_agg(format_type(a.typ, NULL) ORDER BY a.pos)
                        FROM unnest(p.proallargtypes) WITH ORDINALITY a(typ,pos)),
              'ordinary', p.prokind='f' AND NOT p.proleakproof AND p.proparallel='u'
                  AND p.provariadic=0 AND p.prosupport::oid=0 AND p.pronargdefaults=0 AND p.proargdefaults IS NULL
                  AND p.probin IS NULL AND p.prosqlbody IS NULL
              ) ORDER BY n.nspname COLLATE "C", p.proname COLLATE "C")
              FROM pg_proc p JOIN schemas n ON n.oid=p.pronamespace JOIN pg_language l ON l.oid=p.prolang
              WHERE NOT EXISTS (
                  SELECT FROM pg_depend d JOIN pg_extension e ON e.oid=d.refobjid
                  WHERE n.nspname='migo_extensions' AND e.extname='btree_gist' AND e.extversion='1.8'
                    AND e.extnamespace=n.oid AND d.refclassid='pg_extension'::regclass
                    AND d.classid='pg_proc'::regclass AND d.objid=p.oid AND d.deptype='e'
              )),
          'triggers', (SELECT jsonb_agg(jsonb_build_object(
              'table', format('%I.%I', n.nspname, c.relname), 'name', t.tgname,
              'function', format('%I.%I', f.nspname, p.proname),
              'events', t.tgtype, 'enabled', t.tgenabled, 'constraint', t.tgconstraint<>0,
              'deferrable', t.tgdeferrable, 'deferred', t.tginitdeferred,
              'unconditional', t.tgqual IS NULL AND t.tgattr::text='' AND t.tgoldtable IS NULL
                  AND t.tgnewtable IS NULL AND t.tgconstrrelid=0 AND t.tgparentid=0,
              'count', t.tgnargs, 'args', encode(t.tgargs, 'hex')
              ) ORDER BY n.nspname COLLATE "C", c.relname COLLATE "C", t.tgname COLLATE "C")
              FROM pg_trigger t JOIN pg_class c ON c.oid=t.tgrelid JOIN schemas n ON n.oid=c.relnamespace
              JOIN pg_proc p ON p.oid=t.tgfoid JOIN pg_namespace f ON f.oid=p.pronamespace
              WHERE NOT t.tgisinternal)
"""
