import json
import os
from pathlib import Path
from tempfile import TemporaryDirectory
from types import SimpleNamespace
import unittest
from unittest.mock import Mock, patch

import club_state
import run_local_club as runner
from check_club_state import check_roster


class ReceiptReadTests(unittest.TestCase):
    def test_receipt_plan_does_not_accept_saved_clusters_or_start_services(self):
        args = SimpleNamespace(append_staff=None, staff_codes=None, database_only=True)
        with TemporaryDirectory() as d, patch.object(runner.subprocess, "run") as process:
            for other in ({"state": {"format": club_state.FORMAT}}, {"tariff_sites": True},
                          {"verify": lambda: None}, {"finance_pressure": "quiet"}):
                with self.assertRaisesRegex(ValueError, "Receipt timing"):
                    runner.run(args, {}, d, receipt_read=True, **other)
            args.database_only = False
            with self.assertRaisesRegex(ValueError, "Receipt timing"):
                runner.run(args, {}, d, receipt_read=True)
            args.database_only = True
            (Path(d) / "data").mkdir()
            with self.assertRaisesRegex(ValueError, "Receipt timing"):
                runner.run(args, {}, d, receipt_read=True)
            process.assert_not_called()


class NoticeOutageTests(unittest.TestCase):
    def test_outage_cannot_open_an_existing_club_or_reuse_another_fixture(self):
        args = SimpleNamespace(append_staff=None, staff_codes=None, database_only=True)
        with TemporaryDirectory(prefix="migo-outage-") as temp, patch.object(runner.sys, "platform", "linux"), \
                patch.object(runner.subprocess, "run") as process, patch.object(runner.subprocess, "Popen") as child:
            for other in ({"state": {"format": club_state.FORMAT}}, {"staff_check": True}, {"receipt_read": True},
                          {"finance_pressure": "quiet"}, {"verify": lambda: None}, {"cutover": True},
                          {"directory_checks": True}, {"recovery_fixture": lambda: None}):
                with self.subTest(other=other), self.assertRaisesRegex(ValueError, "Inbox outage"):
                    runner.run(args, {}, temp, notice_outage=True, **other)
            for option in ("staff_codes", "append_staff", "state_dir", "channel_links", "staff_roster"):
                with self.subTest(option=option), self.assertRaisesRegex(ValueError, "Inbox outage"):
                    runner.run(SimpleNamespace(**{**vars(args), option: "set"}), {}, temp, notice_outage=True)
            args.database_only = False
            with self.assertRaisesRegex(ValueError, "Inbox outage"):
                runner.run(args, {}, temp, notice_outage=True)
            args.database_only = True
            (Path(temp) / "data").mkdir()
            with self.assertRaisesRegex(ValueError, "Inbox outage"):
                runner.run(args, {}, temp, notice_outage=True)
            process.assert_not_called()
            child.assert_not_called()

    def test_restart_once_after_acknowledged_shutdown_even_if_worker_fails(self):
        for outcome in ("complete", "not-ready", "stopped", "failed", "timeout", "missing-independence"):
            with self.subTest(outcome=outcome), patch.object(runner.subprocess, "Popen") as proc, \
                    patch.object(runner, "stop_database") as stop, patch.object(runner.subprocess, "run") as start, \
                    patch.object(runner.selectors, "DefaultSelector") as selector, \
                    patch.object(runner.os, "read") as read, patch("builtins.print") as report:
                child = proc.return_value.__enter__.return_value
                child.wait.return_value = 1 if outcome == "failed" else 0
                child.poll.return_value = None if outcome in ("not-ready", "stopped", "timeout") else 0
                child.stdout.read.return_value = b""
                selector.return_value.__enter__.return_value.select.side_effect = [
                    True, True, outcome != "timeout", True, True]
                read.side_effect = [b"private" if outcome == "not-ready" else b"inbox ", b"ready\n",
                                    b"private" if outcome == "stopped" else b"inbox offline\n", b"inbox recovered\n",
                                    b"" if outcome == "missing-independence" else b"inbox independent\n"]
                def check():
                    runner.verify_inbox_restart(["fixture"], {}, {}, ["control"], ["start"], Path("data"))
                if outcome == "complete":
                    check()
                    self.assertEqual(report.call_count, 2)
                    self.assertIn("Inbox independence", report.call_args.args[0])
                else:
                    with self.assertRaises((RuntimeError, TimeoutError)) as error:
                        check()
                    self.assertNotIn("private", str(error.exception))
                    report.assert_not_called()
                if outcome == "not-ready":
                    stop.assert_not_called()
                    start.assert_not_called()
                else:
                    stop.assert_called_once_with(["control"], {}, observe_exit=Path("data"))
                    start.assert_called_once_with(["start"], env={}, check=True)
                    child.stdin.write.assert_called_once_with(b"stopped\n")
                if child.poll.return_value is None:
                    child.kill.assert_called_once()


