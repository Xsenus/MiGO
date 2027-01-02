import json
from pathlib import Path
import subprocess
from tempfile import TemporaryDirectory
import unittest
from unittest.mock import patch

from club_state import installation, private_file, publish_links, reopen
import check_club_upgrade as checks
import upgrade_local_club as copy


class UpgradeTests(unittest.TestCase):
    def test_existing_report_upgrade_scripts_keep_the_original_sql(self):
        # Before adding opt-in pagination to fresh clubs. Hash the whole assembled
        # SQL, including grants, old signatures and projection comparisons.
        from hashlib import sha256
        scripts = (copy.finance_upgrade(), copy.finance_upgrade(legacy=True),
                   copy.owner_summary_upgrade(), copy.owner_summary_upgrade(legacy=True), copy.journal_upgrade())
        self.assertEqual([sha256(script.encode("utf-8")).hexdigest() for script in scripts], [
            "c5ef68ad7544ac665cc3e8ea99ea627f24985d621898c46a6592ff7cc6b159e4",
            "db37ae8c27ef25042e929fbc8bf279d9d6050937092d638cbdc5bfba427bd957",
            "5e9044fb3f2949cf401f94f595ac40bc22fde545f6ec51807cce58b115eaa3f2",
            "4bd09bb670f6363c9b435baf1334e5afd7a057130191564892242741a7f9e68b",
            "37c6949774aea585ee131562dc716ab7c976635e448ec12ee4c55dbb5cd46902",
        ])

    def setUp(self):
        temp = TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name).resolve()
        version = patch.object(subprocess, "check_output", return_value=b"postgres (PostgreSQL) 18.0")
        version.start()
        self.addCleanup(version.stop)
        self.source = self.root / "source"
        self.dest = self.root / "destination"
        self.db = self.source / "data"
        with installation(self.source, self.root / "codes", copy.ROOT, channels=True) as state:
            self.db.mkdir()
            (self.db / "pg_tblspc").mkdir()
            (self.db / "PG_VERSION").write_text("18")
            (self.db / "postgresql.conf").write_text("max_connections = 100\n")
            (self.db / "postgresql.auto.conf").write_text("# initdb\n")
            (self.db / "pg_hba.conf").write_text("host all all 127.0.0.1/32 scram-sha-256\n")
            self.state = dict(state, format="local-club/4")
            self.marker = self.source / "state.json"
            private_file(self.marker, json.dumps(self.state))

    def refused(self):
        with patch.object(copy, "migrate") as migrate, self.assertRaises((ValueError, OSError)):
            copy.upgrade(self.source, self.dest)
        migrate.assert_not_called()
        self.assertFalse(self.dest.exists())
        self.assertFalse(list(self.root.glob(".migo-copy-*")))

    def test_repeat_refusal_detects_partial_changes(self):
        for fault, detail in (("modified", "changed the upgraded club"),
                              ("published", "published another copy"),
                              ("staged", "left a staging directory")):
            with self.subTest(fault=fault), TemporaryDirectory(dir=self.root) as temp:
                club = Path(temp) / "upgraded"
                club.mkdir()
                marker = club / "file"
                marker.write_bytes(b"before")

                def refuse(source, destination, *, recovery):
                    if fault == "modified":
                        marker.write_bytes(b"after!")
                    elif fault == "published":
                        destination.mkdir()
                    else:
                        (source.parent / ".migo-copy-test").mkdir()
                    raise ValueError("Already installed")

                with patch.object(checks, "upgrade", side_effect=refuse), self.assertRaisesRegex(AssertionError, detail):
                    checks.check_repeat_refused(club, recovery=True)

    def test_locked_or_running(self):
        with installation(self.source, None, copy.ROOT):
            self.refused()
        (self.db / "postmaster.pid").touch()
        self.refused()

    def test_unsupported_format(self):
        for version in (2, 3, 5, 6):
            with self.subTest(version=version):
                self.marker.write_text(json.dumps(dict(self.state, format=f"local-club/{version}")))
                self.refused()

    def test_require_exact_flags_for_each_source(self):
        with patch.object(copy, "migrate") as migrate:
            with self.assertRaises(ValueError):
                copy.upgrade(self.source, self.dest, channels=True)
            for channels in (True, False):
                with self.assertRaises(ValueError):
                    copy.upgrade(self.source, self.dest, accounts=True, channels=channels)
            plain = {k: v for k, v in self.state.items() if k not in copy.CHANNEL_PASSWORDS}
            for version in (2, 3):
                self.marker.write_text(json.dumps(dict(plain, format=f"local-club/{version}")))
                with self.assertRaises(ValueError):
                    copy.upgrade(self.source, self.dest)
                if version == 2:
                    with self.assertRaises(ValueError):
                        copy.upgrade(self.source, self.dest, channels=True)
                else:
                    for channels in (True, False):
                        with self.assertRaises(ValueError):
                            copy.upgrade(self.source, self.dest, accounts=True, channels=channels)
            migrate.assert_not_called()
        self.assertFalse(self.dest.exists())

    def test_upgrade_v2_never_enables_channels_by_default(self):
        old = {k: v for k, v in self.state.items() if k not in copy.CHANNEL_PASSWORDS}
        old["format"] = "local-club/2"
        self.marker.write_text(json.dumps(old))
        with patch.object(copy, "migrate", return_value={}), patch.object(subprocess, "run"), \
                patch.object(copy, "run") as verify:
            self.assertEqual(copy.upgrade(self.source, self.dest, accounts=True), 3)
        verify.assert_called_once()
        expected = dict(old, format="local-club/3")
        self.assertEqual(verify.call_args.kwargs["state"], expected)
        self.assertEqual(reopen(self.dest), expected)
        self.assertEqual(reopen(self.source), old)

    def test_login_settings_require_existing_channels(self):
        for flags in ({}, {"channels": True}, {"accounts": True}):
            with self.assertRaises(ValueError):
                copy.upgrade(self.source, self.dest, login_settings=True, **flags)
        self.assertFalse(self.dest.exists())

    def test_sessions_preserve_format_and_require_separate_copy(self):
        for flags in ({"login_settings": True}, {"accounts": True}, {"channels": True}):
            with self.assertRaises(ValueError):
                copy.route(device_format=3, **dict({"channels": False, "accounts": False}, **flags))
        with self.assertRaises(ValueError):
            copy.route(False, False, device_format=4)
        result = subprocess.CompletedProcess([], 0, stdout=b'migo_upgrade_complete = "ok"')
        with patch.object(subprocess, "run", return_value=result) as process:
            for version in (3, 5):
                extra = copy.migrate(self.db, self.state["CLUB_INSTALLATION"], {},
                                     channels=False, device_format=version)
                self.assertEqual(extra, {})
                block = process.call_args.kwargs["input"]
                self.assertIn(f"format={version} AND id=".encode(), block)
                self.assertIn(f"UPDATE club.installation SET format={version} ".encode(), block)
                self.assertIn(b"CREATE FUNCTION club.personal_devices", block)
                self.assertNotIn(b"-- include ", block)
                self.assertNotIn(b"CREATE ROLE club_consent", block)
                self.assertEqual(block.count(b"COMMIT;"), 1)

    def test_reissue_separate_format_and_dedicated_grants(self):
        for opt in ({"login_settings": True}, {"accounts": True}, {"channels": True}, {"device_format": 5}):
            with self.assertRaises(ValueError):
                copy.route(reissue_format=3, **dict({"channels": False, "accounts": False}, **opt))
        with self.assertRaises(ValueError):
            copy.route(False, False, reissue_format=2)
        result = subprocess.CompletedProcess([], 0, stdout=b'migo_upgrade_complete = "ok"')
        with patch.object(subprocess, "run", return_value=result) as process:
            for version in (3, 5):
                extra = copy.migrate(self.db, self.state["CLUB_INSTALLATION"], {},
                                     channels=False, reissue_format=version)
                self.assertEqual(extra, {})
                block = process.call_args.kwargs["input"]
                self.assertIn(f"format={version} AND id=".encode(), block)
                self.assertIn(f"UPDATE club.installation SET format={version} ".encode(), block)
                self.assertIn(b"CREATE ROLE club_reissue_guard NOLOGIN NOSUPERUSER NOBYPASSRLS", block)
                self.assertIn(b"CREATE FUNCTION club.reissue_code", block)
                self.assertNotIn(b"-- include ", block)
                self.assertNotIn(b"CREATE FUNCTION club.personal_devices", block)
                self.assertEqual(block.count(b"COMMIT;"), 1)

    def test_staff_bundle_keeps_format_and_never_implicitly_enables_channels(self):
        for option in ("login_settings", "accounts", "channels", "device_format", "reissue_format", "recovery"):
            with self.subTest(option=option), self.assertRaises(ValueError):
                copy.route(**dict({"accounts": False, "channels": False, "staff_format": 5},
                                  **{option: 5 if option.endswith("_format") else True}))
        for invalid in (2, 4, 6):
            with self.assertRaises(ValueError):
                copy.route(False, False, staff_format=invalid)
        with self.assertRaises(ValueError):
            copy.upgrade(self.source, self.dest, staff_format=5)
        self.assertFalse(self.dest.exists())
        result = subprocess.CompletedProcess([], 0, stdout=b'migo_upgrade_complete = "ok"')
        with patch.object(subprocess, "run", return_value=result) as process:
            for version in (3, 5):
                self.assertEqual(copy.route(False, False, staff_format=version), (version, version))
                self.assertEqual(copy.migrate(self.db, self.state["CLUB_INSTALLATION"], {},
                                              channels=False, staff_format=version), {})
                block = process.call_args.kwargs["input"]
                self.assertIn(f"format={version} AND id=".encode(), block)
                self.assertEqual(block.count(b"COMMIT;"), 1)
                self.assertEqual(block.count(b";\n\n"), 1)
                self.assertFalse(b"@" in block or b"-- include " in block)
                self.assertNotIn(b"CREATE ROLE channel_writer", block)
                self.assertNotIn(b"CREATE TABLE club.staff_identity ", block)
                self.assertEqual(block.count(b"CREATE FUNCTION club.personal_devices"), 1)
                self.assertEqual(block.count(b"CREATE FUNCTION club.reissue_code"), 1)
                self.assertEqual(block.count(b"CREATE TABLE club.channel_login "), int(version == 5))
                self.assertEqual(block.count(b"CREATE FUNCTION club.recover_code"), int(version == 5))
                if version == 5:
                    self.assertLess(block.index(b"CREATE TABLE club.staff_code_change"),
                                    block.index(b"ALTER TABLE club.staff_code_change ADD COLUMN recovery_provider"))

    def test_staff_update_distinguishes_complete_from_failed_without_publishing(self):
        self.marker.write_text(json.dumps(dict(self.state, format="local-club/5")))
        for message, failure in ((b"ERROR: Staff modules already installed", copy.StaffAlreadyCurrent),
                                 (b"ERROR: Unexpected staff modules", ValueError), (b"", ValueError)):
            result = subprocess.CompletedProcess([], 0, stdout=b"", stderr=message)
            with self.subTest(message=message), patch.object(subprocess, "run", return_value=result), \
                    patch.object(copy, "run") as verify, self.assertRaises(ValueError) as error:
                copy.upgrade(self.source, self.dest, staff_format=5)
            self.assertIs(type(error.exception), failure)
            verify.assert_not_called()
            self.assertFalse(self.dest.exists())
            self.assertFalse(list(self.root.glob(".migo-copy-*")))

    def test_finance_pages_require_a_journal_and_keep_other_upgrade_paths_separate(self):
        for version in (0, 2, 4, 6):
            with self.assertRaises(ValueError):
                copy.route(False, False, page_format=version)
        for flag in ("accounts", "channels", "login_settings", "device_format", "reissue_format", "recovery",
                     "staff_format", "pay_format", "statement_format", "history_format", "finance_format",
                     "summary_format", "legacy_format", "journal_format"):
            with self.subTest(flag=flag), self.assertRaises(ValueError):
                copy.route(**dict({"accounts": False, "channels": False, "page_format": 5}, **{flag: 5}))
        result = subprocess.CompletedProcess([], 0, stdout=b'migo_upgrade_complete = "ok"')
        with patch.object(subprocess, "run", return_value=result) as process:
            for version in (3, 5):
                self.assertEqual(copy.route(False, False, page_format=version), (version, version))
                self.assertEqual(copy.migrate(self.db, self.state["CLUB_INSTALLATION"], {},
                                              channels=False, page_format=version), {})
                block = process.call_args.kwargs["input"]
                for token in (b"BEGIN;\n", b"COMMIT;\n", b";\n\n", b"CREATE UNIQUE INDEX entry_report_page ",
                              b"CREATE FUNCTION club.finance_page(", b"CREATE FUNCTION club.booking_page_rows(",
                              b"CREATE FUNCTION club.seat_page_rows(", b"DO $source$", b"DO $compare$",
                              b"SET LOCAL ROLE club_reports;", b"GRANT EXECUTE ON FUNCTION club.finance_page(",
                              b"CREATE FUNCTION club.complete_review(", b"GRANT EXECUTE ON FUNCTION club.complete_review("):
                    self.assertEqual(block.count(token), 1, token)
                self.assertEqual(block.count(b"GRANT "), 2)
                self.assertLess(block.index(b"DO $source$"), block.index(b"CREATE UNIQUE INDEX"))
                self.assertLess(block.index(b"DO $compare$"), block.index(b"COMMIT;"))
                self.assertEqual(block.count(b"FROM PUBLIC,club_runtime;"), 2)
                for token in (b"DROP ", b"CREATE OR REPLACE ", b"ALTER POLICY ", b"GRANT SELECT", b"-- include "):
                    self.assertNotIn(token, block)
                compare = block.split(b"DO $compare$")[1]
                self.assertNotIn(b"LIMIT 501", compare)
                self.assertEqual(compare.count(b"FROM club.finance_page("), 2)
                self.assertIn(b"FETCH reference_rows", compare)
                self.assertIn(b"detail_rows[501]", compare)
                self.assertIn(b"full_rows[501]", compare)
                self.assertIn(b"FROM club.complete_review(", compare)
                self.assertIn(b"Owner totals changed", compare)

    def test_cash_copy_requires_one_format_and_preserves_old_functions(self):
        for version in (0, 2, 4, 6):
            with self.assertRaises(ValueError):
                copy.route(False, False, cash_format=version)
        for option in ("accounts", "channels", "login_settings", "device_format", "reissue_format", "recovery",
                       "staff_format", "pay_format", "statement_format", "history_format", "finance_format",
                       "summary_format", "legacy_format", "journal_format", "page_format", "complete_format",
                       "seat_format", "issue_format"):
            with self.subTest(option=option), self.assertRaises(ValueError):
                copy.route(**dict({"accounts": False, "channels": False, "cash_format": 5}, **{option: 5}))
        result = subprocess.CompletedProcess([], 0, stdout=b'migo_upgrade_complete = "ok"')
        with patch.object(subprocess, "run", return_value=result) as process:
            for version in (3, 5):
                self.assertEqual(copy.route(False, False, cash_format=version), (version, version))
                self.assertEqual(copy.migrate(self.db, self.state["CLUB_INSTALLATION"], {},
                                              channels=False, cash_format=version), {})
                block = process.call_args.kwargs["input"]
                for token in (b"CREATE TABLE club.cash_event", b"CREATE FUNCTION club.finance_cash(",
                              b"CREATE FUNCTION club.record_cash_event(", b"CREATE FUNCTION club.cash_expected(",
                              b"CREATE FUNCTION club.order_cash(", b"CREATE FUNCTION club.finance_cash_page(", b"COMMIT;"):
                    self.assertEqual(block.count(token), 1, token)
                for token in (b"DROP ", b"CREATE OR REPLACE", b"-- include ", b"CREATE ROLE", b"ALTER ROLE",
                              b"CREATE FUNCTION club.finance_issue_page", b"UPDATE club.payment_order"):
                    self.assertNotIn(token, block)
                self.assertEqual(block.count(b"SET LOCAL ROLE club_runtime;"), 3)
                self.assertEqual(block.count(b"SET LOCAL ROLE club_reports;"), 1)
                self.assertLess(block.rindex(b"Cash rows changed"), block.index(b"COMMIT;"))

    def test_cash_review_copy_only_adds_one_projection(self):
        for version in (0, 2, 4, 6):
            with self.assertRaises(ValueError):
                copy.route(False, False, review_format=version)
        for option in ("accounts", "channels", "login_settings", "device_format", "reissue_format", "recovery",
                       "staff_format", "pay_format", "statement_format", "history_format", "finance_format",
                       "summary_format", "legacy_format", "journal_format", "page_format", "complete_format",
                       "seat_format", "issue_format", "cash_format"):
            with self.subTest(option=option), self.assertRaises(ValueError):
                copy.route(**dict({"accounts": False, "channels": False, "review_format": 5}, **{option: 5}))
        result = subprocess.CompletedProcess([], 0, stdout=b'migo_upgrade_complete = "ok"')
        with patch.object(subprocess, "run", return_value=result) as process:
            for version in (3, 5):
                self.assertEqual(copy.route(False, False, review_format=version), (version, version))
                self.assertEqual(copy.migrate(self.db, self.state["CLUB_INSTALLATION"], {},
                                              channels=False, review_format=version), {})
                block = process.call_args.kwargs["input"]
                for token in (b"CREATE FUNCTION ", b"CREATE FUNCTION club.finance_cash_page(",
                              b"SET LOCAL ROLE club_runtime;", b"SET LOCAL ROLE club_reports;", b"COMMIT;"):
                    self.assertEqual(block.count(token), 1, token)
                for token in (b"DROP ", b"CREATE OR REPLACE", b"-- include ", b"CREATE ROLE", b"ALTER ROLE",
                              b"CREATE TABLE", b"GRANT SELECT", b"INSERT INTO", b"DELETE FROM", b"UPDATE club.cash"):
                    self.assertNotIn(token, block)
                self.assertLess(block.rindex(b"Cash rows changed"), block.index(b"COMMIT;"))

    def test_owner_cash_copy_is_an_exclusive_read_projection(self):
        for version in (0, 2, 4, 6):
            with self.assertRaises(ValueError):
                copy.route(False, False, owner_cash_format=version)
        for option in ("accounts", "channels", "login_settings", "device_format", "reissue_format", "recovery",
                       "staff_format", "pay_format", "statement_format", "history_format", "finance_format",
                       "summary_format", "legacy_format", "journal_format", "page_format", "complete_format",
                       "seat_format", "issue_format", "cash_format", "review_format"):
            with self.subTest(option=option), self.assertRaises(ValueError):
                copy.route(**dict({"accounts": False, "channels": False, "owner_cash_format": 5}, **{option: 5}))
        result = subprocess.CompletedProcess([], 0, stdout=b'migo_upgrade_complete = "ok"')
        with patch.object(subprocess, "run", return_value=result) as process:
            for version in (3, 5):
                self.assertEqual(copy.route(False, False, owner_cash_format=version), (version, version))
                self.assertEqual(copy.migrate(self.db, self.state["CLUB_INSTALLATION"], {},
                                              channels=False, owner_cash_format=version), {})
                block = process.call_args.kwargs["input"]
                for token in (b"CREATE FUNCTION ", b"CREATE FUNCTION club.owner_cash_review(",
                              b"SET LOCAL ROLE club_runtime;", b"SET LOCAL ROLE club_reports;", b"COMMIT;",
                              b"GRANT EXECUTE ON FUNCTION club.owner_cash_review("):
                    self.assertEqual(block.count(token), 1, token)
                for token in (b"DROP ", b"CREATE OR REPLACE", b"-- include ", b"CREATE ROLE", b"ALTER ROLE",
                              b"CREATE TABLE", b"GRANT SELECT", b"INSERT INTO", b"DELETE FROM", b"UPDATE club.cash",
                              b"@original_page@", b"@copied_page@"):
                    self.assertNotIn(token, block)
                self.assertLess(block.rindex(b"Cash rows changed"), block.index(b"COMMIT;"))

    def test_refund_balance_checks_known_functions_before_replacing_only_their_bodies(self):
        from hashlib import sha256
        from check_cash_receipts import previous_refund_functions

        for invalid in (0, 2, 4, 6):
            with self.assertRaises(ValueError):
                copy.route(False, False, refund_format=invalid)
        for option in ("accounts", "channels", "finance_format", "cash_format", "notice_format", "dispute_format"):
            with self.subTest(option=option), self.assertRaises(ValueError):
                copy.route(**dict({"accounts": False, "channels": False, "refund_format": 5}, **{option: 5}))
        prior = list(previous_refund_functions())
        self.assertEqual(len(prior), 3)
        result = subprocess.CompletedProcess([], 0, stdout=b'migo_upgrade_complete = "ok"')
        with patch.object(subprocess, "run", return_value=result) as process:
            for version in (3, 5):
                self.assertEqual(copy.route(False, False, refund_format=version), (version, version))
                self.assertEqual(copy.migrate(self.db, self.state["CLUB_INSTALLATION"], {},
                                              channels=False, refund_format=version), {})
                block = process.call_args.kwargs["input"].decode("utf-8")
                for definition in prior:
                    old = sha256(definition.split("$$")[1].encode("utf-8")).hexdigest()
                    self.assertIn(old, block)
                    self.assertLess(block.index(old), block.index("EXECUTE $install$"))
                self.assertEqual(block.count("CREATE OR REPLACE FUNCTION"), 3)
                self.assertEqual(block.count("CREATE FUNCTION club.refund_ledger_ok("), 1)
                self.assertLess(block.index("Unexpected refund metadata"), block.index("COMMIT;"))
                for token in ("-- include", "DROP ", "CREATE TABLE", "CREATE ROLE", "GRANT ", "ALTER ROLE"):
                    self.assertNotIn(token, block)
        failed = subprocess.CompletedProcess([], 0, stdout=b"", stderr=b"Expected earlier refund ledger private")
        with patch.object(subprocess, "run", return_value=failed), self.assertRaises(copy.RefundCopyRefused) as error:
            copy.migrate(self.db, self.state["CLUB_INSTALLATION"], {}, channels=False, refund_format=5)
        self.assertNotIn("private", str(error.exception))

    def test_notice_copy_only_on_its_own_and_without_replaying_messages(self):
        for invalid in (0, 2, 4, 6):
            with self.assertRaises(ValueError):
                copy.route(False, False, notice_format=invalid)
        for option in ("accounts", "channels", "history_format", "device_format", "dispute_format", "cash_format"):
            with self.subTest(option=option), self.assertRaises(ValueError):
                copy.route(**dict({"accounts": False, "channels": False, "notice_format": 5}, **{option: 5}))
        result = subprocess.CompletedProcess([], 0, stdout=b'migo_upgrade_complete = "ok"')
        with patch.object(subprocess, "run", return_value=result) as process:
            for version in (3, 5):
                self.assertEqual(copy.route(False, False, notice_format=version), (version, version))
                self.assertEqual(copy.migrate(self.db, self.state["CLUB_INSTALLATION"], {},
                                              channels=False, notice_format=version), {})
                block = process.call_args.kwargs["input"]
                for token in (b"CREATE ROLE club_notice_review NOLOGIN", b"CREATE TABLE club.notice_policy",
                              b"CREATE TABLE club.notice_repeat", b"CREATE FUNCTION club.notice_retry(",
                              b"CREATE FUNCTION club.notice_page(", b"Unexpected D2 notice installation", b"COMMIT;"):
                    self.assertEqual(block.count(token), 1, token)
                self.assertLess(block.rindex(b"Expected earlier D2 inbox"), block.index(b"CREATE ROLE"))
                self.assertLess(block.index(b"Unexpected D2 notice installation"), block.index(b"COMMIT;"))
                for token in (b"-- include", b"UPDATE club.outbox", b"UPDATE club.inbox", b"DROP ", b"DELETE FROM",
                              b"ALTER ROLE", b"CREATE OR REPLACE", b"CREATE TABLE club.dispute"):
                    self.assertNotIn(token, block)
        result = subprocess.CompletedProcess([], 0, stdout=b"", stderr=b"Expected earlier D2 inbox private")
        with patch.object(subprocess, "run", return_value=result), self.assertRaises(copy.NoticeCopyRefused) as error:
            copy.migrate(self.db, self.state["CLUB_INSTALLATION"], {}, channels=False, notice_format=3)
        self.assertNotIn("private", str(error.exception))

    def test_inbox_match_copy_keeps_worker_blind_and_existing_history(self):
        for invalid in (0, 2, 4, 6):
            with self.assertRaises(ValueError):
                copy.route(False, False, inbox_match_format=invalid)
        for option in ("accounts", "channels", "notice_format", "notice_filter_format", "owner_cases_format"):
            with self.assertRaises(ValueError):
                copy.route(**dict({"accounts": False, "channels": False, "inbox_match_format": 5}, **{option: 5}))
        result = subprocess.CompletedProcess([], 0, stdout=b'migo_upgrade_complete = "ok"')
        with patch.object(subprocess, "run", return_value=result) as process:
            for version in (3, 5):
                self.assertEqual(copy.route(False, False, inbox_match_format=version), (version, version))
                self.assertEqual(copy.migrate(self.db, self.state["CLUB_INSTALLATION"], {},
                                              channels=False, inbox_match_format=version), {})
                block = process.call_args.kwargs["input"]
                self.assertLess(block.rindex(b"Expected earlier inbox delivery"),
                                block.index(b"CREATE OR REPLACE FUNCTION club.simulate_channels"))
                self.assertLess(block.index(b"Unexpected inbox delivery privileges"), block.index(b"COMMIT;"))
                self.assertIn(b"AFTER UPDATE OF state ON club.outbox", block)
                self.assertIn(b"AS RESTRICTIVE FOR SELECT TO club_channels", block)
                self.assertIn(b"SELECT * INTO pref FROM club.channel_plan", block)
                self.assertIn(b"CREATE OR REPLACE FUNCTION club.resolve_channel", block)
                self.assertEqual(block.count(b"INSERT INTO"), 1)
                self.assertIn(b"INSERT INTO club.delivery", block)
                self.assertIn(b"AS RESTRICTIVE FOR SELECT TO club_runtime", block)
                self.assertIn(b"USING (club.inbox_visible(tenant,venue,id))", block)
                self.assertEqual([line for line in block.splitlines() if b"GRANT " in line], [
                    b"GRANT EXECUTE ON FUNCTION club.inbox_recipient(int,int) TO club_channels;",
                    b"GRANT EXECUTE ON FUNCTION club.inbox_visible(int,int,uuid) TO club_runtime;"])
                for token in (b"-- include", b"UPDATE club.outbox", b"UPDATE club.inbox", b"DELETE FROM",
                              b"DROP ", b"CREATE ROLE", b"CREATE TABLE"):
                    self.assertNotIn(token, block)
        result = subprocess.CompletedProcess([], 0, stdout=b"", stderr=b"Expected earlier inbox delivery private")
        with patch.object(subprocess, "run", return_value=result), self.assertRaises(copy.InboxMatchCopyRefused) as error:
            copy.migrate(self.db, self.state["CLUB_INSTALLATION"], {}, channels=False, inbox_match_format=3)
        self.assertNotIn("private", str(error.exception))

    def test_inbox_upgrade_recognizes_both_legacy_simulators_and_calendar_functions(self):
        from hashlib import sha256
        from check_notice_history import previous_simulator

        prior, handler = previous_simulator().split("CREATE OR REPLACE FUNCTION club.resolve_channel(")
        reader = (copy.SQL / "inbox-match.sql").read_text(encoding="utf-8")
        route = (copy.SQL / "upgrade-inbox-match.sql").read_text(encoding="utf-8")
        for definition in (handler, prior, prior.replace("INTO pref FROM", "INTO STRICT pref FROM"),
                           reader.split("FUNCTION club.inbox_recipient(")[1],
                           reader.split("FUNCTION club.inbox_visible(")[1]):
            self.assertIn(sha256(definition.split("$$")[1].encode()).hexdigest(), route)
        new = copy.report_definition((copy.SQL / "channels.sql").read_text(encoding="utf-8"),
                                     "simulate_channels", paged=True)
        self.assertNotIn(sha256(new.split("$$")[1].encode()).hexdigest(), route)

    def test_notice_filters_only_add_a_reader_to_an_existing_journal(self):
        for invalid in (0, 2, 4, 6):
            with self.assertRaises(ValueError):
                copy.route(False, False, notice_filter_format=invalid)
        for option in ("accounts", "channels", "notice_format", "owner_decisions_format", "refund_format"):
            with self.assertRaises(ValueError):
                copy.route(**dict({"accounts": False, "channels": False, "notice_filter_format": 5}, **{option: 5}))
        result = subprocess.CompletedProcess([], 0, stdout=b'migo_upgrade_complete = "ok"')
        with patch.object(subprocess, "run", return_value=result) as process:
            for version in (3, 5):
                self.assertEqual(copy.route(False, False, notice_filter_format=version), (version, version))
                self.assertEqual(copy.migrate(self.db, self.state["CLUB_INSTALLATION"], {},
                                              channels=False, notice_filter_format=version), {})
                block = process.call_args.kwargs["input"]
                self.assertEqual(block.count(b"CREATE FUNCTION"), 1)
                self.assertLess(block.rindex(b"Expected earlier D2 review"), block.index(b"CREATE FUNCTION club.notice_page("))
                self.assertLess(block.index(b"Unexpected D2 notice reader"), block.index(b"COMMIT;"))
                for token in (b"-- include", b"INSERT INTO", b"UPDATE club.outbox", b"UPDATE club.inbox",
                              b"DELETE FROM", b"DROP ", b"CREATE ROLE", b"CREATE TABLE", b"CREATE OR REPLACE"):
                    self.assertNotIn(token, block)
        result = subprocess.CompletedProcess([], 0, stdout=b"", stderr=b"Expected earlier D2 review private")
        with patch.object(subprocess, "run", return_value=result), self.assertRaises(copy.NoticeFilterCopyRefused) as error:
            copy.migrate(self.db, self.state["CLUB_INSTALLATION"], {}, channels=False, notice_filter_format=3)
        self.assertNotIn("private", str(error.exception))

    def test_refund_report_needs_a_checked_ledger_and_a_standalone_copy(self):
        for invalid in (0, 2, 4, 6):
            with self.assertRaises(ValueError):
                copy.route(False, False, refund_report_format=invalid)
        for option in ("accounts", "channels", "cash_format", "refund_format", "dispute_format", "notice_format"):
            with self.subTest(option=option), self.assertRaises(ValueError):
                copy.route(**dict({"accounts": False, "channels": False, "refund_report_format": 5}, **{option: 5}))
        for invalid in ({}, {"existing": True, "owner": True}, {"existing": True, "disputes": True}):
            with self.assertRaises(ValueError):
                copy.cash_upgrade(refund_report=True, **invalid)
        result = subprocess.CompletedProcess([], 0, stdout=b'migo_upgrade_complete = "ok"')
        with patch.object(subprocess, "run", return_value=result) as process:
            for version in (3, 5):
                self.assertEqual(copy.route(False, False, refund_report_format=version), (version, version))
                self.assertEqual(copy.migrate(self.db, self.state["CLUB_INSTALLATION"], {},
                                              channels=False, refund_report_format=version), {})
                block = process.call_args.kwargs["input"]
                for token in (b"CREATE FUNCTION club.order_refunds(", b"CREATE FUNCTION club.finance_refunds(",
                              b"club.refund_ledger_ok(", b"Expected earlier cash module", b"club.d2_binding()",
                              b"Expected earlier refund report source", b"COMMIT;"):
                    self.assertIn(token, block)
                for token in (b"-- include", b"CREATE ROLE", b"DROP ", b"UPDATE club.payment",
                              b"INSERT INTO club.", b"CREATE TABLE club.", b"CREATE OR REPLACE FUNCTION"):
                    self.assertNotIn(token, block)
        fail = subprocess.CompletedProcess([], 0, stdout=b"", stderr=b"Expected earlier refund report source private")
        with patch.object(subprocess, "run", return_value=fail), self.assertRaises(copy.RefundReportCopyRefused) as err:
            copy.migrate(self.db, self.state["CLUB_INSTALLATION"], {}, channels=False, refund_report_format=5)
        self.assertNotIn("private", str(err.exception))

    def test_owner_decision_totals_require_the_prior_d2_journal(self):
        for invalid in (0, 2, 4, 6):
            with self.assertRaises(ValueError):
                copy.route(False, False, owner_decisions_format=invalid)
        for option in ("accounts", "channels", "dispute_format", "owner_cash_format", "refund_report_format"):
            with self.subTest(option=option), self.assertRaises(ValueError):
                copy.route(**dict({"accounts": False, "channels": False, "owner_decisions_format": 5}, **{option: 5}))
        for conflict in ({}, {"existing": True, "owner": True}, {"existing": True, "disputes": True},
                         {"existing": True, "refund_report": True}):
            with self.assertRaises(ValueError):
                copy.cash_upgrade(owner_decisions=True, **conflict)
        result = subprocess.CompletedProcess([], 0, stdout=b'migo_upgrade_complete = "ok"')
        with patch.object(subprocess, "run", return_value=result) as process:
            for version in (3, 5):
                self.assertEqual(copy.route(False, False, owner_decisions_format=version), (version, version))
                self.assertEqual(copy.migrate(self.db, self.state["CLUB_INSTALLATION"], {},
                                              channels=False, owner_decisions_format=version), {})
                block = process.call_args.kwargs["input"]
                for token in (b"CREATE FUNCTION club.last_dispute(", b"CREATE FUNCTION club.owner_decision_review(",
                              b"club.dispute_snapshot(", b"club.dispute_rights(", b"club.d2_binding()",
                              b"Expected prior owner decision source", b"COMMIT;"):
                    self.assertIn(token, block)
                # The launcher's installation check writes the same version back once.
                self.assertEqual(block.count(b"UPDATE club."), 1)
                self.assertIn(f"UPDATE club.installation SET format={version} WHERE singleton AND format={version} AND id=".encode(), block)
                for token in (b"-- include", b"CREATE ROLE", b"DROP ", b"INSERT INTO club.",
                              b"CREATE TABLE club.", b"CREATE OR REPLACE FUNCTION", b"GRANT SELECT"):
                    self.assertNotIn(token, block)
        fail = subprocess.CompletedProcess([], 0, stdout=b"", stderr=b"Expected prior owner decision source private")
        with patch.object(subprocess, "run", return_value=fail), self.assertRaises(copy.OwnerDecisionsCopyRefused) as err:
            copy.migrate(self.db, self.state["CLUB_INSTALLATION"], {}, channels=False, owner_decisions_format=3)
        self.assertNotIn("private", str(err.exception))

    def test_owner_case_reader_is_additive_and_needs_the_current_summary(self):
        for invalid in (0, 1, 2, 4, 6):
            with self.assertRaises(ValueError):
                copy.route(False, False, owner_cases_format=invalid)
        for option in ("accounts", "channels", "owner_decisions_format", "notice_filter_format", "dispute_format"):
            with self.assertRaises(ValueError):
                copy.route(**dict({"accounts": False, "channels": False, "owner_cases_format": 5}, **{option: 5}))
        with self.assertRaises(ValueError):
            copy.cash_upgrade(existing=True, owner_decisions=True, owner_cases=True)
        result = subprocess.CompletedProcess([], 0, stdout=b'migo_upgrade_complete = "ok"')
        with patch.object(subprocess, "run", return_value=result) as process:
            for version in (3, 5):
                self.assertEqual(copy.route(False, False, owner_cases_format=version), (version, version))
                copy.migrate(self.db, self.state["CLUB_INSTALLATION"], {}, channels=False, owner_cases_format=version)
                sql = process.call_args.kwargs["input"]
                self.assertEqual(sql.count(b"CREATE FUNCTION"), 1)
                self.assertLess(sql.rindex(b"Expected prior owner decision source"), sql.index(b"CREATE FUNCTION club.owner_dispute_page"))
                for token in (b"@page_only@", b"-- include", b"DROP ", b"CREATE TABLE", b"CREATE ROLE",
                              b"INSERT INTO club.", b"CREATE OR REPLACE", b"GRANT SELECT"):
                    self.assertNotIn(token, sql)
        fail = subprocess.CompletedProcess([], 0, stdout=b"", stderr=b"Expected prior owner decision source private")
        with patch.object(subprocess, "run", return_value=fail), self.assertRaises(copy.OwnerDecisionsCopyRefused) as err:
            copy.migrate(self.db, self.state["CLUB_INSTALLATION"], {}, channels=False, owner_cases_format=3)
        self.assertNotIn("private", str(err.exception))

    def test_dispute_copy_preserves_format_and_refuses_unrecognized_inputs(self):
        for invalid in (0, 2, 4, 6):
            with self.assertRaises(ValueError):
                copy.route(False, False, dispute_format=invalid)
        for option in ("accounts", "channels", "history_format", "issue_format", "owner_orders_format", "cash_format"):
            with self.subTest(option=option), self.assertRaises(ValueError):
                copy.route(**dict({"accounts": False, "channels": False, "dispute_format": 5}, **{option: 5}))
        for invalid in ({}, {"existing": True, "owner": True}):
            with self.assertRaises(ValueError):
                copy.cash_upgrade(disputes=True, **invalid)
        result = subprocess.CompletedProcess([], 0, stdout=b'migo_upgrade_complete = "ok"')
        with patch.object(subprocess, "run", return_value=result) as process:
            for version in (3, 5):
                self.assertEqual(copy.route(False, False, dispute_format=version), (version, version))
                self.assertEqual(copy.migrate(self.db, self.state["CLUB_INSTALLATION"], {},
                                              channels=False, dispute_format=version), {})
                block = process.call_args.kwargs["input"]
                for token in (b"CREATE TABLE club.dispute_policy", b"CREATE TABLE club.dispute_decision",
                              b"club.d2_binding()", b"club.order_cash(", b"Expected earlier cash module",
                              b"Expected earlier D2 dispute source", b"COMMIT;"):
                    self.assertIn(token, block)
                for token in (b"-- include", b"CREATE ROLE", b"DROP ", b"UPDATE club.payment",
                              b"INSERT INTO club.dispute", b"CREATE OR REPLACE FUNCTION"):
                    self.assertNotIn(token, block)
        result = subprocess.CompletedProcess([], 0, stdout=b"", stderr=b"Expected earlier D2 dispute source private")
        with patch.object(subprocess, "run", return_value=result), self.assertRaises(copy.DisputeCopyRefused) as error:
            copy.migrate(self.db, self.state["CLUB_INSTALLATION"], {}, channels=False, dispute_format=5)
        self.assertNotIn("private", str(error.exception))

    def test_customer_history_copy_only_upgrades_the_previous_reader(self):
        from hashlib import sha256

        for invalid in (0, 2, 4, 6):
            with self.assertRaises(ValueError):
                copy.route(False, False, customer_history_format=invalid)
        for option in ("accounts", "channels", "history_format", "inbox_match_format", "dispute_moves_format"):
            with self.subTest(option=option), self.assertRaises(ValueError):
                copy.route(**dict({"accounts": False, "channels": False, "customer_history_format": 5}, **{option: 5}))
        previous = (copy.ROOT / "tests/local-club/previous-directory.sql").read_text(encoding="utf-8")
        digest = sha256(previous.split("$$")[1].encode()).hexdigest().encode()
        fresh = (copy.SQL / "directory.sql").read_text(encoding="utf-8")
        result = subprocess.CompletedProcess([], 0, stdout=b'migo_upgrade_complete = "ok"')
        with patch.object(subprocess, "run", return_value=result) as process:
            for version in (3, 5):
                self.assertEqual(copy.route(False, False, customer_history_format=version), (version, version))
                self.assertEqual(copy.migrate(self.db, self.state["CLUB_INSTALLATION"], {},
                                              channels=False, customer_history_format=version), {})
                block = process.call_args.kwargs["input"]
                self.assertLess(block.index(digest), block.index(b"CREATE OR REPLACE FUNCTION club.card_events("))
                self.assertLess(block.index(b"Unexpected customer history privileges"), block.index(b"COMMIT;"))
                for name in ("card_events", "card_visits", "customer_history", "directory_items"):
                    definition = copy.report_definition(fresh, name, paged=True)
                    self.assertIn(f"FUNCTION club.{name}({definition}".encode(), block)
                    self.assertIn(sha256(definition.split("$$")[1].encode()).hexdigest().encode(), block)
                self.assertIn(b"CREATE FUNCTION club.card_outcome(", block)
                self.assertIn(b"CREATE OR REPLACE FUNCTION club.directory_items(", block)
                self.assertEqual(block.count(b"UPDATE club."), 1)
                self.assertIn(b"UPDATE club.installation SET format=", block)
                self.assertEqual([line for line in block.splitlines() if line.startswith(b"GRANT ")], [
                    b"GRANT EXECUTE ON FUNCTION club.customer_history(int,int,text,text,timestamptz,bigint) TO club_runtime;",
                    b"GRANT EXECUTE ON FUNCTION club.card_outcome(int,int,uuid) TO club_runtime;"])
                for token in (b"-- include", b"INSERT INTO", b"DELETE FROM", b"DROP ", b"CREATE ROLE",
                              b"CREATE TABLE", b"ALTER TABLE", b"ALTER POLICY"):
                    self.assertNotIn(token, block)
        failed = subprocess.CompletedProcess([], 0, stdout=b"", stderr=b"Expected earlier customer directory private")
        with patch.object(subprocess, "run", return_value=failed), self.assertRaises(copy.CustomerHistoryRefused) as err:
            copy.migrate(self.db, self.state["CLUB_INSTALLATION"], {}, channels=False, customer_history_format=3)
        self.assertNotIn("private", str(err.exception))

    def test_dispute_moves_copy_preserves_history_and_limits_access(self):
        from check_club_discrepancies import previous_dispute_evidence

        prior = previous_dispute_evidence()
        self.assertIn(b"CREATE OR REPLACE FUNCTION club.dispute_evidence(", prior)
        self.assertNotIn(b"dispute_move_version", prior)
        for invalid in (0, 2, 4, 6):
            with self.assertRaises(ValueError):
                copy.route(False, False, dispute_moves_format=invalid)
        for option in ("accounts", "channels", "dispute_format", "owner_decisions_format", "owner_cases_format"):
            with self.subTest(option=option), self.assertRaises(ValueError):
                copy.route(**dict({"accounts": False, "channels": False, "dispute_moves_format": 5}, **{option: 5}))
        result = subprocess.CompletedProcess([], 0, stdout=b'migo_upgrade_complete = "ok"')
        with patch.object(subprocess, "run", return_value=result) as process:
            for version in (3, 5):
                self.assertEqual(copy.route(False, False, dispute_moves_format=version), (version, version))
                self.assertEqual(copy.migrate(self.db, self.state["CLUB_INSTALLATION"], {},
                                              channels=False, dispute_moves_format=version), {})
                block = process.call_args.kwargs["input"]
                self.assertLess(block.index(b"Expected earlier dispute evidence"),
                                block.index(b"CREATE FUNCTION club.dispute_move_version("))
                self.assertLess(block.index(b"Unexpected dispute evidence privileges"), block.index(b"COMMIT;"))
                self.assertIn(copy.PRIOR_DISPUTE_EVIDENCE.encode(), block)
                self.assertIn(b"CREATE OR REPLACE FUNCTION club.dispute_evidence(", block)
                self.assertEqual(block.count(b"UPDATE club."), 1)
                self.assertIn(b"UPDATE club.installation SET format=", block)
                self.assertEqual([line for line in block.splitlines() if b"GRANT " in line], [
                    b"GRANT EXECUTE ON FUNCTION club.dispute_move_version(int,int,uuid) TO club_payments;"])
                for token in (b"@", b"-- include", b"INSERT INTO", b"DELETE FROM", b"DROP ", b"CREATE ROLE",
                              b"CREATE TABLE", b"ALTER TABLE"):
                    self.assertNotIn(token, block)
        failed = subprocess.CompletedProcess([], 0, stdout=b"", stderr=b"Expected earlier dispute evidence private")
        with patch.object(subprocess, "run", return_value=failed), self.assertRaises(copy.DisputeMovesRefused) as err:
            copy.migrate(self.db, self.state["CLUB_INSTALLATION"], {}, channels=False, dispute_moves_format=3)
        self.assertNotIn("private", str(err.exception))

    def test_owner_orders_replaces_only_the_prior_summary_on_an_exclusive_copy(self):
        for version in (0, 2, 4, 6):
            with self.assertRaises(ValueError):
                copy.route(False, False, owner_orders_format=version)
        for option in ("accounts", "channels", "login_settings", "device_format", "reissue_format", "recovery",
                       "staff_format", "pay_format", "statement_format", "history_format", "finance_format",
                       "summary_format", "legacy_format", "journal_format", "page_format", "complete_format",
                       "seat_format", "issue_format", "cash_format", "review_format", "owner_cash_format"):
            with self.subTest(option=option), self.assertRaises(ValueError):
                copy.route(**dict({"accounts": False, "channels": False, "owner_orders_format": 5}, **{option: 5}))
        with self.assertRaises(ValueError):
            copy.cash_upgrade(existing=True, refresh=True)
        result = subprocess.CompletedProcess([], 0, stdout=b'migo_upgrade_complete = "ok"')
        with patch.object(subprocess, "run", return_value=result) as process:
            for version in (3, 5):
                self.assertEqual(copy.route(False, False, owner_orders_format=version), (version, version))
                self.assertEqual(copy.migrate(self.db, self.state["CLUB_INSTALLATION"], {},
                                              channels=False, owner_orders_format=version), {})
                block = process.call_args.kwargs["input"]
                for token in (b"CREATE OR REPLACE FUNCTION club.owner_cash_review(", b"CREATE OR REPLACE",
                              b"SET LOCAL ROLE club_runtime;", b"SET LOCAL ROLE club_reports;", b"COMMIT;",
                              b"FROM club.payment_evidence p", b"FROM orders c CROSS JOIN LATERAL"):
                    self.assertEqual(block.count(token), 1, token)
                for token in (b"DROP ", b"CREATE FUNCTION", b"-- include ", b"CREATE ROLE", b"ALTER ROLE",
                              b"CREATE TABLE", b"GRANT ", b"REVOKE ", b"INSERT INTO", b"DELETE FROM", b"UPDATE club.cash",
                              b"@refresh_owner@", b"@original_page@", b"@copied_page@"):
                    self.assertNotIn(token, block)
                self.assertLess(block.rindex(b"Cash rows changed"), block.index(b"COMMIT;"))
                self.assertIn(b"FROM items i CROSS JOIN LATERAL club.order_cash", block)

    def test_owner_cash_refusal_omits_database_details(self):
        for reason, expected in ((b"Expected pre-journal LocalClub reports", copy.CashCopyRefused),
                                 (b"Expected pre-cash LocalClub", copy.CashCopyRefused),
                                 (b"Expected earlier cash module", copy.CashCopyRefused),
                                 (b"Cash rows changed", copy.CashRowsChanged), (b"Other", ValueError)):
            result = subprocess.CompletedProcess([], 0, stdout=b"", stderr=reason + b" private details")
            for mode in ("owner_cash_format", "owner_orders_format"):
                with self.subTest(reason=reason, mode=mode), patch.object(subprocess, "run", return_value=result):
                    with self.assertRaises(ValueError) as error:
                        copy.migrate(self.db, self.state["CLUB_INSTALLATION"], {}, channels=False, **{mode: 5})
                    self.assertEqual(type(error.exception), expected)
                    self.assertNotIn("private details", str(error.exception))

    def test_receipt_upgrade_recognizes_exact_single_user_bodies(self):
        from hashlib import sha256
        sql = copy.cash_upgrade(existing=True)
        for copied in (False, True):
            module = (copy.SQL / "cash-receipts.sql").read_text(encoding="utf-8")
            if copied:
                module = module.replace("_review_rows(", "_issue_rows(")
            for source in (module, "\n".join(line for line in module.splitlines() if line.strip())):
                for name in ("cash_expected", "record_cash_event", "order_cash", "finance_cash"):
                    body = source.split(f"CREATE FUNCTION club.{name}(")[1].split("$$")[1]
                    self.assertIn(sha256(body.encode("utf-8")).hexdigest(), sql)
                    self.assertNotIn(sha256((body + "\n").encode("utf-8")).hexdigest(), sql)

    def test_cash_review_refusal_omits_database_details(self):
        for reason, expected in ((b"Expected pre-journal LocalClub reports", copy.CashCopyRefused),
                                 (b"Expected pre-cash LocalClub", copy.CashCopyRefused),
                                 (b"Expected earlier cash module", copy.CashCopyRefused),
                                 (b"Cash rows changed", copy.CashRowsChanged), (b"Other", ValueError)):
            result = subprocess.CompletedProcess([], 0, stdout=b"", stderr=reason + b" private details")
            with self.subTest(reason=reason), patch.object(subprocess, "run", return_value=result):
                with self.assertRaises(ValueError) as error:
                    copy.migrate(self.db, self.state["CLUB_INSTALLATION"], {}, channels=False, review_format=5)
                self.assertIs(type(error.exception), expected)
                self.assertNotIn("private details", str(error.exception))

    def test_cash_copy_errors_omit_database_details(self):
        for reason, expected in ((b"Expected pre-journal LocalClub reports", copy.CashCopyRefused),
                                 (b"Expected pre-cash LocalClub", copy.CashCopyRefused),
                                 (b"Cash rows changed", copy.CashRowsChanged), (b"Other", ValueError)):
            result = subprocess.CompletedProcess([], 0, stdout=b"", stderr=reason + b" private details")
            with self.subTest(reason=reason), patch.object(subprocess, "run", return_value=result):
                with self.assertRaises(ValueError) as error:
                    copy.migrate(self.db, self.state["CLUB_INSTALLATION"], {}, channels=False, cash_format=5)
                self.assertIs(type(error.exception), expected)
                self.assertNotIn("private details", str(error.exception))

    def test_issue_pages_keep_existing_journal_and_use_separate_projections(self):
        for version in (0, 2, 4, 6):
            with self.assertRaises(ValueError):
                copy.route(False, False, issue_format=version)
        for flag in ("accounts", "channels", "login_settings", "device_format", "reissue_format", "recovery",
                     "staff_format", "pay_format", "statement_format", "history_format", "finance_format",
                     "summary_format", "legacy_format", "journal_format", "page_format", "complete_format", "seat_format"):
            with self.subTest(flag=flag), self.assertRaises(ValueError):
                copy.route(**dict({"accounts": False, "channels": False, "issue_format": 5}, **{flag: 5}))
        result = subprocess.CompletedProcess([], 0, stdout=b'migo_upgrade_complete = "ok"')
        with patch.object(subprocess, "run", return_value=result) as process:
            for version in (3, 5):
                self.assertEqual(copy.route(False, False, issue_format=version), (version, version))
                self.assertEqual(copy.migrate(self.db, self.state["CLUB_INSTALLATION"], {},
                                              channels=False, issue_format=version), {})
                block = process.call_args.kwargs["input"]
                for token in (b"CREATE FUNCTION club.order_issue_page(", b"CREATE FUNCTION club.finance_issue_page(",
                              b"CREATE FUNCTION club.booking_issue_rows(", b"CREATE FUNCTION club.seat_issue_rows(",
                              b"IF NOT FOUND OR visible IS DISTINCT FROM part", b"COMMIT;"):
                    self.assertEqual(block.count(token), 1, token)
                self.assertEqual(block.count(b"SET LOCAL ROLE club_reports;"), 2)
                self.assertEqual(block.count(b"SET LOCAL ROLE club_runtime;"), 2)
                self.assertEqual(block.count(b"RESET ROLE;"), 4)
                self.assertEqual(block.count(b"GRANT EXECUTE"), 2)
                for token in (b"GRANT SELECT", b"DROP ", b"CREATE OR REPLACE", b"\nCREATE INDEX", b"-- include ",
                              b"EXECUTE input.", b"CREATE ROLE", b"ALTER ROLE", b"CREATE TABLE"):
                    self.assertNotIn(token, block)
                self.assertLess(block.rindex(b"Issue history changed"), block.index(b"COMMIT;"))

    def test_issue_copy_refusals_do_not_return_database_text(self):
        for reason, expected in ((b"Expected pre-journal LocalClub reports", copy.IssuePageRefused),
                                 (b"Expected earlier issue journal", copy.IssuePageRefused),
                                 (b"Issue history changed", copy.IssueHistoryChanged),
                                 (b"Something else", ValueError)):
            result = subprocess.CompletedProcess([], 0, stdout=b"", stderr=reason + b" private details")
            with self.subTest(reason=reason), patch.object(subprocess, "run", return_value=result):
                with self.assertRaises(ValueError) as error:
                    copy.migrate(self.db, self.state["CLUB_INSTALLATION"], {}, channels=False, issue_format=5)
                self.assertIs(type(error.exception), expected)
                self.assertNotIn("private details", str(error.exception))

    def test_seat_update_preserves_signatures_and_rejects_mixed_paths(self):
        for version in (0, 2, 4, 6):
            with self.assertRaises(ValueError):
                copy.route(False, False, seat_format=version)
        for flag in ("accounts", "channels", "login_settings", "device_format", "reissue_format", "recovery",
                     "staff_format", "pay_format", "statement_format", "history_format", "finance_format",
                     "summary_format", "legacy_format", "journal_format", "page_format", "complete_format"):
            with self.subTest(flag=flag), self.assertRaises(ValueError):
                copy.route(**dict({"accounts": False, "channels": False, "seat_format": 5}, **{flag: 5}))
        result = subprocess.CompletedProcess([], 0, stdout=b'migo_upgrade_complete = "ok"')
        with patch.object(subprocess, "run", return_value=result) as process:
            for version in (3, 5):
                self.assertEqual(copy.route(False, False, seat_format=version), (version, version))
                self.assertEqual(copy.migrate(self.db, self.state["CLUB_INSTALLATION"], {},
                                              channels=False, seat_format=version), {})
                block = process.call_args.kwargs["input"]
                for token in (b"DO $seats$", b"CREATE OR REPLACE FUNCTION club.%I(", b"SET LOCAL ROLE club_reports;",
                              b"RESET ROLE;", b"Seat rows changed", b"Seat report metadata changed", b"COMMIT;"):
                    self.assertEqual(block.count(token), 1, token)
                self.assertEqual(block.count(b"g.roster->'Terms' AS terms"), 4)
                self.assertEqual(block.count(b"g.roster->>'Phase' AS phase"), 4)
                for token in (b"GRANT ", b"REVOKE ", b"DROP ", b"ALTER ", b"CREATE INDEX ", b"-- include ",
                              b"@before_legacy@", b"@after_legacy@", b"EXECUTE item.", b"EXECUTE p.prosrc"):
                    self.assertNotIn(token, block)
                self.assertLess(block.index(b"Seat rows changed"), block.index(b"COMMIT;"))

    def test_seat_update_only_accepts_known_inputs(self):
        from hashlib import sha256
        source = (copy.SQL / "play.sql").read_text(encoding="utf-8")
        definition = copy.report_definition(source, "seat_review_rows", paged=True)
        old = copy.previous_seat_input(definition)
        self.assertEqual(sha256(old.split("$$")[1].encode("utf-8")).hexdigest(),
                         "7260dc7ebf5531f2b855bf9ec2cd487abb9dfed0d84775e9ac36e41830ca9a0a")
        self.assertEqual(copy.seat_game_facts(old, previous=False), definition)
        with self.assertRaises(ValueError):
            copy.previous_seat_input(definition.replace("g.terms @>", "g.roster->'Terms' @>", 1))
        for message, expected in ((b"Expected earlier seat reports", copy.SeatCopyRefused),
                                  (b"Seat rows changed", copy.SeatRowsChanged), (b"Seat report metadata changed", ValueError)):
            with self.subTest(message=message), patch.object(subprocess, "run") as process:
                process.return_value = subprocess.CompletedProcess([], 0, stdout=b"", stderr=message)
                with self.assertRaises(ValueError) as error:
                    copy.migrate(self.db, self.state["CLUB_INSTALLATION"], {}, channels=False, seat_format=5)
                self.assertIs(type(error.exception), expected)

    def test_complete_summary_preserves_existing_pages_and_is_a_separate_route(self):
        for version in (0, 2, 4, 6):
            with self.assertRaises(ValueError):
                copy.route(False, False, complete_format=version)
        for flag in ("accounts", "channels", "login_settings", "device_format", "reissue_format", "recovery",
                     "staff_format", "pay_format", "statement_format", "history_format", "finance_format",
                     "summary_format", "legacy_format", "journal_format", "page_format"):
            with self.subTest(flag=flag), self.assertRaises(ValueError):
                copy.route(**dict({"accounts": False, "channels": False, "complete_format": 5}, **{flag: 5}))
        result = subprocess.CompletedProcess([], 0, stdout=b'migo_upgrade_complete = "ok"')
        with patch.object(subprocess, "run", return_value=result) as process:
            for version in (3, 5):
                self.assertEqual(copy.route(False, False, complete_format=version), (version, version))
                self.assertEqual(copy.migrate(self.db, self.state["CLUB_INSTALLATION"], {},
                                              channels=False, complete_format=version), {})
                block = process.call_args.kwargs["input"]
                for token in (b"CREATE FUNCTION club.booking_period_rows(", b"CREATE FUNCTION club.seat_period_rows(",
                              b"CREATE FUNCTION club.complete_review(", b"GRANT EXECUTE ON FUNCTION club.complete_review(",
                              b"DO $source$", b"DO $compare$", b"Owner totals changed", b"COMMIT;"):
                    self.assertEqual(block.count(token), 1, token)
                self.assertEqual(block.count(b"GRANT "), 1)
                self.assertEqual(block.count(b"FROM PUBLIC,club_runtime;"), 2)
                for token in (b"CREATE FUNCTION club.finance_page(", b"CREATE OR REPLACE ", b"DROP ", b"ALTER POLICY ",
                              b"CREATE UNIQUE INDEX entry_report_page ON club.entry(", b"-- include ", b"@variant@",
                              b"@before_legacy@", b"@after_legacy@"):
                    self.assertNotIn(token, block)

    def test_finance_pages_distinguish_incompatible_source_from_failed_comparison(self):
        for reason, expected in ((b"Expected pre-journal LocalClub reports", copy.PageCopyRefused),
                                 (b"Expected unpaged LocalClub journal", copy.PageCopyRefused),
                                 (b"Page changed report rows", ValueError), (b"Unexpected page metadata", ValueError)):
            with self.subTest(reason=reason), patch.object(subprocess, "run") as process:
                process.return_value = subprocess.CompletedProcess([], 0, stdout=b"", stderr=reason)
                with self.assertRaises(ValueError) as error:
                    copy.migrate(self.db, self.state["CLUB_INSTALLATION"], {}, channels=False, page_format=3)
                self.assertIs(type(error.exception), expected)

    def test_journal_copy_only_adds_private_inputs_and_scoped_history(self):
        for version in (0, 2, 4, 6):
            with self.assertRaises(ValueError):
                copy.route(False, False, journal_format=version)
        for flag in ("accounts", "channels", "login_settings", "device_format", "reissue_format", "recovery",
                     "staff_format", "pay_format", "statement_format", "history_format", "finance_format",
                     "summary_format", "legacy_format"):
            with self.subTest(flag=flag), self.assertRaises(ValueError):
                copy.route(**dict({"accounts": False, "channels": False, "journal_format": 5}, **{flag: 5}))
        result = subprocess.CompletedProcess([], 0, stdout=b'migo_upgrade_complete = "ok"')
        with patch.object(subprocess, "run", return_value=result) as process:
            for version in (3, 5):
                self.assertEqual(copy.route(False, False, journal_format=version), (version, version))
                self.assertEqual(copy.migrate(self.db, self.state["CLUB_INSTALLATION"], {},
                                              channels=False, journal_format=version), {})
                block = process.call_args.kwargs["input"]
                for token in (b"BEGIN;\n", b"COMMIT;\n", b";\n\n", b"CREATE INDEX payment_issue_recent ",
                              b"CREATE FUNCTION club.finance_journal(", b"CREATE FUNCTION club.order_issues(",
                              b"SET LOCAL ROLE club_runtime;", b"DO $compare$", b"LIMIT 11"):
                    self.assertEqual(block.count(token), 1, token)
                self.assertEqual(block.count(b"GRANT "), 2)
                self.assertLess(block.index(b"DO $source$"), block.index(b"CREATE INDEX"))
                self.assertLess(block.index(b"DO $compare$"), block.index(b"COMMIT;"))
                compare = block.split(b"DO $compare$")[1].split(b"END $compare$;")[0]
                self.assertIn(b"FROM club.finance_reasons(1,1,lo,hi)", compare)
                self.assertIn(b"matched,NULL::bigint AS seat_no,reason", compare)
                self.assertEqual(compare.count(b"matched,seat_no,reason"), 2)
                self.assertIn(b"ORDER BY slot,ref,seat_no LIMIT 501", compare)
                self.assertIn(b"before_rows IS DISTINCT FROM after_rows", compare)
                for name in (b"seat_journal_rows", b"booking_journal_rows"):
                    self.assertIn(b"FROM club." + name + b"(t,v,first_slot,until_slot)", block)
                    self.assertIn(b"REVOKE ALL ON FUNCTION club." + name +
                                  b"(int,int,timestamptz,timestamptz) FROM PUBLIC,club_runtime;", block)
                for token in (b"CREATE ROLE", b"ALTER ROLE", b"ALTER TABLE", b"ALTER POLICY", b"DROP ",
                              b"CREATE OR REPLACE", b"INSERT INTO", b"DELETE FROM", b"-- include "):
                    self.assertNotIn(token, block)

    def test_journal_source_refusal_is_distinct_from_publication_failure(self):
        with patch.object(subprocess, "run") as process:
            for reason, expected in ((b"Expected pre-journal LocalClub reports", copy.JournalCopyRefused),
                                     (b"Unexpected journal metadata", ValueError),
                                     (b"Journal changed report rows", ValueError)):
                process.return_value = subprocess.CompletedProcess([], 0, stdout=b"", stderr=reason)
                with self.assertRaises(ValueError) as error:
                    copy.migrate(self.db, self.state["CLUB_INSTALLATION"], {}, channels=False, journal_format=5)
                self.assertIs(type(error.exception), expected)

    def test_owner_summary_is_opt_in_and_upgrades_only_the_classified_pair(self):
        for version in (0, 2, 4, 6):
            with self.assertRaises(ValueError):
                copy.route(False, False, summary_format=version)
        for flag in ("accounts", "channels", "login_settings", "device_format", "reissue_format", "recovery",
                     "staff_format", "pay_format", "statement_format", "history_format", "finance_format"):
            with self.subTest(flag=flag), self.assertRaises(ValueError):
                copy.route(**dict({"accounts": False, "channels": False, "summary_format": 5}, **{flag: 5}))
        result = subprocess.CompletedProcess([], 0, stdout=b'migo_upgrade_complete = "ok"')
        with patch.object(subprocess, "run", return_value=result) as process:
            for version in (3, 5):
                self.assertEqual(copy.route(False, False, summary_format=version), (version, version))
                self.assertEqual(copy.migrate(self.db, self.state["CLUB_INSTALLATION"], {},
                                              channels=False, summary_format=version), {})
                block = process.call_args.kwargs["input"]
                for token in (b"BEGIN;\n", b"COMMIT;\n", b";\n\n", b"CREATE OR REPLACE FUNCTION club.reconciliation(",
                              b"CREATE OR REPLACE FUNCTION club.seat_reconciliation(",
                              b"GRANT EXECUTE ON FUNCTION club.review_totals(", b"CREATE FUNCTION club.review_totals("):
                    self.assertEqual(block.count(token), 1, token)
                self.assertEqual(block.count(b"ALTER POLICY "), 6)
                self.assertEqual(block.count(b"GRANT "), 1)
                for name in (b"seat_review_rows", b"booking_review_rows"):
                    self.assertIn(b"REVOKE ALL ON FUNCTION club." + name +
                                  b"(int,int,timestamptz,timestamptz) FROM PUBLIC,club_runtime;", block)
                for token in (b"CREATE ROLE", b"ALTER ROLE", b"ALTER TABLE", b"DROP ", b"simulate_refunds",
                              b"INSERT INTO", b"DELETE FROM", b"-- include "):
                    self.assertNotIn(token, block)

    def test_legacy_reports_preserve_positional_clients_in_one_transaction(self):
        for version in (0, 2, 4, 6):
            with self.assertRaises(ValueError):
                copy.route(False, False, legacy_format=version)
        for flag in ("accounts", "channels", "login_settings", "device_format", "reissue_format", "recovery",
                     "staff_format", "pay_format", "statement_format", "history_format", "finance_format",
                     "summary_format"):
            with self.subTest(flag=flag), self.assertRaises(ValueError):
                copy.route(**dict({"accounts": False, "channels": False, "legacy_format": 5}, **{flag: 5}))
        result = subprocess.CompletedProcess([], 0, stdout=b'migo_upgrade_complete = "ok"')
        with patch.object(subprocess, "run", return_value=result) as process:
            for version in (3, 5):
                self.assertEqual(copy.route(False, False, legacy_format=version), (version, version))
                self.assertEqual(copy.migrate(self.db, self.state["CLUB_INSTALLATION"], {},
                                              channels=False, legacy_format=version), {})
                block = process.call_args.kwargs["input"]
                for token in (b"BEGIN;\n", b"COMMIT;\n", b";\n\n", b"CREATE OR REPLACE FUNCTION club.simulate_refunds(",
                              b"CREATE OR REPLACE FUNCTION club.seat_reconciliation(",
                              b"GRANT EXECUTE ON FUNCTION club.review_totals(",
                              b"GRANT EXECUTE ON FUNCTION club.finance_reasons("):
                    self.assertEqual(block.count(token), 1, token)
                self.assertEqual(block.count(b"ALTER POLICY "), 6)
                self.assertEqual(block.count(b"GRANT "), 2)
                self.assertEqual(block.count(b"CREATE OR REPLACE FUNCTION club.reconciliation("), 2)
                wrappers, reasons = block.rsplit(b"CREATE OR REPLACE FUNCTION club.reconciliation(", 1)[1].split(
                    b"CREATE FUNCTION club.finance_reasons(")
                self.assertNotIn(b"reason text", wrappers)
                self.assertIn(b"provider text, seat_no bigint)", wrappers)
                self.assertIn(b"WHERE club.actor()='finance' AND club.allowed(t,v)", reasons)
                self.assertIn(b"ORDER BY r.slot,r.ref,r.seat_no LIMIT 501", reasons)
                for token in (b"amount", b"provider"):
                    self.assertNotIn(token, reasons.split(b"$$;")[0])
                for token in (b"CREATE ROLE", b"ALTER ROLE", b"ALTER TABLE", b"DROP ", b"@legacy@", b"-- include "):
                    self.assertNotIn(token, block)

    def test_legacy_report_refusal_distinguishes_either_source_check_from_a_late_error(self):
        with patch.object(subprocess, "run") as process:
            for reason, expected in ((b"Expected earlier finance pair", copy.OwnerSummaryRefused),
                                     (b"Expected classified LocalClub reports", copy.OwnerSummaryRefused),
                                     (b"Unexpected owner summary metadata", ValueError)):
                process.return_value = subprocess.CompletedProcess([], 0, stdout=b"", stderr=reason)
                with self.assertRaises(ValueError) as error:
                    copy.migrate(self.db, self.state["CLUB_INSTALLATION"], {}, channels=False, legacy_format=5)
                self.assertIs(type(error.exception), expected)

    def test_summary_source_refusal_is_distinct_from_failed_execution(self):
        with patch.object(subprocess, "run") as process:
            for reason, expected in ((b"Expected classified LocalClub reports", copy.OwnerSummaryRefused),
                                     (b"Unexpected owner summary metadata", ValueError)):
                process.return_value = subprocess.CompletedProcess([], 0, stdout=b"", stderr=reason)
                with self.assertRaises(ValueError) as error:
                    copy.migrate(self.db, self.state["CLUB_INSTALLATION"], {}, channels=False, summary_format=3)
                self.assertIs(type(error.exception), expected)

    def test_finance_pair_only_on_a_same_format_copy(self):
        for version in (0, 2, 4, 6):
            with self.assertRaises(ValueError):
                copy.route(False, False, finance_format=version)
        for flag in ("accounts", "channels", "login_settings", "device_format", "reissue_format", "recovery",
                     "staff_format", "pay_format", "statement_format", "history_format"):
            with self.subTest(flag=flag), self.assertRaises(ValueError):
                copy.route(**dict({"accounts": False, "channels": False, "finance_format": 5}, **{flag: 5}))
        result = subprocess.CompletedProcess([], 0, stdout=b'migo_upgrade_complete = "ok"')
        with patch.object(subprocess, "run", return_value=result) as process:
            for version in (3, 5):
                self.assertEqual(copy.route(False, False, finance_format=version), (version, version))
                self.assertEqual(copy.migrate(self.db, self.state["CLUB_INSTALLATION"], {},
                                              channels=False, finance_format=version), {})
                block = process.call_args.kwargs["input"]
                for token in (b"BEGIN;\n", b"COMMIT;\n", b";\n\n", b"CREATE OR REPLACE FUNCTION club.reconciliation(",
                              b"CREATE OR REPLACE FUNCTION club.simulate_refunds("):
                    self.assertEqual(block.count(token), 1)
                self.assertEqual(block.count(b"CREATE OR REPLACE FUNCTION"), 2)
                for verb in (b"CREATE TABLE", b"DROP ", b"GRANT ", b"REVOKE ", b"ALTER ", b"DELETE ", b"TRUNCATE ",
                             b"-- include ", b"@reconciliation@", b"@simulate_refunds@"):
                    self.assertNotIn(verb, block)
                self.assertIn(f"UPDATE club.installation SET format={version} ".encode(), block)
                self.assertIn(b"LEFT JOIN LATERAL", block)
                self.assertNotIn(b"booking_review_rows", block)
                self.assertNotIn(b"SECURITY INVOKER", block)
                self.assertIn(b"WHERE club.actor()='finance' AND e.tenant=t", block)
                self.assertIn(b"diagnosis.reason IS NULL, e.provider\n", block)
                self.assertNotIn(b"provider text, reason text)", block)
                for alias in (b"r", b"p"):
                    self.assertIn(b"q.version)=(t,v,e.id," + alias + b".version-1)", block)

    def test_finance_unsupported_source_is_distinct_from_failed_execution(self):
        with patch.object(subprocess, "run") as process:
            for reason, expected in ((b"Expected earlier finance pair", copy.FinanceCopyRefused),
                                     (b"Finance projection mismatch", ValueError)):
                process.return_value = subprocess.CompletedProcess([], 0, stdout=b"", stderr=reason)
                with self.assertRaises(ValueError) as error:
                    copy.migrate(self.db, self.state["CLUB_INSTALLATION"], {}, channels=False, finance_format=3)
                self.assertIs(type(error.exception), expected)

    def test_existing_coach_projection_only_on_a_copy(self):
        for version in (2, 4, 6):
            with self.assertRaises(ValueError):
                copy.route(False, False, statement_format=version)
        for flag in ("accounts", "channels", "login_settings", "device_format", "reissue_format", "recovery",
                     "pay_format", "staff_format"):
            with self.subTest(flag=flag), self.assertRaises(ValueError):
                copy.route(**dict({"accounts": False, "channels": False, "statement_format": 5}, **{flag: 5}))
        result = subprocess.CompletedProcess([], 0, stdout=b'migo_upgrade_complete = "ok"')
        with patch.object(subprocess, "run", return_value=result) as process:
            for version in (3, 5):
                self.assertEqual(copy.route(False, False, statement_format=version), (version, version))
                self.assertEqual(copy.migrate(self.db, self.state["CLUB_INSTALLATION"], {},
                                              channels=False, statement_format=version), {})
                block = process.call_args.kwargs["input"]
                self.assertEqual(block.count(b"BEGIN;\n"), 1)
                self.assertEqual(block.count(b"COMMIT;\n"), 1)
                self.assertEqual(block.count(b";\n\n"), 1)
                self.assertEqual(block.count(b"CREATE OR REPLACE FUNCTION club.coach_lessons"), 1)
                self.assertIn(b"LEFT JOIN LATERAL", block)
                for verb in (b"CREATE TABLE", b"DROP ", b"GRANT ", b"REVOKE ", b"DELETE ", b"TRUNCATE ",
                             b"UPDATE club.coach_", b"INSERT INTO", b"-- include "):
                    self.assertNotIn(verb, block)
                self.assertIn(f"UPDATE club.installation SET format={version} ".encode(), block)

    def test_coach_pay_stays_off_other_routes(self):
        for flag in ("accounts", "channels", "login_settings", "device_format", "reissue_format", "recovery", "staff_format"):
            with self.subTest(flag=flag), self.assertRaises(ValueError):
                copy.route(**dict({"accounts": False, "channels": False, "pay_format": 5}, **{flag: 5}))
        for version in (2, 4, 6):
            with self.assertRaises(ValueError):
                copy.route(False, False, pay_format=version)
        result = subprocess.CompletedProcess([], 0, stdout=b'migo_upgrade_complete = "ok"')
        with patch.object(subprocess, "run", return_value=result) as process:
            for version in (3, 5):
                self.assertEqual(copy.route(False, False, pay_format=version), (version, version))
                self.assertEqual(copy.migrate(self.db, self.state["CLUB_INSTALLATION"], {},
                                              channels=False, pay_format=version), {})
                block = process.call_args.kwargs["input"]
                self.assertEqual(block.count(b"BEGIN;\n"), 1)
                self.assertEqual(block.count(b"COMMIT;\n"), 1)
                self.assertEqual(block.count(b";\n\n"), 1)
                self.assertEqual(block.count(b"CREATE TABLE club.coach_policy "), 1)
                self.assertEqual(block.count(b"CREATE TABLE club.coach_accrual "), 1)
                self.assertNotIn(b"CREATE TABLE club.channel_", block)
                self.assertNotIn(b"-- include ", block)
                self.assertIn(f"UPDATE club.installation SET format={version} ".encode(), block)

    def test_one_transaction_for_each_route(self):
        result = subprocess.CompletedProcess([], 0, stdout=b'migo_upgrade_complete = "ok"')
        with patch.object(subprocess, "run", return_value=result) as process:
            for start, target in ((2, 3), (2, 5), (3, 5), (4, 5), (5, 5)):
                opt_in = start < 4 and target == 5
                extra = copy.migrate(self.db, self.state["CLUB_INSTALLATION"], {},
                                     channels=opt_in, accounts=start == 2, login_settings=start == 5)
                block = process.call_args.kwargs["input"]
                self.assertIn(f"format={start} AND id=".encode(), block)
                self.assertIn(f"UPDATE club.installation SET format={target} ".encode(), block)
                self.assertNotIn(b"club.coach_policy", block)
                self.assertEqual(block.count(b"BEGIN;\n"), 1)
                self.assertEqual(block.count(b"COMMIT;\n"), 1)
                self.assertEqual(block.count(b"CREATE TABLE club.staff_identity "), int(start == 2))
                self.assertEqual(block.count(b"DROP COLUMN digest;"), int(start == 2))
                self.assertEqual(block.count(b"CREATE OR REPLACE FUNCTION club.enroll("), int(start == 2))
                self.assertEqual(block.count(b"CREATE ROLE channel_writer "), int(opt_in))
                self.assertEqual(block.count(b"INSERT INTO migo_channel.installation"), int(opt_in))
                self.assertEqual(block.count(b"DROP FUNCTION club.link_status()"), int(start == 4))
                self.assertEqual(block.count(b"CREATE FUNCTION club.link_status()"), int(target == 5 and start < 5))
                self.assertEqual(block.count(b"CREATE TABLE club.channel_removal("), int(target == 5 and start < 5))
                self.assertEqual(block.count(b"CREATE TABLE club.channel_login ("), int(target == 5))
                self.assertEqual(block.count(b";\n\n"), 1)
                self.assertFalse(b"@" in block or b"-- include " in block)
                self.assertEqual(set(extra), set(copy.CHANNEL_PASSWORDS) if opt_in else set())
                self.assertEqual(len(set(extra.values())), len(extra))
                for password in extra.values():
                    self.assertTrue(len(password) == 64 and block.count(password.encode()) == 1)
                    self.assertFalse(password in str(process.call_args.args) or password in str(process.call_args.kwargs["env"]))
                self.assertFalse(any(value.encode() in block for name, value in self.state.items()
                                     if name.endswith("_PASSWORD")))

    def test_refuse_nested_existing_or_relative_destination(self):
        for dest in (self.source, self.db / "nested", Path("relative"), self.db / ".." / "new"):
            with self.subTest(dest=dest), self.assertRaises(ValueError):
                copy.upgrade(self.source, dest)
        self.dest.mkdir()
        (self.dest / "keep").touch()
        with self.assertRaises(ValueError):
            copy.upgrade(self.source, self.dest)
        self.assertTrue((self.dest / "keep").exists())

    def test_external_files_and_config(self):
        (self.db / "pg_tblspc" / "external").mkdir()
        self.refused()
        (self.db / "pg_tblspc" / "external").rmdir()
        outside = self.root / "external"
        outside.touch()
        linked = self.db / "linked"
        linked.hardlink_to(outside)
        self.refused()
        linked.unlink()
        for name, line in (("postgresql.conf", "data_directory = 'elsewhere'"),
                           ("postgresql.auto.conf", "include = 'elsewhere'"),
                           ("pg_hba.conf", "host all all 127.0.0.1/32 trust")):
            file = self.db / name
            before = file.read_bytes()
            file.write_text(line)
            self.refused()
            file.write_bytes(before)

    def test_reject_broken_group_before_retag(self):
        with installation(self.source, None, copy.ROOT) as old:
            publish_links(self.source, old, [])
        state = reopen(self.source)
        state["staff_links"]["groups"].append({})
        self.marker.write_text(json.dumps(state))
        self.refused()

    def test_single_user_exit_zero_without_result_is_not_success(self):
        for out in (b"", b"migo_upgrade_complete (typeid = 25)", b'migo_upgrade_complete = "ok"'*2):
            with patch.object(subprocess, "run", return_value=subprocess.CompletedProcess([], 0, stdout=out)), \
                    self.assertRaises(ValueError):
                copy.upgrade(self.source, self.dest)
            self.assertFalse(self.dest.exists())
            self.assertFalse(list(self.root.glob(".migo-copy-*")))

    def test_restart_failure_or_new_destination_does_not_replace_anything(self):
        def competing_writer(*args, **kwargs):
            self.dest.mkdir()
            (self.dest / "original").touch()

        with patch.object(copy, "migrate", return_value={}), patch.object(copy, "run", side_effect=ValueError), \
                self.assertRaises(ValueError):
            copy.upgrade(self.source, self.dest)
        self.assertFalse(self.dest.exists())
        with patch.object(copy, "migrate", return_value={}), patch.object(subprocess, "run"), \
                patch.object(copy, "run", side_effect=competing_writer), \
                self.assertRaises(ValueError):
            copy.upgrade(self.source, self.dest)
        self.assertTrue((self.dest / "original").exists())
        self.assertFalse(list(self.root.glob(".migo-copy-*")))
        self.assertEqual(self.state, reopen(self.source))

    def test_failed_flush_after_database_commit_refuses_publication(self):
        with patch.object(copy, "migrate", return_value={}), patch.object(copy, "run"), \
                patch.object(subprocess, "run", side_effect=subprocess.CalledProcessError(1, ["initdb"])), \
                self.assertRaises(subprocess.CalledProcessError):
            copy.upgrade(self.source, self.dest)
        self.assertFalse(self.dest.exists())
        self.assertFalse(list(self.root.glob(".migo-copy-*")))
        self.assertEqual(self.state, reopen(self.source))

    def test_only_publish_verified_copy_with_retagged_groups(self):
        with installation(self.source, None, copy.ROOT) as old:
            publish_links(self.source, old, [])
        original = self.marker.read_bytes()
        (self.source / "old.log").touch()
        with patch.object(copy, "migrate", return_value={}), patch.object(subprocess, "run") as sync, \
                patch.object(copy, "run") as verify:
            copy.upgrade(self.source, self.dest)
        sync.assert_called_once()
        verify.assert_called_once()
        self.assertTrue(verify.call_args.kwargs["verify_upgrade"])
        self.assertEqual(self.marker.read_bytes(), original)
        result = reopen(self.dest)
        self.assertEqual(result["format"], "local-club/5")
        self.assertEqual(result["staff_links"]["groups"], [])
        self.assertNotEqual(result["staff_links"]["tag"], reopen(self.source)["staff_links"]["tag"])
        self.assertFalse((self.dest / "old.log").exists())
