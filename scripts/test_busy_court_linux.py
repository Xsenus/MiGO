"""Offline controller tests. No PostgreSQL or child process is started."""
from contextlib import contextmanager, ExitStack
from pathlib import Path
import subprocess
import unittest
from unittest.mock import Mock, patch

import probe_busy_court_linux as linux
from probe_busy_court import check_report
from test_busy_court_report import fixture


def report():
    return "\n".join([*fixture()[:-1], "Busy court: profile closed"]) + "\n"


class MigratedCourtTests(unittest.TestCase):
    def test_only_known_diagnostics_reach_ci(self):
        def message(value, code=1):
            result = subprocess.CompletedProcess([], code, "test-sentinel", value)
            return linux.child_failure(result)

        self.assertEqual("catalog (42501/12)", message("Busy court failed at catalog (42501/12)\n"))
        self.assertEqual("private socket (cluster identity)",
                         message("Busy court failed at private socket (cluster identity)"))
        for raw in ("test-sentinel", "Busy court failed at test-sentinel (unexpected decision)",
                    "Busy court failed at catalog (test-sentinel)", "Busy court failed at catalog (42501/12)\ntest-sentinel"):
            for code in (1, 2, 3):
                with self.subTest(code=code):
                    self.assertNotIn("test-sentinel", message(raw, code))

    def test_private_socket_diagnostics_exclude_server_paths(self):
        def message(detail):
            return linux.child_failure(subprocess.CompletedProcess(
                [], 1, "", f"Busy court failed at temporary directory ({detail})\n"))

        self.assertEqual("temporary directory (private socket directory)", message("private socket directory"))
        self.assertEqual("temporary directory (check failed)", message("private socket directory /tmp/test-sentinel"))
        self.assertEqual("temporary directory (42501/0)", message("42501/0"))

    def test_driver_teardown_is_distinct_from_cluster_cleanup(self):
        check_report(report(), migrated=True)
        with self.assertRaises(RuntimeError):
            check_report(report())
        with self.assertRaises(RuntimeError):
            check_report("\n".join(fixture()), migrated=True)
        rows = report().splitlines()
        for i in range(len(rows)):
            with self.subTest(line=i), self.assertRaises(RuntimeError):
                check_report("\n".join(rows[:i] + rows[i+1:]), migrated=True)

    def test_migrations_precede_observation(self):
        calls = []
        db = Mock(spec=linux.Database)
        db.bootstrap.side_effect = lambda: calls.append("bootstrap")
        db.migrate.side_effect = lambda *a, **kw: calls.append("baseline")
        db.assert_migrator_revoked.side_effect = lambda: calls.append("closed")
        order = ["apply_catalog", "fixture_roles", "apply_sessions", "install_extension", "apply_ledger",
                 "apply_confirm", "apply_availability", "apply_hold", "apply_promotion", "apply_holder"]
        with ExitStack() as stack:
            for name in order:
                stack.enter_context(patch.object(linux, name, side_effect=lambda *a, key=name: calls.append(key)))
            linux.migrate(db)
        self.assertEqual(["bootstrap", "baseline", *order, "closed"], calls)
        db.migrate.assert_called_once_with("dotnet", linux.MIGRATOR, prove_failure=False)

    def invoke(self, *, status=0, stdout=None, markers=("1", "1", "1"), profile="t"):
        db = Mock(spec=linux.Database, socket=Path("test"), env={}, owner_password="synthetic-marker")
        db.bootstrap_sql.return_value = profile
        child = subprocess.CompletedProcess([], status, report() if stdout is None else stdout, "synthetic-marker")
        with patch("builtins.print"), patch.object(linux, "cluster_marker", side_effect=markers), \
                patch.object(linux, "migrate"), \
                patch.object(linux.subprocess, "run", return_value=child) as start:
            linux.observe(db)
        start.assert_called_once()
        self.assertEqual(["dotnet", linux.SCHEDULE_READ_PROBE, "--busy-court-migrated", db.socket],
                         start.call_args.args[0])
        self.assertEqual("synthetic-marker\n", start.call_args.kwargs["input"])
        self.assertEqual({}, start.call_args.kwargs["env"])
        self.assertTrue(start.call_args.kwargs["capture_output"])
        db.assert_migrator_revoked.assert_called_once()
        db.bootstrap_sql.assert_called_once()

    def test_independent_check_after_child(self):
        self.invoke()

    def test_cluster_identity_failure_child_failure_or_leftover_access(self):
        for args in ({"markers": ("1", "2")}, {"markers": ("1", "1", "2")}, {"status": 1},
                     {"stdout": "synthetic-marker"}, {"profile": "f"}):
            with self.subTest(args=args):
                with self.assertRaises(RuntimeError) as caught:
                    self.invoke(**args)
                self.assertNotIn("synthetic-marker", str(caught.exception))

    def test_shutdown_and_removal_even_on_failed_observation(self):
        stopped = []

        @contextmanager
        def server():
            try:
                yield
            finally:
                stopped.append(True)

        with patch.object(linux, "Database") as database, \
                patch.object(linux, "observe", side_effect=RuntimeError("observation")):
            database.return_value.start.side_effect = server
            with self.assertRaisesRegex(RuntimeError, "observation"):
                linux.run()
            self.assertEqual([True], stopped)
            self.assertFalse(database.call_args.args[1].exists())

    def test_no_arguments_accepted(self):
        with patch.object(linux.sys, "argv", ["probe", "--address"]), patch.object(linux, "run") as run:
            with self.assertRaises(SystemExit):
                linux.main()
            run.assert_not_called()


if __name__ == "__main__":
    unittest.main()