class NoticeWatchTests(unittest.TestCase):
    def test_watch_is_explicit_and_never_inherited(self):
        with patch.dict(os.environ, {"CLUB_NOTICE_WAIT_MINUTES": "55"}):
            self.assertNotIn("CLUB_NOTICE_WAIT_MINUTES", runner.clean_environment())
        self.assertEqual(runner.notice_watch(SimpleNamespace()), {})
        self.assertEqual(runner.notice_watch(SimpleNamespace(notice_waiting_minutes=12)),
                         {"CLUB_NOTICE_WAIT_MINUTES": "12"})

    def test_invalid_or_non_interactive_watch_is_refused(self):
        for value in (0, -1, 2_147_483_648):
            with self.subTest(value=value), self.assertRaises(ValueError):
                runner.notice_watch(SimpleNamespace(notice_waiting_minutes=value))
        for mode in ("database_only", "link_staff", "unlink_staff", "tariff_sites", "check", "state_check",
                     "staff_check", "report_limit", "tariffs", "recovery_check", "channel_lab"):
            with self.subTest(mode=mode), self.assertRaises(ValueError):
                runner.notice_watch(SimpleNamespace(notice_waiting_minutes=1, **{mode: True}))


class StaffRosterTests(unittest.TestCase):
    def test_multiple_people_per_role(self):
        team = runner.staff_roster({"admin": ["А", "Б", "В"], "owner": ["Д", "Е"], "coach": ["Т"]})
        self.assertEqual([x[2] for x in team], ["Д", "Е", "А", "Б", "В", "Т"])

    def test_explicit_people_only(self):
        same = "Тёзка"
        team = runner.staff_roster({"people": [{"name": same, "roles": ["owner", "coach"]}],
                                    "finance": [same]})
        self.assertEqual(len(team), 2)
        self.assertEqual(team[1], (("owner", "coach"), "Владелец / Тренер", same))
        rows = runner.enrollment(team, ["a"*24, "b"*24])
        self.assertEqual([x["actor"] for x in rows], ["finance", "owner", "coach"])
        for field in ("identity", "digest"):
            self.assertEqual(rows[1][field], rows[2][field])
            self.assertNotEqual(rows[0][field], rows[1][field])
        self.assertNotIn("a"*24, str(rows))
        for roles in ([], ["coach", "coach"], ["guest"], ["owner", "coach"], None, "coach", [{}]):
            with self.subTest(roles=roles), self.assertRaises(ValueError):
                runner.staff_roster({"owner": [same], "people": [{"name": same, "roles": roles}]})
        for entry in (None, {}, {"name": same, "roles": ["coach"], "identity": "existing"}):
            with self.subTest(entry=entry), self.assertRaises(ValueError):
                runner.staff_roster({"owner": [same], "people": [entry]})

    def test_ambiguous_or_missing_assignment(self):
        for config in (None, {}, {"admin": ["А"]}, {"owner": [" "]}, {"owner": ["А", " а "]},
                       {"owner": "Б"}, {"owner": ["А"], "other": []}, {"owner": ["Кто\nКод"]}):
            with self.subTest(config=config), self.assertRaises(ValueError):
                runner.staff_roster(config)


