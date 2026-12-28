"""D2 recovery in an independent disposable PG18 after revocation and committed Move effects."""

from contextlib import contextmanager
import json
from pathlib import Path
import tempfile

import persistent_move_restore_proof as c6
from joined_access_contract import PROFILE_TABLES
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


PROFILE_SEQUENCES = (
    "migo_d2_scope.client_admission_grant_id_seq", "migo_d2_scope.coach_admission_grant_id_seq",
)


def verify_profile_history(rows):
    """The two copies can agree even if the seed lost a revocation before the dump."""
    def key(kind, n):
        return f"{kind}0000000-0000-0000-0000-{n:012d}"

    client, coach, assignments = PROFILE_TABLES
    failure = "Unexpected D2 profile history."
    for table in PROFILE_TABLES:
        require(len(rows[table]) == 3 and all(isinstance(row, dict) for row in rows[table]), failure)

    # Grant IDs come from different identity sequences. Rejected fixture inserts can leave gaps.
    def history(table, column, sequence):
        result = {}
        numbers = set()
        for row in rows[table]:
            number = row.get("grant_id")
            require(type(number) is int and 0 < number <= rows[sequence][0] and number not in numbers, failure)
            numbers.add(number)
            require("revoked_at" in row and (row["revoked_at"] is None or
                    (isinstance(row["revoked_at"], str) and row["revoked_at"])), failure)
            if table == coach:
                require(row.get("kind") == "coach", failure)
            fields = ("tenant_id", "venue_id", "account_id", "admission_id", column)
            require(all(isinstance(row.get(field), str) for field in fields), failure)
            identity = (*[row[field] for field in fields], row["revoked_at"] is not None)
            require(identity not in result, failure)
            result[identity] = number
        return result

    def binding(tenant, account, profile, revoked):
        return key(1, tenant), key(2, 1), key(3, account), key(7, account), key(3, profile), revoked

    clients = history(client, "client_id", PROFILE_SEQUENCES[0])
    old, new = binding(1, 9, 6, True), binding(1, 9, 6, False)
    require(set(clients) == {old, new, binding(2, 9, 6, False)} and clients[old] < clients[new], failure)
    coaches = history(coach, "coach_id", PROFILE_SEQUENCES[1])
    require(set(coaches) == {binding(1, 10, 3, False), binding(2, 10, 3, True), binding(2, 11, 4, True)}, failure)

    # Same lesson ID in A1, A2 and B1. Losing access never removes the scheduled lesson.
    expected = [{"tenant_id": key(1, tenant), "venue_id": key(2, venue), "id": key(4, 1),
                 "coach_id": key(3, 3), "kind": "coach"} for tenant, venue in ((1, 1), (1, 2), (2, 1))]
    require(all(row in rows[assignments] for row in expected), failure)


def snapshot(db, *, profiles=False):
    tables = TABLES + PROFILE_TABLES + PROFILE_SEQUENCES if profiles else TABLES

    def field(name):
        # The sequence WAL counter is local to each cluster. Its next logical value must match.
        if name in PROFILE_SEQUENCES:
            return f"'{name}', (SELECT jsonb_build_array(last_value,is_called) FROM {name})"
        return f"'{name}', (SELECT jsonb_agg(to_jsonb(row_data) ORDER BY to_jsonb(row_data)) FROM {name} row_data)"

    fields = ",\n".join(map(field, tables))
    rows = json.loads(bootstrap(db, "D2 durable snapshot", f"SELECT jsonb_build_object({fields});"))
    require(isinstance(rows, dict) and set(rows) == set(tables)
            and all(isinstance(value, list) and value for value in rows.values()),
            "Incomplete D2 recovery snapshot.")
    if profiles:
        for name in PROFILE_SEQUENCES:
            state = rows[name]
            require(len(state) == 2 and type(state[0]) is int and state[0] > 0 and state[1] is True,
                    "Incomplete D2 profile sequence.")
        verify_profile_history(rows)
    return rows


def target_roles(base, contract):
    # Reuse the C6 empty-cluster creation path. Only the API has CONNECT at rest.
    # All roles, including the API, are NOLOGIN with no password on the recovered copy.
    extra = [name for name in base["standActors"] if name != "migo_api"]
    offline = [*base["offlineRoles"], *extra, READER, REVOKER, *contract["roles"]]
    require(len(offline) == len(set(offline)) and "migo_api" not in offline,
            "Repeated D2 restoration role.")
    return {**base, "offlineRoles": offline, "standActors": {"migo_api": base["standActors"]["migo_api"]}}


def verify_copy(db, expected, *, profiles=False):
    # Ordinary Python equality conflates booleans with the integers 0 and 1.
    actual = snapshot(db, profiles=profiles)
    require(json.dumps(actual, sort_keys=True) == json.dumps(expected, sort_keys=True),
            "D2 recovery changed a session, grant, booking or effect.")


@contextmanager
def restored_copy(source, contract):
    marker = c6.cluster_marker(source)
    roles = target_roles(json.loads(c6.MANIFEST.read_text(encoding="utf-8")), contract)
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
            yield target
    require(not root.exists(), "D2 archive or target cluster was left behind.")


def restore_joined(source, contract, dotnet, verify_contract, run_proof):
    expected = snapshot(source)
    with restored_copy(source, contract) as target:
        verify_contract(target, contract, restored=True)
        verify_copy(target, expected)
        run_proof(target, dotnet, restored=True)
        verify_contract(target, contract, restored=True)
        verify_copy(target, expected)
        verify_copy(source, expected)
    print("Joined recovery: PG18 archive restored, roles closed, sessions, grants and effects unchanged, copy removed.",
          flush=True)


def restore_profiles(source, contract, verify, read_profiles):
    """Verify the cold copy first, read with three temporary roles and verify closure."""
    expected = snapshot(source, profiles=True)
    with restored_copy(source, contract) as target:
        verify(target, restored=True)
        verify_copy(target, expected, profiles=True)
        try:
            read_profiles(target)
        finally:
            # Even a failed read must leave roles closed and persistent data intact.
            verify(target, restored=True)
            verify_copy(target, expected, profiles=True)
        verify(source, restored=False)
        verify_copy(source, expected, profiles=True)
    print("Joined profile recovery: client and coach bindings, assignments, sequences and policies "
          "preserved after read-only requests. Logins closed and separate PG18 copy removed.", flush=True)
