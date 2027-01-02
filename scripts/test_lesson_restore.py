"""Real process boundary for the two-stage restore, without a database."""
import asyncio
import os
from pathlib import Path
import secrets
import sys
from unittest import TestCase
from unittest.mock import AsyncMock, Mock

from lesson_restore import exchange, run_joint

PROBE = r"""
import sys

mode = sys.argv[1]
first, second = input(), input()
if len(first) != 48 or len(second) != 48 or first == second:
    sys.exit(2)
for i in range(8 if mode == "early" else 9):
    print(i)
sys.stdout.flush()
if mode == "early":
    sys.exit(0)
if input() != "release" or sys.stdin.read():
    sys.exit(3)
if mode == "stderr":
    sys.stderr.write("hidden diagnostics" * 10000)
if mode == "noise":
    print("extra")
print("paired")
"""


class LessonExchangeTests(TestCase):
    def run_child(self, mode, check):
        self.credentials = [secrets.token_hex(24) for _ in range(2)]
        return run_joint([sys.executable, "-I", "-B", "-c", PROBE, mode], cwd=Path(__file__).parent,
                         env={key: value for key, value in os.environ.items()
                              if key.upper() in ("PATH", "SYSTEMROOT", "TEMP", "TMP", "TMPDIR")},
                         credentials="\n".join(self.credentials) + "\n", release=check)

    def test_only_release_private_reference_after_the_ninth_exact_line(self):
        check = Mock(return_value="release")
        result = self.run_child("success", check)
        check.assert_called_once_with([str(i) for i in range(9)])
        self.assertEqual(result.returncode, 0)
        self.assertEqual(result.stdout.splitlines(), [*(str(i) for i in range(9)), "paired"])
        self.assertEqual(result.stderr, "")
        for value in self.credentials:
            self.assertNotIn(value, str(result.args))

    def test_incomplete_or_failed_independent_comparison_never_unlocks(self):
        check = Mock(return_value="release")
        with self.assertRaises(RuntimeError):
            self.run_child("early", check)
        check.assert_not_called()

        process = Mock()
        process.stdin.drain = AsyncMock()
        process.stdout.readline = AsyncMock(side_effect=[b"line\n"] * 9)
        check.side_effect = RuntimeError("unmatched")
        with self.assertRaisesRegex(RuntimeError, "unmatched"):
            asyncio.run(exchange(process, "synthetic\n", check))
        process.stdin.write.assert_called_once_with(b"synthetic\n")
        with self.assertRaises(RuntimeError) as error:
            self.run_child("success", check)
        self.assertNotIn("unmatched", str(error.exception))

    def test_diagnostics_and_extra_results_are_rejected_without_echo(self):
        for mode in ("stderr", "noise"):
            with self.subTest(mode=mode), self.assertRaises(RuntimeError) as error:
                self.run_child(mode, lambda lines: "release")
            self.assertNotIn("hidden diagnostics", str(error.exception))
            self.assertNotIn("extra", str(error.exception))
