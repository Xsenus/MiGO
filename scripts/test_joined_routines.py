"""C6/D2 must reject code drift even when migrations, roles and policies still match."""

from copy import deepcopy
import json
from unittest import TestCase

import joined_access_contract as access
import persistent_move_restore_proof as c6
import probe_joined_session as joined


class JoinedRoutineTests(TestCase):
    def setUp(self):
        base = json.loads(c6.MANIFEST.read_text(encoding="utf-8"))
        contract = json.loads(joined.CONTRACT.read_text(encoding="utf-8"))
        self.cases = {
            "c6": c6.expected_metadata(base),
            "d2": access.joined_metadata(base, contract),
            "profiles": access.joined_metadata(base, contract, profiles=True),
        }

    def test_unexpected_executable_objects_stop_the_check_without_disclosing_their_contents(self):
        for profile, expected in self.cases.items():
            for category in ("routines", "triggers"):
                actual = deepcopy(expected)
                actual[category] = [{"name": "private-fixture-sentinel"}]
                with self.subTest(profile=profile, category=category):
                    with self.assertRaisesRegex(c6.ManifestMismatch, "^" + category + "$"):
                        c6.check_metadata(actual, expected)
