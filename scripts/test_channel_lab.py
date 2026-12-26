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
