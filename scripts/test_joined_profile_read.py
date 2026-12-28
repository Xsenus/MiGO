"""Controller checks for the isolated D2 reader on a restored profile copy."""

from contextlib import redirect_stdout
import io
import re
import subprocess
from types import SimpleNamespace
import unittest
from unittest.mock import patch

import probe_joined_session as joined

EXPECTED = (
    "Joined session D2: restored client reads A1 and B1 at distinct times after reissue, A2 and mismatched contexts denied.",
    "Joined session D2: restored coach reads A1 only, A2 and both revoked B1 grants denied.",
    "Joined session D2: both B1 coach sessions remain current around denial, no visible grants, assignments or bookings.",
    "Joined session D2: restored client A1/B1/A1 and coach A1/A1 verified 20 half-open 1 us windows, 10 matching and 10 empty.",
    "Joined session D2: restored profile pools remain distinct and clean after A to B to A reuse.",
)
ROLES = ["migo_probe_resolver", "migo_d2_client_reader", "migo_d2_coach_reader"]


class ProfileCopyReadTests(unittest.TestCase):
    def invoke(self, *, transcript=EXPECTED, error="", code=0, interrupted=None, closed="t"):
        target = SimpleNamespace(env={}, socket="synthetic-socket", owner_password="bootstrap-sentinel")
        result = SimpleNamespace(stdout="\n".join(transcript) + "\n", stderr=error, returncode=code)
        with patch.object(joined, "bootstrap", side_effect=["", "", closed]) as sql, \
                patch.object(joined.subprocess, "run", return_value=result, side_effect=interrupted) as child, \
                redirect_stdout(io.StringIO()) as output:
            try:
                joined.read_restored_profiles(target, "synthetic-dotnet")
            except BaseException:
                self.assertEqual("", output.getvalue())
                raise
            finally:
                self.assertEqual(3, sql.call_count)
                opening, closing, audit = [entry.args[2] for entry in sql.call_args_list]
                self.assertEqual(ROLES, re.findall(r"ALTER ROLE (\w+) LOGIN PASSWORD", opening))
                self.assertEqual(ROLES, re.findall(r"GRANT CONNECT ON DATABASE migo_stand TO (\w+)", opening))
                self.assertEqual(ROLES, re.findall(r"ALTER ROLE (\w+) NOLOGIN PASSWORD NULL", closing))
                self.assertEqual(ROLES, re.findall(r"REVOKE CONNECT ON DATABASE migo_stand FROM (\w+)", closing))
                for role in ROLES:
                    self.assertIn(role, audit)
                self.assertIn("pg_stat_activity", audit)
                for role in ("migo_d2_writer", "migo_d2_revoker_a", "migo_d2_reader", "migo_bootstrap"):
                    self.assertNotIn(role, opening + closing + audit)
                child.assert_called_once()
                self.assertEqual(["synthetic-dotnet", joined.SCHEDULE_READ_PROBE,
                                  "--joined-restored-profiles", target.socket], child.call_args.args[0])
                args = child.call_args.kwargs
                self.assertEqual({}, args["env"])
                self.assertTrue(args["capture_output"])
                self.assertNotIn(target.owner_password, args["input"])
                lines = args["input"].splitlines()
                self.assertEqual(3, len(lines))
                self.assertEqual(3, len(set(lines)))
            return tuple(output.getvalue().splitlines())

    def test_exact_transcript_and_only_three_reader_logins(self):
        self.assertEqual(EXPECTED, self.invoke())
        for options in ({}, {"restored": True}, {"profiles": True}):
            with self.assertRaises(RuntimeError):
                joined.verified_evidence("\n".join(EXPECTED), **options)

    def test_daily_results_alone_do_not_prove_restored_boundaries(self):
        for row in (None, EXPECTED[-2].replace("10 matching", "9 matching"), EXPECTED[-2].replace("1 us", "1 ms")):
            middle = () if row is None else (row,)
            with self.subTest(row=row), self.assertRaisesRegex(RuntimeError, "^Invalid D2 restored profile evidence"):
                self.invoke(transcript=(*EXPECTED[:-2], *middle, EXPECTED[-1]))

    def test_denial_without_live_coach_sessions_does_not_prove_revocation(self):
        for incomplete in ((*EXPECTED[:2], *EXPECTED[3:]),
                           (EXPECTED[0], "Joined session D2: restored coach reads A1 only, A2 and both revoked B1 assignments denied.", *EXPECTED[3:])):
            with self.assertRaisesRegex(RuntimeError, "^Invalid D2 restored profile evidence"):
                self.invoke(transcript=incomplete)

    def test_partial_or_mixed_transcript_does_not_count_and_closes_roles(self):
        for rows in ((), EXPECTED[:2], EXPECTED[1:], EXPECTED[::-1], (*EXPECTED, EXPECTED[1]),
                     (*EXPECTED, "test-sentinel"), tuple(text for _, text in joined.RESTORED_EVIDENCE),
                     tuple(text for _, text in joined.PROFILE_EVIDENCE)):
            with self.subTest(count=len(rows)), self.assertRaisesRegex(RuntimeError, "^Invalid D2 restored profile evidence"):
                self.invoke(transcript=rows)

    def test_process_failure_or_timeout_always_closes_roles(self):
        for error in (OSError("start"), subprocess.TimeoutExpired("synthetic", 26), KeyboardInterrupt()):
            with self.subTest(error=type(error)), self.assertRaises(type(error)):
                self.invoke(interrupted=error)
        for error in ("test-sentinel", "D2 restored profile failure: coach\ntest-sentinel"):
            with self.assertRaisesRegex(RuntimeError, r"^D2 restored profiles failed at child\.$"):
                self.invoke(error=error, code=1)
        for stage in ("coach", "coach-scope", "client-window", "coach-window"):
            with self.assertRaisesRegex(RuntimeError, rf"^D2 restored profiles failed at {stage}\.$"):
                self.invoke(error=f"D2 restored profile failure: {stage}\n", code=1)
        with self.assertRaisesRegex(RuntimeError, "^Invalid D2 restored profile evidence"):
            self.invoke(error="test-sentinel")

    def test_cleanup_failure_prevents_success(self):
        with self.assertRaisesRegex(RuntimeError, "физическая сессия"):
            self.invoke(closed="f")
