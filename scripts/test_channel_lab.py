"""The interactive fixture cannot connect to another club or display codes in redirected output."""
from pathlib import Path
import subprocess
import sys
import unittest
from unittest.mock import Mock
from uuid import uuid4

from channel_lab import operate


class ChannelLabTest(unittest.TestCase):
    def test_isolated_launch_only(self):
        for other in (["--state-dir", "."], ["--channel-links"], ["--port", "3100"],
                      ["--channel-lab"], ["--staff-codes", "other.txt"], ["--check"]):
            with self.subTest(other=other):
                runner = Path(__file__).with_name("run_local_club.py")
                result = subprocess.run([sys.executable, "-B", str(runner), "--channel-lab", *other],
                                        capture_output=True, timeout=10)
                self.assertEqual(result.returncode, 2)
                self.assertIn(b"--channel-lab runs separately", result.stderr)

    def test_refusal_precedes_approval(self):
        for answers in (["4"], ["3", "2", "1", "1234"], ["3", "1", "1", "１２３４５６７８"],
                        ["1", "2", "1", "not a request"], ["2", "1", "1", str(uuid4()), ""],
                        ["3", "2", "1", "1234 5678", "нет"], ["1", "1", "2"], ["2", "3"]):
            with self.subTest(action=answers[0]):
                post = Mock()
                client = Mock()
                messages = []
                items = iter(answers)
                self.assertTrue(operate(post, client, [("coach", "Тренер")], lambda _: next(items),
                                        messages.append, None))
                self.assertIsNone(next(items, None))
                post.assert_not_called()
                self.assertFalse(client.mock_calls)
                self.assertTrue(messages)

    def test_bad_reply_never_confirms_or_discloses(self):
        def step():
            return dict(request=str(uuid4()), expires="2026-01-01T10:01:00Z")

        member = dict(role="coach", enabled=True)
        review = dict(step(), notBefore="2026-01-01T10:00:00Z", members=[member])
        ticket = uuid4().hex
        for invalid in ({}, {"cancelled": False}, {"cancelled": 1}, {"accepted": True},
                        {"cancelled": True, "extra": True}, None, []):
            self.check_failure([step(), (review, ticket), invalid], "нет")
        for invalid in ({}, {"code": 1}, {"code": None}, {"code": "x"}, {"code": "a" * 24, "extra": True}):
            self.check_failure([step(), (review, ticket), invalid], "заменить")
        for members in ([], [member, member], [None], [dict(member, enabled=1)],
                        [dict(member, role="other")], [dict(role="coach")], None):
            self.check_failure([step(), (dict(review, members=members), ticket)], "заменить")
        for invalid in ({}, [], None, dict(step(), request=123), dict(step(), expires="bad")):
            self.check_failure([invalid], "заменить")

    def check_failure(self, replies, decision):
        client, show, reveal = Mock(), Mock(), Mock()
        client.launch.return_value = {"request": str(uuid4())}
        post = Mock(side_effect=replies)
        answers = iter(["4", "1", "1", "да", decision])
        with self.assertRaises(ValueError):
            operate(post, client, [("coach", "Тренер")], lambda _: next(answers), show, reveal)
        self.assertEqual(post.call_count, len(replies))
        reveal.assert_not_called()
        self.assertNotIn("Отменено", str(show.call_args_list))
