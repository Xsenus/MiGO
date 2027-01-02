"""Контракт вывода C7 проверяется независимо от прогона PostgreSQL."""

from subprocess import CompletedProcess
import unittest

from persistent_move_receipt_proof import verified_move_race


PREFIX = ("Persistent receipt 105-05C7: four rows share one PostgreSQL PID/XID; "
          "pending invisible to independent scoped LOGIN, server rejected COMMIT rolls back all, "
          "actual session expiry after all four writes yields PostWriteAccessDenied and full rollback, "
          "one fresh COMMIT, ")
EXPECTED = (PREFIX + "three concurrent writers waited; exact replay, intent conflict and stale revision verified, "
            "no extra effects, RLS and durable dedup verified.")


class MoveRaceEvidenceTests(unittest.TestCase):
    def test_one_exact_report(self):
        for ending in ("\n", "\r\n"):
            self.assertEqual(verified_move_race(CompletedProcess([], 0, EXPECTED + ending, "")), EXPECTED)

    def test_missing_old_duplicate_or_damaged_report(self):
        old = PREFIX + "no effect on replay/reconcile/stale/FK/revocation, RLS and durable dedup verified."
        for stdout in ("", old, PREFIX, EXPECTED + "\n" + EXPECTED, EXPECTED + "\n" + old,
                       EXPECTED.replace("three", "two"), " " + EXPECTED, EXPECTED + " "):
            with self.subTest(stdout=stdout), self.assertRaises(RuntimeError):
                verified_move_race(CompletedProcess([], 0, stdout, ""))

    def test_failed_child_and_untrusted_output(self):
        marker = "private-fixture-sentinel"
        for code, stdout in ((1, EXPECTED), (0, EXPECTED + marker)):
            with self.assertRaises(RuntimeError) as error:
                verified_move_race(CompletedProcess([], code, stdout, "Persistent receipt: " + marker))
            self.assertNotIn(marker, str(error.exception))
