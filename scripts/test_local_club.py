import unittest
from unittest.mock import Mock, patch

import run_local_club as runner
from check_club_state import check_roster


class StaffRosterTests(unittest.TestCase):
    def test_multiple_people_per_role(self):
        team = runner.staff_roster({"admin": ["А", "Б", "В"], "owner": ["Д", "Е"], "coach": ["Т"]})
        self.assertEqual([x[2] for x in team], ["Д", "Е", "А", "Б", "В", "Т"])

    def test_ambiguous_or_missing_assignment(self):
        for config in (None, {}, {"admin": ["А"]}, {"owner": [" "]}, {"owner": ["А", " а "]},
                       {"owner": "Б"}, {"owner": ["А"], "other": []}, {"owner": ["Кто\nКод"]}):
            with self.subTest(config=config), self.assertRaises(ValueError):
                runner.staff_roster(config)


class SavedRosterTests(unittest.TestCase):
    def test_only_order_and_exact_enrollment_may_change(self):
        coach = dict(person=5, name="Coach", role="coach", enabled=True, revision=1,
                     self=False, hours=[10, 14]*7, scheduleVersion=2)
        peer = dict(coach, person=6, name="Peer", enabled=False, revision=2)
        finance = dict(coach, person=7, role="finance", name="Finance", hours=None, scheduleVersion=None)
        original = [coach, peer, finance]
        added = dict(coach, person=9, name="Extra", hours=[9, 21]*7, scheduleVersion=1)
        check_roster(original, original[::-1])
        check_roster(original, [added, finance, peer, coach], extended=True)
        for field in (dict(name="Changed"), dict(role="owner"), dict(person=8), dict(enabled=True),
                      dict(revision=3), dict(hours=[11, 14]*7), dict(scheduleVersion=3), dict(self=True)):
            with self.subTest(field=field), self.assertRaises(AssertionError):
                check_roster(original, [coach, dict(peer, **field), finance])
        for rows in (original[:-1], [*original, peer], [*original, added], [coach, peer, peer]):
            with self.subTest(size=len(rows)), self.assertRaises(AssertionError):
                check_roster(original, rows)
        for rows in (original, [*original, dict(added, person=10)], [*original, added, added]):
            with self.subTest(size=len(rows)), self.assertRaises(AssertionError):
                check_roster(original, rows, extended=True)


class LocalReadinessTests(unittest.TestCase):
    def test_timeout_is_shared_by_all_attempts(self):
        elapsed = [0.0]
        child = Mock()
        child.poll.return_value = None
        opener = Mock()

        def advance(duration):
            elapsed[0] += duration

        def stalled(request, timeout):
            advance(timeout)
            raise TimeoutError()

        opener.open.side_effect = stalled
        with patch.object(runner.time, "monotonic", lambda: elapsed[0]), \
                patch.object(runner.time, "sleep", advance), \
                patch.object(runner.urllib.request, "build_opener", return_value=opener):
            with self.assertRaisesRegex(RuntimeError, "unavailable"):
                runner.wait_ready(child, "http://127.0.0.1:3137/club", timeout=3.0)
        self.assertAlmostEqual(elapsed[0], 3.0)
        self.assertEqual(opener.open.call_count, 2)

    def test_closed_process_cannot_pass_readiness(self):
        child = Mock()
        child.poll.return_value = 1
        with self.assertRaisesRegex(RuntimeError, "exited"):
            runner.wait_ready(child, "http://127.0.0.1:3137/club")

    def test_redirect_is_not_followed(self):
        redirect = runner.DirectOnly()
        self.assertIsNone(redirect.redirect_request(None, None, 307, "Temporary", {}, "https://example.invalid"))
