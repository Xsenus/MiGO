"""Offline checks for the D2 profile copy. Native recovery is part of the Linux D2 probe."""

from contextlib import nullcontext
from copy import deepcopy
import json
import unittest
from unittest.mock import call, Mock, patch

import joined_access_contract as access
import joined_restore as restore
import persistent_move_restore_proof as c6
import probe_joined_session as joined


def profiles():
    contract = json.loads(joined.CONTRACT.read_text(encoding="utf-8"))
    for path in (joined.CLIENT_CONTRACT, joined.COACH_CONTRACT):
        contract["roles"].update(json.loads(path.read_text(encoding="utf-8"))["roles"])
    return contract


def profile_metadata():
    base = json.loads(c6.MANIFEST.read_text(encoding="utf-8"))
    return access.joined_metadata(base, profiles(), profiles=True)


def key(kind, n):
    return f"{kind}0000000-0000-0000-0000-{n:012d}"


def snapshot():
    def grant(tenant, account, profile, number, revoked=False):
        target = {"client_id": key(3, profile)} if account == 9 else {"coach_id": key(3, profile), "kind": "coach"}
        return {"tenant_id": key(1, tenant), "venue_id": key(2, 1), "account_id": key(3, account),
                "admission_id": key(7, account), "grant_id": number,
                "revoked_at": "2030-01-02T09:00:00+00:00" if revoked else None, **target}

    client, coach, assignments = access.PROFILE_TABLES
    return {**{k: [{"row": 1}] for k in restore.TABLES},
            client: [grant(1, 9, 6, 1, True), grant(2, 9, 6, 2), grant(1, 9, 6, 3)],
            coach: [grant(1, 10, 3, 1), grant(2, 10, 3, 2, True), grant(2, 11, 4, 5, True)],
            assignments: [{"tenant_id": key(1, t), "venue_id": key(2, v), "coach_id": key(3, 3),
                           "kind": "coach", "id": key(4, 1)} for t, v in ((1, 1), (1, 2), (2, 1))],
            restore.PROFILE_SEQUENCES[0]: [3, True], restore.PROFILE_SEQUENCES[1]: [5, True]}


