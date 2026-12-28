"""Check the temporary controller boundary without starting a service."""
from pathlib import Path
from types import SimpleNamespace
import unittest
from unittest.mock import patch

from check_recovery_restart import TemporaryClub
from club_state import CHANNEL_FORMAT, FORMAT
from run_local_club import run


class RecoveryRestartTests(unittest.TestCase):
    def setUp(self):
        self.root = Path("synthetic").resolve()
        self.client = TemporaryClub(self.root, "Max")
        self.state = {"format": CHANNEL_FORMAT, "CLUB_INSTALLATION": "first"}

    def test_controller_cannot_be_adopted(self):
        with self.assertRaises(ValueError):
            self.client.check(self.root, "first", True)
        self.client.check(self.root, "first", False)
        self.client.registration = "synthetic"
        for root, club, resume in ((self.root.parent, "first", True), (self.root, "second", True),
                                   (self.root, "first", False)):
            with self.subTest(root=root, club=club, resume=resume), self.assertRaises(ValueError):
                self.client.check(root, club, resume)
        self.client.check(self.root, "first", True)

    def test_launcher_refuses_unrelated_modes_before_starting_postgres(self):
        defaults = dict(state_dir=None, staff_codes=None, append_staff=None, database_only=False,
                        recovery_check=True, check=False, channel_check=False)
        self.client.check(self.root, "first", False)
        self.client.registration = "synthetic"
        for args, flags in ((dict(state_dir=self.root), {}), (dict(append_staff="other"), {}),
                            (dict(database_only=True), {}), (dict(recovery_check=False), {}),
                            ({}, dict(verify=None)), ({}, dict(verify_upgrade=True)),
                            ({}, dict(state=None)), ({}, dict(state=dict(self.state, format=FORMAT))),
                            ({}, dict(recovery_fixture=self.client.configure))):
            options = SimpleNamespace(**(defaults | args))
            context = dict(state=self.state, verify=lambda *_: None, recovery_restart=self.client)
            with self.subTest(options=args, flags=list(flags)), patch("run_local_club.subprocess.run") as start:
                with self.assertRaisesRegex(ValueError, "isolated test installation"):
                    run(options, {}, self.root, **(context | flags))
                start.assert_not_called()
