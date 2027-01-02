import io
from pathlib import Path
import subprocess
import sys
import unittest
from unittest.mock import patch
from uuid import uuid4

import inspect_refunds as check
from run_local_club import ROOT


def output(counts):
    return b'migo_refund_totals = "' + counts + b'"\nmigo_refund_complete = "ok"'


class RefundSnapshotTests(unittest.TestCase):
    def test_validate_three_totals_and_display_only_matched_money(self):
        totals = check.parse_totals(output(b"4|1|1|1|1|5|1|1|2|1|120000|20000|50001|49999"))
        self.assertEqual(totals.orders, 4)
        self.assertEqual(totals.remainder, 49999)
        report = check.report(totals)
        for text in ("1 200,00 ₽", "200,00 ₽", "500,01 ₽", "499,99 ₽", "Ответ неизвестен — 1"):
            self.assertIn(text, report)
        self.assertEqual(check.parse_totals(output(b"|".join([b"0"] * 14))), check.Totals(*([0] * 14)))
        drift = check.parse_totals(output(b"1|0|1|0|0|0|0|0|0|0|0|0|0|0"))
        self.assertEqual(drift.balance, 1)

    def test_refuse_missing_duplicate_or_inconsistent_counts_instead_of_reporting_zero(self):
        sample = output(b"1|1|0|0|0|1|0|0|1|0|120000|0|35000|85000")
        for bad in (b"", sample * 2, sample.splitlines()[0], sample.splitlines()[1],
                    b"\n".join(reversed(sample.splitlines())), sample.replace(b"1|1|", b"2|1|"),
                    sample.replace(b"120000", b"119999"), sample.replace(b"35000", b"-35000"),
                    sample.replace(b"|1|0|120000", b"|0|0|120000"),
                    sample.replace(b"120000", b"120000|0"),
                    output(b"1|0|1|0|0|1|0|0|1|0|500|0|500|0"),
                    output(b"1|1|0|0|0|1|0|0|0|1|500|0|500|0")):
            with self.subTest(bad=bad), self.assertRaises(ValueError):
                check.parse_totals(bad)

    def test_offline_snapshot_is_read_only_even_on_a_legacy_installation(self):
        state = dict(format="local-club/3", CLUB_INSTALLATION=uuid4().hex)
        db = Path("example/data")
        with patch.object(subprocess, "run") as process:
            process.return_value.stdout = output(b"1|1|0|0|0|1|0|1|0|0|120000|120000|0|0")
            self.assertEqual(check.inspect_copy(db, state, {}).reserved, 120000)
        args, kwargs = process.call_args
        self.assertEqual(args[0][:4], ["postgres", "--single", "-D", db])
        self.assertIn("default_transaction_read_only=on", args[0])
        self.assertTrue(kwargs["capture_output"] and kwargs["check"])
        sql = kwargs["input"]
        self.assertIn(b"REPEATABLE READ READ ONLY", sql)
        self.assertIn(b"format=3", sql)
        self.assertIn(b"f.amount=r.amount", sql)
        self.assertEqual(sql.count(b"\n\n"), 1)
        self.assertLess(sql.index(b"COMMIT;"), sql.index(b"migo_refund_complete"))
        for token in (b"-- include", b"@", b"CREATE ", b"UPDATE ", b"INSERT ", b"DELETE ",
                      b"reserve_refund(", b"resolve_refund(", b"refund_ledger_ok("):
            self.assertNotIn(token, sql)

    def test_refuse_unsafe_paths_and_do_not_print_raw_diagnostics(self):
        with patch.object(subprocess, "run") as process:
            for path in (Path("saved"), ROOT / "saved", ROOT / ".." / "outside"):
                with self.assertRaises(ValueError):
                    check.inspect_refunds(path)
            process.assert_not_called()
        with patch.object(sys, "argv", ["report", "--state-dir", "saved"]), \
                patch.object(check, "inspect_refunds", side_effect=ValueError("private")), \
                patch.object(sys, "stdout", new_callable=io.StringIO) as out, \
                patch.object(sys, "stderr", new_callable=io.StringIO) as err:
            self.assertEqual(check.main(), 1)
            self.assertFalse(out.getvalue())
            self.assertNotIn("private", err.getvalue())
            self.assertIn("Сверка не завершена", err.getvalue())
