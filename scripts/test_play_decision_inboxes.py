"""Control cases for the Open Play HTTP acceptance check. No running service required."""
import unittest
from types import SimpleNamespace

from check_play_queues import decision_inboxes


class DecisionInboxTests(unittest.TestCase):
    day = "2044-02-01"

    def setUp(self):
        def message(hour, kind, routed=False):
            return dict(date=self.day, start=f"{hour}:00", court=2, kind=kind, created="2044-01-30T09:00:00+07:00",
                        deliveries=[dict(channel="telegram", outcome="failed"),
                                    dict(channel="max", outcome="delivered")] if routed else [])
        self.player = [message(12, "hold", True), message(11, "refund_requested", True),
                       message(11, "game_cancelled", True)]
        self.guest = [message(11, "court_offer"), message(11, "book")]
        self.admin = [message(hour, "decision") for hour in (14, 11, 12)]

    def read(self):
        api = SimpleNamespace(read=lambda actor: {"notices": getattr(self, actor)})

        def post(path, body, who):
            self.assertEqual((path, body, who), ("", {"actor": "admin"}, "admin-session"))
            return {"calendar": {"notices": self.admin}}

        return decision_inboxes(api, post, "admin-session", self.day)

    def test_records_the_whole_snapshot_for_replay(self):
        self.assertEqual(self.read(), dict(player=self.player, guest=self.guest, admin=self.admin))

    def test_wrong_recipient_even_at_same_hour(self):
        self.guest[0], self.player[1] = self.player[1], self.guest[0]
        self.assertRaises(AssertionError, self.read)

    def test_duplicate_replaces_a_missing_notice(self):
        self.admin[1] = self.admin[2]
        self.assertRaises(AssertionError, self.read)

    def test_no_consent(self):
        self.guest[1]["deliveries"] = self.player[0]["deliveries"]
        self.assertRaises(AssertionError, self.read)

    def test_fallback_requires_the_primary_failure_first(self):
        self.player[2]["deliveries"].reverse()
        self.assertRaises(AssertionError, self.read)

    def test_no_payment_details(self):
        self.player[1]["amount"] = 47000
        self.assertRaises(AssertionError, self.read)

    def test_wrong_court(self):
        self.player[0]["court"] = 1
        self.assertRaises(AssertionError, self.read)
