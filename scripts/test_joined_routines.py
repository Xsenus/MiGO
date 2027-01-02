"""C6/D2 must reject code drift even when migrations, roles and policies still match."""

from copy import deepcopy
from hashlib import sha256
import json
import re
from unittest import TestCase
from unittest.mock import patch

import joined_access_contract as access
from confirmation_routines import confirmation_metadata
import persistent_move_restore_proof as c6
import probe_joined_session as joined
from run_stand import ROOT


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

    def test_profile_inventories_do_not_inherit_the_receipt_failure_fixture(self):
        counts = {"c6": (11, 7), "d2": (13, 8), "profiles": (13, 11)}
        for profile, expected in self.cases.items():
            routines, triggers = expected["routines"], expected["triggers"]
            names = {row["name"] for row in routines}
            self.assertEqual(counts[profile], (len(names), len(triggers)))
            self.assertEqual(len(names), len(routines))
            self.assertTrue(all(row["function"] in names for row in triggers))
            self.assertEqual(profile == "c6", "migo_c3_receipt.fixture_reject_commit" in names)
            self.assertEqual(profile != "c6", "migo_session_store.one_way_revocation" in names)
            self.assertEqual(profile == "profiles", any(t["name"] == "revoke_client" for t in triggers))
            self.assertEqual(profile == "profiles", any(t["name"] == "revoke_coach" for t in triggers))

    def test_reviewed_body_digests_still_match_sql_in_git(self):
        # Pin the final Hold implementations from Promotion, not the intermediate versions.
        literal = re.compile(r"^CREATE (?:OR REPLACE )?FUNCTION ([\w.]+)\(.*?\bAS (\$\w*\$|')(.*?)\2;", re.M | re.S)
        definitions = {}
        for path in (
            "src/migrations/CatalogBaseline.sql", "src/migrations/SessionStoreBaseline.sql",
            "infra/stand/c1-persistent-read.sql", "infra/stand/c2-persistent-write.sql",
            "infra/stand/c3-receipt.sql", "infra/stand/c3-receipt-fixture.sql",
            "infra/stand/resolver-acl-proof.sql", "infra/stand/d2-joined-session.sql",
            "src/migrations/BookingLedgerBaseline.sql", "infra/stand/d4-confirm-effects.sql",
            "src/migrations/AvailabilityPolicyBaseline.sql", "src/migrations/BookingHoldPromotion.sql",
            "src/migrations/BookingHoldHolder.sql", "infra/stand/d5-availability-bridge.sql",
            "infra/stand/d5-typed-placement.sql",
        ):
            sql = (ROOT / path).read_text(encoding="utf-8")
            for name, _, body in literal.findall(sql):
                self.assertNotIn(name, definitions)
                definitions[name] = sha256(body.encode("utf-8")).hexdigest()
        profiles = [*self.cases.values(), confirmation_metadata(availability=False), confirmation_metadata(availability=True)]
        self.assertEqual(22, len(definitions))
        self.assertEqual(set(definitions), {row["name"] for case in profiles for row in case["routines"]})
        for case in profiles:
            for row in case["routines"]:
                self.assertEqual(definitions[row["name"]], row["body"], row["name"])

    def test_confirm_profiles_bind_every_trigger_to_a_known_function(self):
        for availability, counts in ((False, (15, 18)), (True, (21, 24))):
            profile = confirmation_metadata(availability=availability)
            functions = {row["name"] for row in profile["routines"]}
            triggers = {(row["table"], row["name"]) for row in profile["triggers"]}
            self.assertEqual(counts, (len(functions), len(triggers)))
            self.assertTrue(all(row["function"] in functions for row in profile["triggers"]))
            self.assertEqual(availability, ("migo_booking.booking", "d6_guard_booking") in triggers)
            self.assertNotEqual(availability, ("migo_booking.booking", "d3_immutable") in triggers)

    def test_one_field_or_missing_or_duplicate_row_is_enough_to_reject(self):
        for profile, expected in self.cases.items():
            for key in ("routines", "triggers"):
                for index, row in enumerate(expected[key]):
                    variants = [[], [row, row]]
                    variants.extend([[{**row, field: "unexpected"}] for field in row])
                    for replacement in variants:
                        with self.subTest(profile=profile, key=key, index=index):
                            actual = {**expected, key: expected[key].copy()}
                            actual[key][index:index+1] = replacement
                            with self.assertRaisesRegex(c6.ManifestMismatch, "^" + key + "$"):
                                c6.check_metadata(actual, expected)

    def test_restored_stands_cannot_run_source_controls(self):
        with patch.object(access, "bootstrap") as query:
            for profiles in (False, True):
                with self.assertRaisesRegex(RuntimeError, "source-only"):
                    access.verify_joined_contract(None, None, None, None, negative=True,
                                                  profiles=profiles, restored=True)
            query.assert_not_called()
