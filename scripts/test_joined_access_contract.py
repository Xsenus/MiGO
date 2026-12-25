"""Cross-profile controls for the D2 stand. Native PG18 vectors run in probe_joined_session.py."""

from copy import deepcopy
import json
from unittest import TestCase
from unittest.mock import patch

import joined_access_contract as access
import persistent_move_restore_proof as c6
import probe_joined_session as joined


class JoinedAccessTests(TestCase):
    def setUp(self):
        self.base = json.loads(c6.MANIFEST.read_text(encoding="utf-8"))
        self.d2 = json.loads(joined.CONTRACT.read_text(encoding="utf-8"))
        self.expected = access.joined_metadata(self.base, self.d2)

    def test_isolated_restore_still_forbids_any_owner_exception(self):
        self.assertNotIn("migo_d2_control", self.base["schemaOwners"])
        existing = c6.expected_metadata(self.base)
        self.assertEqual([], existing["routineOwners"])
        self.assertEqual([["migo_d2_control.revoke_current(text, uuid, uuid)", "migo_d2_revoke_guard"]],
                         self.expected["routineOwners"])
        existing["routineOwners"] = self.expected["routineOwners"]
        with self.assertRaisesRegex(c6.ManifestMismatch, "^routineOwners$"):
            c6.validate_metadata(existing, self.base)

    def test_exact_policies_and_owners(self):
        for key in ("policies", "schemas", "definers", "defaults", "rls", "routineOwners", "wrongOwner"):
            with self.subTest(key=key):
                actual = deepcopy(self.expected)
                if key == "policies":
                    policy = next(p for p in actual[key] if p[1] == "d2_subject")
                    policy[5] = "true"
                elif key == "wrongOwner":
                    actual[key] = True
                elif key == "schemas":
                    actual[key]["migo_session_store"] = "migo_api"
                else:
                    actual[key].pop()
                with self.assertRaisesRegex(c6.ManifestMismatch, "^"+key+"$"):
                    c6.check_metadata(actual, self.expected)

    def check_rejected(self, output, category):
        with patch.object(access, "bootstrap", return_value=output) as query:
            with self.assertRaisesRegex(RuntimeError, category) as caught:
                joined.verify_joined_contract(None, self.d2, negative=True)
            self.assertNotIn("private-fixture-sentinel", str(caught.exception))
            self.assertEqual(query.call_count, 1)
            sql = query.call_args.args[2].strip()
            self.assertTrue(sql.startswith("BEGIN ISOLATION LEVEL REPEATABLE READ;"))
            self.assertTrue(sql.endswith("ROLLBACK;"))

    def test_all_history_ids_exactly_once(self):
        for name in ("baseline", "catalog", "sessions"):
            for value in (None, [], ["private-fixture-sentinel"], access.VERSIONS[name] * 2):
                with self.subTest(name=name, value=value):
                    history = {**access.VERSIONS, name: value}
                    self.check_rejected(json.dumps(history) + "\n{}" * 4, "^history$")

    def test_partial_snapshot_is_not_a_negative_control(self):
        for count in (0, 1, 4, 6):
            with self.subTest(count=count):
                self.check_rejected("private-fixture-sentinel\n" * count, "Incomplete joined")
