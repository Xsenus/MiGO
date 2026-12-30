"""Control cases for the Open Play HTTP acceptance check. No running service required."""
from copy import deepcopy
import unittest
from types import SimpleNamespace
from unittest.mock import patch

from check_play_queues import check_offer_deadlines, decision_inboxes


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

    def test_adjacent_day_with_the_same_hour_and_court(self):
        baseline = deepcopy(self.read())
        for actor in baseline:
            for notice in getattr(self, actor):
                with self.subTest(actor=actor, start=notice["start"], kind=notice["kind"]):
                    with patch.dict(notice, date="2044-02-02"):
                        self.assertRaisesRegex(AssertionError, "notification scope", self.read)
                    self.assertEqual(self.read(), baseline)


class OfferDeadlineTests(unittest.TestCase):
    rows = (
        "guest|court_offer|2044-02-01 11:00|2044-01-30 17:10:01.000000",
        "guest|seat_offer|2044-02-01 10:00|2044-01-30 16:59:59.000001",
        "guest|seat_offer|2044-02-01 14:00|2044-01-30 17:00:00.123400",
        "player|seat_offer|2044-02-01 14:00|2044-01-30 17:00:00.123400",
    )

    def check(self, rows):
        output = "".join(f'offer_snapshot = "{row}"\n' for row in rows).encode("ascii")
        with patch("check_coach_statement.offline", return_value=output):
            check_offer_deadlines(None, {}, "2044-02-01", "2044-01-30T23:59:59.000001+07:00",
                                  "2044-01-31T00:00:00.1234+07:00", "2044-01-31T00:10:01+07:00")

    def test_local_midnight_and_fractional_seconds(self):
        self.check(reversed(self.rows))

    def test_single_microsecond_and_wrong_type_are_detected(self):
        for row in (self.rows[0].replace("000000", "000001"), self.rows[0].replace("court", "seat")):
            with self.subTest(row=row), self.assertRaises(AssertionError):
                self.check((row, *self.rows[1:]))

    def test_all_four_distinct_rows_required(self):
        for rows in ((), self.rows[:-1], (*self.rows, self.rows[0]), (*self.rows[:-1], self.rows[2]),
                     (*self.rows[:-1], "inconsistent")):
            with self.subTest(rows=rows), self.assertRaises(AssertionError):
                self.check(rows)
