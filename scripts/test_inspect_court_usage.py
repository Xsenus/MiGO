import io
from pathlib import Path
import subprocess
import sys
import unittest
from unittest.mock import patch
from uuid import uuid4

import inspect_court_usage as audit


DAY = "2028-02-29"


def output(counts, n=1):
    return f'migo_usage_counts = "{DAY}|{n}|{counts}"\nmigo_usage_complete = "ok"'.encode()


class UsageAuditTests(unittest.TestCase):
    def test_capacity_excludes_repairs_but_not_resales_or_released_repairs(self):
        u = audit.parse_usage(output("123|20|10|2|100|1|15|0|0|0"), DAY, 1)
        self.assertTrue(u.consistent)
        self.assertIn("20 из 34", audit.report(u, DAY, 1))
        self.assertIn("игр — 100", audit.report(u, DAY, 1))
        empty = audit.parse_usage(output("0|0|0|0|0|0|0|0|0|0", 7), DAY, 7)
        self.assertIn("0 из 252", audit.report(empty, DAY, 7))
        self.assertIn("2028-03-06", audit.report(empty, DAY, 7))

    def test_mismatch_never_shows_reassuring_totals(self):
        for errors in ("1|0|0", "0|1|0", "0|0|1"):
            u = audit.parse_usage(output("2|1|0|0|1|0|1|" + errors), DAY, 1)
            self.assertFalse(u.consistent)
            text = audit.report(u, DAY, 1)
            self.assertIn("Итоги не подтверждены", text)
            self.assertNotIn("Часов брони", text)

    def test_wrong_range_missing_rows_and_impossible_totals(self):
        sample = output("4|2|1|1|0|1|0|0|0|0")
        for bad in (b"", sample[:-1], sample + sample, sample + b'migo_usage_complete = "bad"',
                    b"\n".join(reversed(sample.splitlines())), sample.replace(b"02-29", b"02-28"),
                    sample.replace(b"|1|4|", b"|7|4|"), sample.replace(b"|1|4|", b"|1|-4|"),
                    output("4|2|1|1|0|1|0|0|0"), output("4|2|1|1|0|1|0|0|0|0|0"),
                    output("4|2|3|1|0|1|0|0|0|0"), output("4|2|1|1|0|0|0|0|0|0"),
                    output("37|36|0|1|0|0|0|0|0|0"), output("4|2|1|1|0|1|2|0|0|0"),
                    output("4|2|1|1|0|1|1|4|0|0")):
            with self.subTest(bad=bad), self.assertRaises(ValueError):
                audit.parse_usage(bad, DAY, 1)

    def test_date_checked_before_copy(self):
        with patch.object(audit, "inspect_stopped") as opened:
            for start, n in (("2027-02-29", 1), ("20280229", 1), ("2028-02-29 12:00", 1),
                             ("9999-12-30", 7), (DAY, 0), (DAY, 8), (DAY, True)):
                with self.assertRaises(ValueError):
                    audit.inspect_usage(Path("saved"), start, n)
            opened.assert_not_called()

    def test_one_read_only_transaction_bound_to_installation(self):
        db = Path("copy/data")
        installation = uuid4()
        for version in (3, 5):
            state = dict(format=f"local-club/{version}", CLUB_INSTALLATION=installation.hex)
            with patch.object(audit, "inspect_stopped", side_effect=lambda _, read, **kw: read(db, state, {})), \
                    patch.object(subprocess, "run") as process:
                process.return_value.stdout = output("0|0|0|0|0|0|0|0|0|0", 7)
                self.assertTrue(audit.inspect_usage(Path("saved"), DAY, 7).consistent)
            args, kwargs = process.call_args
            self.assertEqual(args[0][:4], ["postgres", "--single", "-D", db])
            self.assertIn("default_transaction_read_only=on", args[0])
            self.assertTrue(kwargs["capture_output"] and kwargs["check"])
            sql = kwargs["input"]
            self.assertIn(b"REPEATABLE READ READ ONLY", sql)
            self.assertIn(f"format={version} AND id='{installation}'".encode(), sql)
            self.assertIn(b"DATE '2028-02-29' + 7", sql)
            self.assertEqual(sql.count(b"\n\n"), 1)
            self.assertLess(sql.index(b"COMMIT;"), sql.index(b"migo_usage_complete"))
            for token in (b"@days@", b"@start@", b"INSERT ", b"UPDATE ", b"DELETE ", b"CREATE ", b"GRANT "):
                self.assertNotIn(token, sql)

    def test_error_never_echoes_path_diagnostics_or_partial_output(self):
        with patch.object(sys, "argv", ["report", "--state-dir", "saved", "--date", DAY]), \
                patch.object(audit, "inspect_usage", side_effect=ValueError("private")), \
                patch("sys.stdout", new_callable=io.StringIO) as stdout, \
                patch("sys.stderr", new_callable=io.StringIO) as stderr:
            self.assertEqual(audit.main(), 1)
            self.assertFalse(stdout.getvalue())
            self.assertIn("Сверка не завершена", stderr.getvalue())
            self.assertNotIn("private", stderr.getvalue())
