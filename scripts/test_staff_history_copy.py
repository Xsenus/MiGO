from pathlib import Path
import subprocess
import unittest
from unittest.mock import patch
from uuid import uuid4

import upgrade_local_club as copy


class StaffHistoryCopyTests(unittest.TestCase):
    def test_only_one_route(self):
        for version in (3, 5):
            self.assertEqual(copy.route(False, False, history_format=version), (version, version))
            for option in ("accounts", "channels", "login_settings", "device_format", "reissue_format",
                           "recovery", "pay_format", "statement_format"):
                flags = dict(accounts=False, channels=False, history_format=version)
                flags[option] = version if option.endswith("_format") else True
                with self.subTest(version=version, option=option), self.assertRaises(ValueError):
                    copy.route(**flags)
        for version in (0, 2, 4, 6, "3"):
            with self.assertRaises(ValueError):
                copy.route(False, False, history_format=version)

    def test_one_transaction_and_no_backfill(self):
        for version in (3, 5):
            identity = str(uuid4())
            result = subprocess.CompletedProcess([], 0, stdout=b'migo_upgrade_complete = "ok"')
            with patch.object(subprocess, "run", return_value=result) as single:
                self.assertEqual(copy.migrate(Path("data"), identity, {}, channels=False, history_format=version), {})
            single.assert_called_once()
            sql = single.call_args.kwargs["input"].decode()
            self.assertIn(f"format={version} AND id='{identity}'", sql)
            self.assertEqual(sql.count("\n\n"), 1)
            self.assertNotIn("-- include ", sql)
            self.assertEqual(sql.count("CREATE ROLE "), 1)
            self.assertEqual(sql.count("CREATE TABLE "), 1)
            self.assertIn("CREATE TABLE club.history_policy", sql)
            self.assertIn("CREATE FUNCTION club.staff_history", sql)
            self.assertNotIn("INSERT INTO", sql)
            self.assertNotIn("UPDATE club.staff", sql)
            self.assertLess(sql.index("BEGIN;"), sql.index("CREATE ROLE "))
            self.assertLess(sql.index("CREATE FUNCTION club.staff_history"), sql.index("COMMIT;"))
            self.assertLess(sql.index("COMMIT;"), sql.index("migo_upgrade_complete"))

    def test_upgrade_requires_positive_acknowledgement(self):
        result = subprocess.CompletedProcess([], 0, stdout=b"", stderr=b"")
        with patch.object(subprocess, "run", return_value=result), self.assertRaises(ValueError):
            copy.migrate(Path("data"), str(uuid4()), {}, channels=False, history_format=5)
