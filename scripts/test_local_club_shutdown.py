"""The offline verifier must start after the entire Linux server process exits."""

import os
from pathlib import Path
import selectors
import subprocess
import sys
from tempfile import TemporaryDirectory
import unittest
from unittest.mock import patch

from run_local_club import stop_database


class LocalClubShutdownTests(unittest.TestCase):
    def setUp(self):
        root = TemporaryDirectory()
        self.addCleanup(root.cleanup)
        self.folder = Path(root.name)
        self.pid = self.folder / "postmaster.pid"
        self.pid.write_bytes(b"3232\nstand\n")
        self.control = ["pg_ctl", "-D", self.folder, "-w"]
        self.command = [*self.control, "-m", "fast", "stop"]

    def test_normal_shutdown_needs_no_process_observer(self):
        with patch.object(subprocess, "run") as stop, patch.object(os, "pidfd_open", create=True) as observer:
            stop_database(self.control, {})
            stop.assert_called_once_with(self.command, env={}, check=True)
            observer.assert_not_called()

    def test_observer_failure_still_stops_the_database_and_prevents_snapshot(self):
        with patch.object(os, "pidfd_open", create=True, side_effect=OSError), patch.object(subprocess, "run") as stop:
            with self.assertRaises(OSError):
                stop_database(self.control, {}, observe_exit=self.folder)
            stop.assert_called_once_with(self.command, env={}, check=True)

    def test_do_not_ignore_missing_exit_or_failed_shutdown(self):
        for failed in (False, True):
            with self.subTest(failed=failed), patch.object(os, "pidfd_open", create=True, return_value=16) as observe, \
                    patch.object(os, "close") as close, patch.object(selectors, "DefaultSelector") as selector, \
                    patch.object(subprocess, "run") as stop:
                watcher = selector.return_value.__enter__.return_value
                watcher.select.return_value = []
                if failed:
                    stop.side_effect = subprocess.CalledProcessError(1, "pg_ctl")
                with self.assertRaises(subprocess.CalledProcessError if failed else TimeoutError):
                    stop_database(self.control, {}, observe_exit=self.folder)
                observe.assert_called_once_with(3232)
                watcher.register.assert_called_once_with(16, selectors.EVENT_READ)
                stop.assert_called_once_with(self.command, env={}, check=True)
                if failed:
                    watcher.select.assert_not_called()
                else:
                    watcher.select.assert_called_once_with(timeout=10)
                close.assert_called_once_with(16)
                selector.return_value.__exit__.assert_called_once()

    @unittest.skipUnless(sys.platform == "linux", "Linux process descriptor")
    def test_last_log_line_after_pid_removal_precedes_snapshot(self):
        # The synthetic writer can only append after the fake pg_ctl removes
        # the PID file. No database or fixed sleep is needed to order the events.
        script = """
import sys
from pathlib import Path
sys.stdin.buffer.read()
assert not Path("postmaster.pid").exists()
Path("postgres.log").write_bytes(b"stopped")
"""
        with subprocess.Popen([sys.executable, "-c", script], cwd=self.folder, stdin=subprocess.PIPE) as writer:
            self.pid.write_text(f"{writer.pid}\n", encoding="ascii")

            def shutdown(*args, **kwargs):
                self.pid.unlink()
                writer.stdin.close()

            try:
                with patch.object(subprocess, "run", side_effect=shutdown):
                    stop_database(self.control, {}, observe_exit=self.folder)
                self.assertEqual((self.folder / "postgres.log").read_bytes(), b"stopped")
                self.assertEqual(writer.wait(timeout=2), 0)
            finally:
                writer.stdin.close()
                if writer.poll() is None:
                    writer.kill()
