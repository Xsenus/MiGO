import io
import json
from pathlib import Path
import subprocess
import sys
from tempfile import TemporaryDirectory
import unittest
from unittest.mock import patch
from uuid import uuid4

import inspect_disputes as audit
from check_club_discrepancies import check_audit_files, decision_audit_command
from check_club_upgrade import snapshot
from club_state import installation, private_file
from run_local_club import ROOT, clean_environment


def output(counts):
    return b'migo_dispute_totals = "' + counts + b'"\nmigo_dispute_complete = "ok"'


class AuditSourceTests(unittest.TestCase):
    def setUp(self):
        root = TemporaryDirectory()
        self.addCleanup(root.cleanup)
        self.source = Path(root.name) / "synthetic"
        self.data = self.source / "data" / "base"
        self.data.mkdir(parents=True)
        self.original = self.data / "example-private"
        self.original.write_bytes(b"fixture")
        self.before = snapshot(self.source)

    def test_busy_club_refuses_real_command_before_creating_a_copy(self):
        club = self.source.parent.resolve() / "busy"
        with installation(club, club.parent / "codes", ROOT) as state:
            (club / "data").mkdir()
            (club / "data" / "PG_VERSION").write_text("18", encoding="ascii")
            private_file(club / "state.json", json.dumps(state))
        run = subprocess.run

        def while_locked(*args, **kwargs):
            with self.assertRaises((PermissionError, BlockingIOError)), installation(club, None, ROOT):
                self.fail("launcher lock missing")
            return run(*args, **kwargs)

        with patch.object(subprocess, "run", side_effect=while_locked) as command:
            decision_audit_command(club, clean_environment(), phase="locked")
        command.assert_called_once()
        with installation(club, None, ROOT) as reopened:
            self.assertEqual(reopened, state)

    def test_locked_source_same_size_change_fails_without_exposing_names(self):
        check_audit_files(self.source, self.before, "locked")
        self.original.write_bytes(b"changed")
        with self.assertRaises(AssertionError) as error:
            check_audit_files(self.source, self.before, "locked")
        self.assertEqual(str(error.exception), "Decision audit locked: source=base-modified=1, remaining copies=0")

    def test_copy_alone_fails_and_is_not_removed_by_the_check(self):
        leftover = self.source.parent / ".migo-disputes-synthetic"
        leftover.mkdir()
        with self.assertRaises(AssertionError) as error:
            check_audit_files(self.source, self.before, "report")
        self.assertEqual(str(error.exception), "Decision audit report: source=unchanged, remaining copies=1")
        self.assertTrue(leftover.is_dir())

    def test_both_failures_retain_each_signal(self):
        (self.source.parent / ".migo-disputes-example").mkdir()
        (self.source / "postgres.log").write_bytes(b"fixture")
        self.original.rename(self.source / "other-private")
        with self.assertRaises(AssertionError) as error:
            check_audit_files(self.source, self.before, "legacy")
        self.assertEqual(str(error.exception),
                         "Decision audit legacy: source=base-removed=1, installation-added=1, "
                         "server-log-added=1, remaining copies=1")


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
