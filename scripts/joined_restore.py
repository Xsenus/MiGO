"""D2 recovery in an independent disposable PG18 after revocation and committed Move effects."""

import json
from pathlib import Path
import tempfile

import persistent_move_restore_proof as c6
from probe_resolver_acl import bootstrap, require
from probe_session_store import READER, REVOKER
from run_stand import Database


# Bounded synthetic fixtures only. Compare full records in process, never log the payloads.
TABLES = (
    "migo_session_store.membership_admission", "migo_session_store.verified_session",
    "migo_d2_scope.venue_admission", "migo_c1_read.venue_grant", "migo_c1_read.tenant_state",
    "migo_c1_read.booking", "migo_c1_read.booking_item", "migo_c1_read.venue_calendar_projection",
    "migo_c3_receipt.move_receipt", "migo_c7_effect.audit_transition", "migo_c7_effect.outbox_event",
)


def snapshot(db):
    fields = ",\n".join(
        f"'{name}', (SELECT jsonb_agg(to_jsonb(row_data) ORDER BY to_jsonb(row_data)) FROM {name} row_data)"
        for name in TABLES)
    rows = json.loads(bootstrap(db, "D2 durable snapshot", f"SELECT jsonb_build_object({fields});"))
    require(isinstance(rows, dict) and set(rows) == set(TABLES)
            and all(isinstance(value, list) and value for value in rows.values()),
            "Incomplete D2 recovery snapshot.")
    return rows


def target_roles(base, contract):
    # Reuse the C6 empty-cluster creation path. Only the API has CONNECT at rest.
    # All roles, including the API, are NOLOGIN with no password on the recovered copy.
    extra = [name for name in base["standActors"] if name != "migo_api"]
    offline = [*base["offlineRoles"], *extra, READER, REVOKER, *contract["roles"]]
    require(len(offline) == len(set(offline)) and "migo_api" not in offline,
            "Repeated D2 restoration role.")
    return {**base, "offlineRoles": offline, "standActors": {"migo_api": base["standActors"]["migo_api"]}}


def verify_copy(db, expected):
    require(snapshot(db) == expected, "D2 recovery changed a session, grant, booking or effect.")


def restore_joined(source, contract, dotnet, verify_contract, run_proof):
    marker = c6.cluster_marker(source)
    roles = target_roles(json.loads(c6.MANIFEST.read_text(encoding="utf-8")), contract)
    expected = snapshot(source)
    with tempfile.TemporaryDirectory(prefix="migo-stand-") as directory:
        root = Path(directory)
        target = Database(source.bin, root, source.env)
        archive = root / "joined.dump"
        c6.archive_command(source, "D2 custom dump", "pg_dump", "--format=custom", "--file", archive)
        require(archive.stat().st_mode & 0o777 == 0o600 and archive.stat().st_size > 5,
                "Invalid D2 archive.")
        target.initialize()
        with target.start():
            require(target.socket != source.socket and c6.cluster_marker(target) != marker,
                    "D2 restoration requires a distinct cluster and socket.")
            c6.prepare_target(target, roles)
            c6.archive_command(target, "D2 restore", "pg_restore", "--single-transaction", "--exit-on-error", archive)
            verify_contract(target, contract, restored=True)
            verify_copy(target, expected)
            run_proof(target, dotnet, restored=True)
            verify_contract(target, contract, restored=True)
            verify_copy(target, expected)
            verify_copy(source, expected)
    require(not root.exists(), "D2 archive or target cluster was left behind.")
    print("Joined recovery: PG18 archive restored, roles closed, sessions, grants and effects unchanged, copy removed.",
          flush=True)
