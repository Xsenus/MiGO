import copy
import json
import subprocess
import sys
import unittest
from pathlib import Path

from check_open_play_seat_release import ContractError, check

SCRIPT = Path(__file__).with_name("check_open_play_seat_release.py")
FIXTURE = SCRIPT.parent.parent / "tests" / "open-play" / "seat-release.v1.json"


class SeatReleaseContractTests(unittest.TestCase):
    def setUp(self):
        self.r = json.loads(FIXTURE.read_text(encoding="utf-8"))
        self.after = self.r["after"]
        self.before = self.r["before"]

    def rejects(self):
        with self.assertRaises(ContractError):
            check(self.r)

    def test_success_with_last_free_place(self):
        check(self.r)

    def test_empty_after_last_person_leaves_is_not_a_free_court(self):
        self.before["occupied_seats"] = [self.r["departed_seat"]]
        self.after["occupied_seats"] = []
        check(self.r)

    def test_optional_coach_and_row_order_are_not_business_rules(self):
        court, coach = self.before["occupied_resources"]
        self.assertNotEqual(court["resource"], coach["resource"])
        self.after["occupied_resources"].reverse()
        check(self.r)
        for obs in (self.before, self.after):
            obs["occupied_resources"] = [r for r in obs["occupied_resources"] if r["kind"] == "court"]
        check(self.r)

    def test_wrong_organization_venue_event_or_target_type(self):
        target = self.after["target"]
        for name in ("organization", "venue", "event", "kind"):
            with self.subTest(name=name):
                old = target[name]
                target[name] = "resource-slot" if name == "kind" else "other"
                self.rejects()
                target[name] = old

    def test_resource_slot_never_valid_even_if_all_three_agree(self):
        for target in (self.r["target"], self.before["target"], self.after["target"]):
            target["kind"] = "resource-slot"
        self.rejects()

    def test_lost_coach_or_court(self):
        orig = self.after["occupied_resources"]
        for i in range(2):
            with self.subTest(i=i):
                self.after["occupied_resources"] = orig[i:i+1]
                self.rejects()

    def test_silent_reallocation_on_same_court(self):
        self.after["occupied_resources"][0]["allocation"] = "new-allocation"
        self.rejects()

    def test_same_count_different_player_or_wrong_departure(self):
        for seats in (["other"], [self.r["departed_seat"]], [], self.before["occupied_seats"]):
            with self.subTest(seats=seats):
                self.after["occupied_seats"] = seats
                self.rejects()

    def test_duplicate_occupied_seat_and_over_capacity(self):
        self.before["occupied_seats"].append(self.before["occupied_seats"][0])
        self.rejects()
        self.before["occupied_seats"][-1] = "other-seat"
        self.rejects()

    def test_repeated_resource_and_allocation_are_rejected(self):
        orig = self.before["occupied_resources"]
        for name in ("resource", "allocation"):
            with self.subTest(name=name):
                extra = copy.copy(orig[0])
                extra[name] = "different"
                self.before["occupied_resources"] = [*orig, extra]
                duplicate = "allocation" if name == "resource" else "resource"
                with self.assertRaisesRegex(ContractError, f"^duplicate {duplicate} ID$"):
                    check(self.r)

    def test_cli_rejects_one_resource_as_both_court_and_coach_in_both_snapshots(self):
        for obs in (self.before, self.after):
            court, coach = obs["occupied_resources"]
            self.assertEqual(("court", "coach"), (court["kind"], coach["kind"]))
            self.assertNotEqual(court["allocation"], coach["allocation"])
            coach["resource"] = court["resource"]
        out = subprocess.run([sys.executable, str(SCRIPT)], input=json.dumps(self.r).encode("ascii"),
                             capture_output=True, check=False, timeout=10)
        self.assertEqual(1, out.returncode)
        self.assertEqual(b"duplicate resource ID", out.stderr.strip())
        self.assertEqual(b"", out.stdout)

    def test_invalid_counts_and_changed_capacity(self):
        for c in (True, 0, -1, 1.5, "2", 3):
            with self.subTest(capacity=c):
                self.after["capacity"] = c
                self.rejects()

    def test_unknown_fields_and_missing_departure(self):
        self.r["payment"] = 0
        self.rejects()
        del self.r["payment"]
        self.r["departed_seat"] = "not-in-roster"
        self.rejects()

    def test_cli_result_and_safe_error_bytes(self):
        for raw, success in ((FIXTURE.read_bytes(), True), (b'{', False), (b'\xff', False),
                             (b'{"a":1,"a":2}', False), (b' ' * 65537, False)):
            with self.subTest(length=len(raw)):
                out = subprocess.run([sys.executable, str(SCRIPT)], input=raw, capture_output=True,
                                     check=False, timeout=10)
                self.assertEqual(0 if success else 1, out.returncode)
                self.assertTrue((out.stdout if success else out.stderr).strip())
                self.assertNotIn(b"Traceback", out.stderr)
