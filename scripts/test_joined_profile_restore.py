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


def snapshot():
    return {**{k: [{"row": 1}] for k in (*restore.TABLES, *access.PROFILE_TABLES)},
            **{k: [2, True] for k in restore.PROFILE_SEQUENCES}}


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
            for value in (None, [], [{"id": "test-sentinel"}], [3, True], [2, 1], [2, False]):
                data = {**rows, key: value}
                with self.subTest(key=key), patch.object(restore, "bootstrap", return_value=json.dumps(data)):
                    with self.assertRaises(RuntimeError) as caught:
                        restore.verify_copy(None, rows, profiles=True)
                    self.assertNotIn("test-sentinel", str(caught.exception))

    def test_verify_both_clusters_without_runtime_probe(self):
        source, target = object(), object()
        verify = Mock()
        with patch.object(restore, "restored_copy", return_value=nullcontext(target)), \
                patch.object(restore, "snapshot", return_value=snapshot()) as read, \
                patch.object(joined, "run_proof") as run, patch("builtins.print"):
            restore.restore_profiles(source, profiles(), verify)
        self.assertEqual([call(target, restored=True), call(source, restored=False)], verify.call_args_list)
        self.assertEqual([call(source, profiles=True), call(target, profiles=True),
                          call(source, profiles=True)], read.call_args_list)
        run.assert_not_called()

    def test_drift_in_copy_or_source_fails_before_success(self):
        original = snapshot()
        changed = {**original, restore.PROFILE_SEQUENCES[1]: [3, True]}
        for states in ([original, changed], [original, original, changed]):
            with self.subTest(count=len(states)), patch.object(restore, "snapshot", side_effect=states), \
                    patch.object(restore, "restored_copy", return_value=nullcontext(object())), \
                    patch("builtins.print") as output:
                with self.assertRaisesRegex(RuntimeError, "^D2 recovery changed"):
                    restore.restore_profiles(object(), profiles(), Mock())
                output.assert_not_called()