class ProfileRestoreTests(unittest.TestCase):
    def test_profile_copy_keeps_all_roles_offline(self):
        base = json.loads(c6.MANIFEST.read_text(encoding="utf-8"))
        roles = restore.target_roles(base, profiles())
        self.assertEqual(["migo_api"], list(roles["standActors"]))
        for role in (*joined.LOGIN, *joined.PROFILE_ROLES):
            self.assertEqual(1, roles["offlineRoles"].count(role))

    def test_all_thirteen_distinct_read_policies_and_three_owner_policies(self):
        rows = access.profile_predicates()
        common = {"migo_c1_read.tenant_state", "migo_c1_read.booking", "migo_c1_read.venue_calendar_projection",
                  "migo_session_store.verified_session", "migo_session_store.membership_admission"}
        self.assertEqual(13, len(rows))
        for name in ("coach", "client"):
            tables = common | {"migo_d2_scope." + name + "_admission"}
            if name == "coach":
                tables.add("migo_d2_scope.booking_coach")
            actual = [r for r in rows if r[1] == "d2_" + name]
            self.assertEqual(tables, {r[0] for r in actual})
            for row in actual:
                self.assertEqual(["r", True, ["migo_d2_" + name + "_reader"]], row[2:5])
                self.assertIsNone(row[6])
                self.assertIn("migo_catalog.tenant_scope()", row[5])
        base = json.loads(c6.MANIFEST.read_text(encoding="utf-8"))
        standard = access.joined_metadata(base, profiles())
        expected = profile_metadata()
        self.assertEqual(16, len(expected["policies"]) - len(standard["policies"]))
        self.assertEqual(set(access.PROFILE_TABLES), set(expected["rls"]) - set(standard["rls"]))
        for index, row in enumerate(rows):
            pos = expected["policies"].index(row)
            for replacement in ([], [row, row], [[*row[:5], "true", None]]):
                with self.subTest(index=index, count=len(replacement)):
                    changed = deepcopy(expected)
                    changed["policies"][pos:pos+1] = replacement
                    with self.assertRaisesRegex(c6.ManifestMismatch, "^policies$"):
                        c6.check_metadata(changed, expected)

    def test_wrong_actor_operation_or_missing_tenant_is_rejected(self):
        expected = profile_metadata()
        pos = expected["policies"].index(access.profile_predicates()[0])
        for index, bad in enumerate(("wrong_table", "other", "w", False, ["migo_owner"], "true", "true")):
            changed = deepcopy(expected)
            changed["policies"][pos][index] = bad
            with self.subTest(index=index), self.assertRaisesRegex(c6.ManifestMismatch, "^policies$"):
                c6.check_metadata(changed, expected)

    def test_tenant_alone_is_not_the_initial_profile_contract(self):
        tenant = "(tenant_id = migo_catalog.tenant_scope())"
        rows = access.profile_predicates()
        for row in rows:
            if row[0] == "migo_c1_read.tenant_state":
                self.assertEqual(tenant, row[5])
                continue
            with self.subTest(table=row[0], policy=row[1]):
                actual = profile_metadata()
                actual["policies"][actual["policies"].index(row)][5] = tenant
                with self.assertRaisesRegex(c6.ManifestMismatch, "^policies$"):
                    c6.check_metadata(actual, profile_metadata())

    def test_session_time_subject_and_assignment_conditions_are_pinned(self):
        cases = [
            ("verified_session", "migo.d2_session_id"), ("membership_admission", "migo.session_subject_id"),
            ("client_admission", "s.revoked_at IS NULL"), ("coach_admission", "m.revoked_at IS NULL"),
            ("client_admission", "s.starts_at <= statement_timestamp()"),
            ("coach_admission", "statement_timestamp() < s.expires_at"),
            ("booking_coach", "coach_admission.coach_id"), ("booking", "c.client_id"),
            ("booking", "c.id = booking.id"),
        ]
        for table, clause in cases:
            matches = [r for r in access.profile_predicates() if r[0].endswith("." + table) and clause in r[5]]
            self.assertTrue(matches, (table, clause))
            for row in matches:
                with self.subTest(table=table, policy=row[1], clause=clause):
                    actual = profile_metadata()
                    actual["policies"][actual["policies"].index(row)][5] = row[5].replace(clause, "test-sentinel")
                    with self.assertRaisesRegex(c6.ManifestMismatch, "^policies$"):
                        c6.check_metadata(actual, profile_metadata())

    def test_profile_bindings_assignments_and_two_sequences_are_required(self):
        rows = snapshot()
        self.assertEqual(16, len(rows))
        with patch.object(restore, "bootstrap", return_value=json.dumps(rows)) as sql:
            restore.verify_copy(None, rows, profiles=True)
            self.assertNotIn("log_cnt", sql.call_args.args[2])
            with self.assertRaises(RuntimeError):
                restore.verify_copy(None, rows)
        for key in (*access.PROFILE_TABLES, *restore.PROFILE_SEQUENCES):
            for value in (None, [], [{"id": "test-sentinel"}], [4, True], [2, 1], [2, False]):
                data = {**rows, key: value}
                with self.subTest(key=key), patch.object(restore, "bootstrap", return_value=json.dumps(data)):
                    with self.assertRaises(RuntimeError) as caught:
                        restore.verify_copy(None, rows, profiles=True)
                    self.assertNotIn("test-sentinel", str(caught.exception))

    def test_incomplete_or_cross_club_history_is_rejected_even_on_the_source(self):
        client, coach, assignments = access.PROFILE_TABLES
        for table, index, change in (
                (client, 0, {"revoked_at": None}), (client, 2, {"grant_id": 1}),
                (client, 2, {"account_id": key(3, 6)}), (client, 1, {"tenant_id": key(1, 1)}),
                (coach, 0, {"venue_id": key(2, 2)}), (coach, 1, {"revoked_at": None}),
                (coach, 2, {"admission_id": key(7, 10)}), (coach, 2, {"kind": "court"}),
                (assignments, 0, {"id": key(4, 6)}), (assignments, 1, {"coach_id": "test-sentinel"}),
                (assignments, 2, {"tenant_id": key(1, 1)})):
            data = snapshot()
            data[table][index].update(change)
            with self.subTest(table=table, index=index), patch.object(restore, "bootstrap", return_value=json.dumps(data)), \
                    patch.object(restore, "restored_copy") as copy:
                with self.assertRaises(RuntimeError) as caught:
                    restore.restore_profiles(None, profiles(), Mock(), Mock())
                self.assertNotIn("test-sentinel", str(caught.exception))
                copy.assert_not_called()

    def test_missing_duplicate_or_malformed_profile_row_fails_without_payload(self):
        for table in access.PROFILE_TABLES:
            for replacement in (None, {}, "test-sentinel", [], False):
                data = snapshot()
                data[table][0] = replacement
                with self.subTest(table=table), patch.object(restore, "bootstrap", return_value=json.dumps(data)):
                    with self.assertRaises(RuntimeError) as caught:
                        restore.snapshot(None, profiles=True)
                    self.assertNotIn("test-sentinel", str(caught.exception))
            for duplicate in (True, False):
                data = snapshot()
                if duplicate:
                    data[table].append(data[table][0])
                else:
                    data[table].pop()
                with self.subTest(table=table, extra=duplicate), patch.object(restore, "bootstrap", return_value=json.dumps(data)):
                    with self.assertRaises(RuntimeError):
                        restore.snapshot(None, profiles=True)

    def test_reissued_client_uses_a_newer_grant_and_sequences_can_have_gaps(self):
        client, coach, _ = access.PROFILE_TABLES
        for table, index, field, value in ((client, 0, "grant_id", True), (client, 0, "grant_id", 4),
                                           (client, 2, "grant_id", 0), (coach, 2, "grant_id", 6),
                                           (coach, 1, "revoked_at", False)):
            data = snapshot()
            data[table][index][field] = value
            with self.subTest(table=table, field=field), patch.object(restore, "bootstrap", return_value=json.dumps(data)):
                with self.assertRaises(RuntimeError):
                    restore.snapshot(None, profiles=True)
        data = snapshot()
        data[client][0]["grant_id"], data[client][2]["grant_id"] = 3, 1
        with patch.object(restore, "bootstrap", return_value=json.dumps(data)), self.assertRaises(RuntimeError):
            restore.snapshot(None, profiles=True)
        data = snapshot()
        data[client].reverse()
        data[coach].reverse()
        data[restore.PROFILE_SEQUENCES[1]][0] = 8
        with patch.object(restore, "bootstrap", return_value=json.dumps(data)):
            self.assertEqual(restore.snapshot(None, profiles=True), data)

    def test_json_type_change_is_not_an_equal_recovery(self):
        expected = snapshot()
        data = deepcopy(expected)
        data[restore.TABLES[0]][0]["row"] = True
        with patch.object(restore, "bootstrap", return_value=json.dumps(data)), self.assertRaises(RuntimeError):
            restore.verify_copy(None, expected, profiles=True)

    def test_only_readers_run_on_verified_copy_and_both_clusters_are_compared(self):
        source, target = object(), object()
        trace = Mock()
        trace.snapshot.return_value = snapshot()
        with patch.object(restore, "restored_copy", return_value=nullcontext(target)), \
                patch.object(restore, "snapshot", trace.snapshot), \
                patch.object(joined, "run_proof") as run, patch("builtins.print"):
            restore.restore_profiles(source, profiles(), trace.verify, trace.read)
        self.assertEqual([
            call.snapshot(source, profiles=True),
            call.verify(target, restored=True), call.snapshot(target, profiles=True),
            call.read(target),
            call.verify(target, restored=True), call.snapshot(target, profiles=True),
            call.verify(source, restored=False), call.snapshot(source, profiles=True),
        ], trace.mock_calls)
        run.assert_not_called()

    def test_role_rejection_prevents_read_and_read_failure_still_checks_closure(self):
        target = object()
        for bad_roles in (True, False):
            verify = Mock(side_effect=RuntimeError("contract") if bad_roles else None)
            probe = Mock(side_effect=RuntimeError("read"))
            with self.subTest(bad_roles=bad_roles), \
                    patch.object(restore, "restored_copy", return_value=nullcontext(target)), \
                    patch.object(restore, "snapshot", return_value=snapshot()) as read, \
                    patch("builtins.print") as output:
                with self.assertRaisesRegex(RuntimeError, "^contract$" if bad_roles else "^read$"):
                    restore.restore_profiles(object(), profiles(), verify, probe)
                if bad_roles:
                    probe.assert_not_called()
                    self.assertEqual(read.call_count, 1)
                else:
                    probe.assert_called_once_with(target)
                    self.assertEqual([call(target, restored=True)] * 2, verify.call_args_list)
                    self.assertEqual(read.call_count, 3)
                output.assert_not_called()

    def test_drift_in_copy_or_source_fails_before_success(self):
        original = snapshot()
        changed = {**original, restore.PROFILE_SEQUENCES[1]: [3, True]}
        for index in range(1, 4):
            states = [original] * index + [changed]
            probe = Mock()
            with self.subTest(count=len(states)), patch.object(restore, "snapshot", side_effect=states), \
                    patch.object(restore, "restored_copy", return_value=nullcontext(object())), \
                    patch("builtins.print") as output:
                with self.assertRaisesRegex(RuntimeError, "^D2 recovery changed"):
                    restore.restore_profiles(object(), profiles(), Mock(), probe)
                self.assertEqual(probe.call_count, int(index > 1))
                output.assert_not_called()
