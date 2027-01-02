import unittest
from unittest.mock import Mock, patch

from check_notice_web import await_player_notices


class LessonDeliveryTests(unittest.TestCase):
    day = "2044-01-15"
    book = dict(date=day, kind="book", start="14:00", court=1)
    move = dict(date=day, kind="move", start="16:00", court=3)
    expected = {("book", "14:00", 1), ("move", "16:00", 3)}

    @patch("check_notice_web.time")
    def test_waits_for_both_commits_in_either_order(self, clock):
        clock.monotonic.return_value = 10
        api = Mock()
        api.read.side_effect = [
            dict(notices=[self.move, dict(self.book, date="2044-01-14"), dict(self.book, court=2)]),
            dict(notices=[self.move, self.book]),
        ]
        await_player_notices(api, self.day, self.expected)
        self.assertEqual(api.read.call_count, 2)
        api.read.assert_called_with("player")

    @patch("check_notice_web.time")
    def test_missing_event_fails_before_restart(self, clock):
        clock.monotonic.side_effect = [10, 17]
        api = Mock()
        api.read.return_value = dict(notices=[self.book, dict(self.move, kind="book")])
        with self.assertRaisesRegex(AssertionError, "not delivered"):
            await_player_notices(api, self.day, self.expected)

    def test_duplicate_delivery_is_not_a_success(self):
        api = Mock()
        api.read.return_value = dict(notices=[self.book, self.move, self.book])
        with self.assertRaisesRegex(AssertionError, "Duplicate"):
            await_player_notices(api, self.day, self.expected)