class SavedRosterTests(unittest.TestCase):
    def test_only_order_and_exact_enrollment_may_change(self):
        coach = dict(person=5, name="Coach", role="coach", enabled=True, revision=1,
                     self=False, hours=[10, 14]*7, scheduleVersion=2)
        peer = dict(coach, person=6, name="Peer", enabled=False, revision=2)
        finance = dict(coach, person=7, role="finance", name="Finance", hours=None, scheduleVersion=None)
        original = [coach, peer, finance]
        added = dict(coach, person=9, name="Extra", hours=[9, 21]*7, scheduleVersion=1)
        check_roster(original, original[::-1])
        check_roster(original, [added, finance, peer, coach], extended=True)
        for field in (dict(name="Changed"), dict(role="owner"), dict(person=8), dict(enabled=True),
                      dict(revision=3), dict(hours=[11, 14]*7), dict(scheduleVersion=3), dict(self=True)):
            with self.subTest(field=field), self.assertRaises(AssertionError):
                check_roster(original, [coach, dict(peer, **field), finance])
        for rows in (original[:-1], [*original, peer], [*original, added], [coach, peer, peer]):
            with self.subTest(size=len(rows)), self.assertRaises(AssertionError):
                check_roster(original, rows)
        for rows in (original, [*original, dict(added, person=10)], [*original, added, added]):
            with self.subTest(size=len(rows)), self.assertRaises(AssertionError):
                check_roster(original, rows, extended=True)


class StaffLinkTests(unittest.TestCase):
    def setUp(self):
        directory = TemporaryDirectory()
        self.addCleanup(directory.cleanup)
        self.root = Path(directory.name).resolve() / "private"
        with club_state.installation(self.root, self.root.parent / "codes", runner.ROOT) as state:
            self.initial = state
            self.marker = self.root / "state.json"
            (self.root / "data").mkdir()
            (self.root / "data" / "PG_VERSION").write_text("18", encoding="ascii")
            club_state.private_file(self.marker, json.dumps(state))

    def test_require_intact_profile_and_installation(self):
        with club_state.installation(self.root, None, runner.ROOT) as state:
            club_state.publish_links(self.root, state, [{"id": 1}])
            current = club_state.reopen(self.root)
            self.assertEqual(current["staff_links"]["groups"], [{"id": 1}])
            with self.assertRaises(ValueError):
                club_state.publish_links(self.root, self.initial, [])
            self.marker.write_text(json.dumps(self.initial), encoding="utf-8")
            with self.assertRaisesRegex(ValueError, "Missing saved staff links"):
                club_state.reopen(self.root)
            for edit in (dict(CLUB_INSTALLATION="1"*32), dict(format="local-club/2"),
                         dict(staff_links=dict(current["staff_links"], groups=[])),
                         dict(staff_links=None)):
                self.marker.write_text(json.dumps(dict(current, **edit)), encoding="utf-8")
                with self.assertRaises(ValueError):
                    club_state.reopen(self.root)
            self.marker.write_text(json.dumps(current), encoding="utf-8")
            key = self.root / "staff-links.key"
            key.write_text("0"*64, encoding="ascii")
            with self.assertRaises(ValueError):
                club_state.reopen(self.root)
            key.unlink()
            with self.assertRaises(ValueError):
                club_state.reopen(self.root)

    def test_interrupted_publication_preserves_state(self):
        with club_state.installation(self.root, None, runner.ROOT) as state:
            before = self.marker.read_bytes()
            with patch.object(club_state.os, "replace", side_effect=OSError), self.assertRaises(OSError):
                club_state.publish_links(self.root, state, [{"id": 1}])
            self.assertTrue(self.marker.read_bytes() == before and club_state.reopen(self.root) == state)
            self.assertFalse(list(self.root.glob("*.tmp")))
            self.assertFalse((self.root / "staff-links.key").exists())
            club_state.publish_links(self.root, state, [{"id": 1}])
            linked = club_state.reopen(self.root)
            with patch.object(club_state.os, "replace", side_effect=OSError), self.assertRaises(OSError):
                club_state.publish_links(self.root, linked, [])
            self.assertTrue(club_state.reopen(self.root) == linked)

    def test_no_visible_input_fallback_or_implicit_confirmation(self):
        with patch.object(runner.sys.stdin, "isatty", return_value=False), self.assertRaises(ValueError):
            runner.link_inputs()
        with patch("builtins.input", side_effect=["", "LINK", "UNLINK", "LINK", "UNLINK"]), patch("builtins.print"):
            self.assertFalse(runner.confirm_links([], False))
            self.assertFalse(runner.confirm_links([], True))
            self.assertFalse(runner.confirm_links([], False))
            self.assertTrue(runner.confirm_links([], False))
            self.assertTrue(runner.confirm_links([], True))


