import io
from pathlib import Path
import subprocess
import sys
import unittest
from unittest.mock import patch
from uuid import uuid4

import inspect_disputes as audit
from run_local_club import ROOT


def output(counts):
    return b'migo_dispute_totals = "' + counts + b'"\nmigo_dispute_complete = "ok"'


class DecisionAuditTests(unittest.TestCase):
    def test_decisions_are_distinct_from_records_and_unresolved_are_counted_once(self):
        totals = audit.parse_totals(output(b"2|0|1|1|13|12|1|0|0|0|0"))
        self.assertEqual((totals.bookings, totals.seats, totals.unresolved), (1, 1, 0))
        self.assertIn("за всю историю — 13", audit.report(totals))
        mixed = audit.parse_totals(output(b"3|1|4|3|9|2|1|3|1|1|1"))
        self.assertEqual((mixed.invalid_policies, mixed.unresolved), (1, 6))
        self.assertEqual(audit.parse_totals(output(b"0|0|0|0|0|0|0|0|0|0|0")), audit.Totals(*([0] * 11)))

    def test_never_present_broken_totals_as_success_or_empty(self):
        sample = output(b"2|0|1|1|2|1|1|0|0|0|0")
        for bad in (b"", sample[:-1], sample + sample, sample + b'migo_dispute_complete = "bad"',
                    b"\n".join(reversed(sample.splitlines())), sample.replace(b"2|0", b"2|-1", 1),
                    sample.replace(b"2|0", b"2|3", 1), sample.replace(b"1|1|2", b"1|2|2"),
                    sample.replace(b"1|1|2", b"0|0|2"), sample.replace(b"2|0", b"0|0", 1),
                    sample.replace(b"2|0", b"2|2", 1), sample.replace(b"1|1|2", b"1|1|3"),
                    sample.replace(b"1|1|2", b"1|1|2|0")):
            with self.subTest(bad=bad), self.assertRaises(ValueError):
                audit.parse_totals(bad)

    def test_copy_uses_one_read_only_transaction_on_the_expected_installation(self):
        db = Path("test/data")
        installation = uuid4()
        for version in (3, 5):
            state = dict(format=f"local-club/{version}", CLUB_INSTALLATION=installation.hex)
            with patch.object(subprocess, "run") as process:
                process.return_value.stdout = output(b"0|0|1|0|1|1|0|0|0|0|0")
                self.assertEqual(audit.inspect_copy(db, state, {}).owner, 1)
            args, kwargs = process.call_args
            self.assertEqual(args[0][:4], ["postgres", "--single", "-D", db])
            self.assertIn("default_transaction_read_only=on", args[0])
            self.assertTrue(kwargs["capture_output"] and kwargs["check"])
            sql = kwargs["input"]
            self.assertIn(b"REPEATABLE READ READ ONLY", sql)
            self.assertIn(f"format={version} AND id='{installation}'".encode(), sql)
            self.assertEqual(sql.count(b"\n\n"), 1)
            self.assertLess(sql.index(b"COMMIT;"), sql.index(b"migo_dispute_complete"))
            for token in (b"@", b"INSERT ", b"UPDATE ", b"DELETE ", b"CREATE ", b"GRANT ", b"club.dispute_snapshot("):
                self.assertNotIn(token, sql)

    def test_paths_and_failure_never_disclose_partial_results(self):
        with patch.object(subprocess, "run") as process:
            for path in (Path("saved"), ROOT / "saved", ROOT / ".." / "outside"):
                with self.assertRaises(ValueError):
                    audit.inspect_disputes(path)
            process.assert_not_called()
        with patch.object(sys, "argv", ["report", "--state-dir", "saved"]), \
                patch.object(audit, "inspect_disputes", side_effect=ValueError("private")), \
                patch.object(sys, "stdout", new_callable=io.StringIO) as out, \
                patch.object(sys, "stderr", new_callable=io.StringIO) as err:
            self.assertEqual(audit.main(), 1)
            self.assertFalse(out.getvalue())
            self.assertNotIn("private", err.getvalue())
            self.assertIn("Сверка не завершена", err.getvalue())

    def test_policy_alert_alone_fails_the_check(self):
        with patch.object(sys, "argv", ["report", "--state-dir", "saved"]), \
                patch.object(audit, "inspect_disputes", return_value=audit.Totals(2, 1, *([0] * 9))), \
                patch.object(sys, "stdout", new_callable=io.StringIO):
            self.assertEqual(audit.main(), 3)