class FinancePressureTests(unittest.TestCase):
    def test_isolated_pressure_mode_only(self):
        with TemporaryDirectory() as work, patch.object(runner.subprocess, "run") as process, \
                patch.object(runner, "port", return_value=12345):
            root = Path(work).resolve()
            for mode, flags, options in (
                    ("other", {}, {}),
                    ("quiet", {}, {"state": {}}),
                    ("quiet", {"database_only": False}, {}),
                    ("export", {"staff_codes": root / "staff"}, {}),
                    ("bounded", {"state_dir": root}, {}),
                    ("export", {"channel_links": True}, {}),
                    ("quiet", {}, {"report_limit": True}),
                    ("bounded", {}, {"tariff_sites": True})):
                args = SimpleNamespace(**dict({"database_only": True, "staff_codes": None,
                                               "append_staff": None}, **flags))
                with self.subTest(mode=mode, flags=flags, options=options), self.assertRaisesRegex(
                        ValueError, "new disposable database"):
                    runner.run(args, {}, root, finance_pressure=mode, **options)
            self.assertFalse((root / "data").exists())
            (root / "data").mkdir()
            args = SimpleNamespace(database_only=True, staff_codes=None, append_staff=None)
            with self.assertRaisesRegex(ValueError, "new disposable database"):
                runner.run(args, {}, root, finance_pressure="export")
            process.assert_not_called()


class LocalReadinessTests(unittest.TestCase):
    def test_timeout_is_shared_by_all_attempts(self):
        elapsed = [0.0]
        child = Mock()
        child.poll.return_value = None
        opener = Mock()

        def advance(duration):
            elapsed[0] += duration

        def stalled(request, timeout):
            advance(timeout)
            raise TimeoutError()

        opener.open.side_effect = stalled
        with patch.object(runner.time, "monotonic", lambda: elapsed[0]), \
                patch.object(runner.time, "sleep", advance), \
                patch.object(runner.urllib.request, "build_opener", return_value=opener):
            with self.assertRaisesRegex(RuntimeError, "unavailable"):
                runner.wait_ready(child, "http://127.0.0.1:3137/club", timeout=3.0)
        self.assertAlmostEqual(elapsed[0], 3.0)
        self.assertEqual(opener.open.call_count, 2)

    def test_closed_process_cannot_pass_readiness(self):
        child = Mock()
        child.poll.return_value = 1
        with self.assertRaisesRegex(RuntimeError, "exited"):
            runner.wait_ready(child, "http://127.0.0.1:3137/club")

    def test_redirect_is_not_followed(self):
        redirect = runner.DirectOnly()
        self.assertIsNone(redirect.redirect_request(None, None, 307, "Temporary", {}, "https://example.invalid"))
