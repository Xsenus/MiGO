"""Cold-copy acceptance criteria for the closed synthetic D4 stand."""
import asyncio
import base64
from copy import deepcopy
from hashlib import sha256
import json
from pathlib import Path
import tempfile
from types import SimpleNamespace
from unittest import TestCase
from unittest.mock import AsyncMock, Mock, patch

import probe_booking_confirm as d4
import probe_effective_availability as d5


def uid(family, number):
    return f"{family}0000000-0000-0000-0000-{number:012}"


class ConfirmRecoveryTest(TestCase):
    def setUp(self):
        receipts = [
            {"tenant_id": uid(1, tenant), "venue_id": uid(2, venue), "booking_id": uid(4, i),
             "snapshot_id": uid(5, i), "fingerprint": str(i), "operation": "confirm_booking"}
            for i, (tenant, venue) in enumerate(((1, 1), (1, 2), (2, 1)), 1)
        ]
        events = [
            {**{k: row[k] for k in ("tenant_id", "venue_id", "booking_id", "snapshot_id")},
             "event_kind": "booking.confirmed", "event_version": 1, "recorded_at": "2042-02-01T10:00:00+00:00"}
            for row in receipts
        ]
        self.data = {
            "migo_booking.booking": [{"id": i} for i in range(3)],
            "migo_booking.booking_snapshot": [{"version": 1}] * 3,
            "migo_booking.snapshot_requirement": [{"kind": "court"}] * 5,
            "migo_booking.allocation": [{"id": i} for i in range(5)],
            "migo_d4_confirm.receipt": receipts,
            "migo_d4_effect.audit_transition": deepcopy(events),
            "migo_d4_effect.outbox_event": deepcopy(events),
            "migo_d4_confirm.venue_permission": [{"revoked_at": None}] * 3,
            "migo_session_store.verified_session": [{"revoked_at": None}],
            "migo_session_store.membership_admission": [{"admission_id": uid(7, 6)}],
            "migo_d2_scope.venue_admission": [{"venue_id": uid(2, 1)}],
            "migo_c1_read.tenant_state": [{"enabled": True}],
            "migo_c1_read.venue_grant": [{"active": True}],
            "guards": True,
            "effects": [
                [uid(1, tenant), uid(2, venue), key, kind, uid(3, resource), tenant == 1, venue == 2]
                for tenant, venue, key, kind, resource in (
                    (1, 1, "fixture-d4-shared-key", "court", 1),
                    (1, 1, "fixture-d4-shared-key", "coach", 3),
                    (1, 2, "fixture-d4-court-only", "court", 2),
                    (2, 1, "fixture-d4-shared-key", "court", 1),
                    (2, 1, "fixture-d4-shared-key", "coach", 3),
                )
            ],
        }

    def simulate_restart(self, *, code=0, suffix="", row=2, changed=False, connected=False, diagnostics=""):
        self.source = SimpleNamespace(env={}, socket="source")
        receipts = self.data["migo_d4_confirm.receipt"]
        for i, receipt in enumerate(receipts):
            receipt["command_key"] = "fixture-d4-court-only" if i == 1 else "fixture-d4-shared-key"
            receipt["principal_id"] = uid(3, 6)
        returned = receipts[row]
        line = " ".join(returned[key] for key in ("venue_id", "booking_id", "snapshot_id")) + "\n"
        self.proc = self.enterContext(patch.object(d4.subprocess, "run",
            return_value=SimpleNamespace(returncode=code, stdout=line+suffix, stderr=diagnostics)))
        after = deepcopy(self.data)
        if changed:
            after["migo_booking.allocation"][0]["id"] = 42
        self.snapshot = self.enterContext(patch.object(d4, "recovery_snapshot", side_effect=[self.data, after]))
        self.closed = self.enterContext(patch.object(d4, "bootstrap", return_value="f" if connected else "t"))
        self.logged = self.enterContext(patch("builtins.print"))
        d4.lookup_after_exit(self.source, "dotnet", "resolver-fixture", "writer-fixture")

    def test_restart_passes_no_receipt_or_control_credentials(self):
        self.simulate_restart()
        self.assertEqual(self.closed.call_count, 2)
        self.assertEqual(self.snapshot.call_count, 2)
        self.proc.assert_called_once()
        self.assertEqual(self.proc.call_args.args[0], ["dotnet", d4.SCHEDULE_READ_PROBE,
                                                        "--lookup-durable-booking", "source"])
        self.assertEqual(self.proc.call_args.kwargs["input"], "resolver-fixture\nwriter-fixture\n")
        self.assertTrue(self.proc.call_args.kwargs["capture_output"])
        self.assertNotIn(uid(4, 3), str(self.logged.call_args_list))

    def test_restart_rejects_another_club_with_identical_key(self):
        with self.assertRaises(RuntimeError):
            self.simulate_restart(row=0)

    def test_restart_requires_quiet_process_and_exact_success(self):
        for case in ({"code": 1}, {"suffix": "other\n"}, {"diagnostics": "unexpected"}):
            with self.subTest(case=case):
                with self.assertRaises(RuntimeError) as error:
                    self.simulate_restart(**case)
                self.assertNotIn(uid(4, 3), str(error.exception))

    def test_restart_rejects_any_change_even_with_matching_totals(self):
        with self.assertRaises(RuntimeError):
            self.simulate_restart(changed=True)

    def test_restart_cannot_share_a_live_backend(self):
        with self.assertRaises(RuntimeError):
            self.simulate_restart(connected=True)
        self.proc.assert_not_called()

    def test_require_exact_audit_and_outbox_on_source_before_dump(self):
        for table in ("migo_d4_effect.audit_transition", "migo_d4_effect.outbox_event"):
            for name, value in (("booking_id", uid(4, 2)), ("snapshot_id", uid(5, 1)), ("tenant_id", uid(1, 1)),
                                ("venue_id", uid(2, 2)), ("recorded_at", "2042-02-01T10:00:01+00:00"),
                                ("event_kind", "booking.moved"), ("event_version", True), ("payload", "redacted")):
                with self.subTest(table=table, field=name), self.assertRaises(RuntimeError):
                    data = deepcopy(self.data)
                    data[table][2][name] = value
                    d4.verify_recovery(data)

    def test_no_missing_or_duplicate_pair_even_with_matching_counts(self):
        for table in ("migo_d4_confirm.receipt", "migo_d4_effect.audit_transition", "migo_d4_effect.outbox_event"):
            with self.subTest(table=table), self.assertRaises(RuntimeError):
                data = deepcopy(self.data)
                data[table][0] = deepcopy(data[table][1])
                d4.verify_recovery(data)

    def test_pair_order_is_independent_of_receipt_order(self):
        self.data["migo_d4_effect.audit_transition"].reverse()
        d4.verify_recovery(self.data)

    def test_another_operation_cannot_produce_a_confirmation(self):
        self.data["migo_d4_confirm.receipt"][0]["operation"] = "promote_enrolled_hold"
        with self.assertRaises(RuntimeError):
            d4.verify_recovery(self.data)

    def test_compare_every_persisted_field_even_with_matching_counts(self):
        d4.verify_recovery(self.data, deepcopy(self.data))
        for table in set(self.data) - {"guards", "effects"}:
            with self.subTest(table=table), self.assertRaises(RuntimeError):
                copy = deepcopy(self.data)
                copy[table][0]["changed"] = True
                d4.verify_recovery(self.data, copy)
        for value in (True, 1.0, "1"):
            with self.subTest(value=value), self.assertRaises(RuntimeError):
                copy = deepcopy(self.data)
                copy["migo_booking.booking_snapshot"][0]["version"] = value
                d4.verify_recovery(self.data, copy)

    def test_reject_incomplete_source_before_dump(self):
        for name in self.data:
            with self.subTest(name=name), self.assertRaises(RuntimeError):
                data = deepcopy(self.data)
                if name == "guards":
                    data[name] = False
                else:
                    data[name].pop()
                d4.verify_recovery(data)

    def test_reject_wrong_club_resource_or_revocation_on_source_itself(self):
        for row, field, value in ((4, 0, uid(1, 1)), (2, 1, uid(2, 1)), (2, 2, "fixture-d4-second-resource"),
                                  (2, 3, "coach"), (3, 4, uid(3, 2)), (0, 5, False), (2, 6, False), (1, 5, 1)):
            with self.subTest(row=row, field=field), self.assertRaises(RuntimeError):
                data = deepcopy(self.data)
                data["effects"][row][field] = value
                d4.verify_recovery(data)

    def test_missing_executable_inventory_is_not_a_valid_snapshot(self):
        for module in (d4, d5):
            with self.subTest(module=module.__name__), patch.object(module, "bootstrap", return_value=json.dumps(self.data)):
                with self.assertRaisesRegex(RuntimeError, "^routines$"):
                    module.recovery_snapshot(object())

    def test_receipt_guards_reject_drift_without_echoing_function_or_booking_data(self):
        for module in (d4, d5):
            profile = module is d5
            cases = [
                ("routines", "migo_booking.reject_existing_change", "body"),
                ("routines", "migo_d4_effect.record_confirm", "owner"),
                ("triggers", "d4_record_confirm", "enabled"),
            ]
            if profile:
                cases += [
                    ("triggers", "d5_price_immutable", "function"),
                    ("routines", "migo_d5_bridge.matches_placement", "body"),
                    ("routines", "migo_d5_bridge.read_occupancy", "types"),
                    ("routines", "migo_booking.guard_hold_booking", "body"),
                    ("triggers", "d6_00_hold_holder", "events"),
                ]
            for category, name, field in cases:
                snapshot = {**self.data, **d4.confirmation_metadata(availability=profile)}
                row = next(item for item in snapshot[category] if item["name"] == name)
                row[field] = "private-fixture-sentinel"
                with self.subTest(profile=profile, name=name), patch.object(module, "bootstrap", return_value=json.dumps(snapshot)):
                    with self.assertRaisesRegex(RuntimeError, "^" + category + "$"):
                        module.recovery_snapshot(object())

    def test_d4_and_d5_inventories_are_not_interchangeable(self):
        for profile in (True, False):
            other = d4.confirmation_metadata(availability=not profile)
            for category in ("routines", "triggers"):
                inventory = d4.confirmation_metadata(availability=profile)
                inventory[category] = other[category]
                with self.subTest(profile=profile, category=category), self.assertRaisesRegex(RuntimeError, "^" + category + "$"):
                    d4.checked_snapshot(json.dumps({**self.data, **inventory}), availability=profile)

    def test_read_only_snapshot_uses_compiled_fixture_names(self):
        contents = {**self.data, **d4.confirmation_metadata(availability=False)}
        with patch.object(d4, "bootstrap", return_value=json.dumps(contents)) as sql:
            self.assertEqual(self.data, d4.recovery_snapshot(object()))
        query = sql.call_args.args[2].strip()
        self.assertTrue(query.startswith("BEGIN READ ONLY;"))
        self.assertIn("sha256(convert_to(p.prosrc", query)
        self.assertIn("FROM pg_trigger", query)
        self.assertTrue(query.endswith("ROLLBACK;"))
        for name in self.data.keys() - {"guards", "effects"}:
            self.assertIn("FROM " + name, query)

    def test_reject_empty_row_even_with_matching_counts(self):
        for row in (None, {}, []):
            with self.subTest(row=row), self.assertRaises(RuntimeError):
                self.data["migo_d4_confirm.receipt"][1] = row
                d4.verify_recovery(self.data)

    def test_require_private_regular_archive(self):
        for mode, size in ((0o100644, 128), (0o120600, 128), (0o100600, 5)):
            with self.subTest(mode=mode, size=size), self.assertRaises(RuntimeError):
                d4.validate_archive(SimpleNamespace(lstat=lambda: SimpleNamespace(st_mode=mode, st_size=size)))
        d4.validate_archive(SimpleNamespace(lstat=lambda: SimpleNamespace(st_mode=0o100600, st_size=128)))

    def mock_recovery(self):
        self.source = SimpleNamespace(bin=None, env={}, socket="source")
        self.target = self.enterContext(patch.object(d4, "Database")).return_value
        self.target.socket = "copy"
        self.markers = self.enterContext(patch.object(d4, "cluster_marker", side_effect=["1", "2"]))
        self.check = self.enterContext(patch.object(d4.c6, "check_roles"))
        self.recorder = self.enterContext(patch.object(d4.confirm_effects, "check_recorder"))
        self.closed = self.enterContext(patch.object(d4, "bootstrap", return_value="t"))
        self.prepare = self.enterContext(patch.object(d4.c6, "prepare_target"))
        self.d2 = self.enterContext(patch.object(d4, "manifest_matches", return_value=True))
        self.d4 = self.enterContext(patch.object(d4, "check_manifest", return_value=True))
        self.result = self.enterContext(patch.object(d4, "recovery_snapshot", return_value=self.data))
        self.message = self.enterContext(patch("builtins.print"))
        self.enterContext(patch.object(d4, "validate_archive"))

        def dump_or_restore(db, label, command, *args):
            if command == "pg_dump":
                args[-1].write_bytes(b"fixture")
                self.addCleanup(lambda: self.assertFalse(args[-1].parent.exists()))
            else:
                self.assertEqual(args[-1].read_bytes(), b"fixture")

        self.archive = self.enterContext(patch.object(d4.c6, "archive_command", side_effect=dump_or_restore))

    def test_closed_copy_and_source_verified_before_success(self):
        self.mock_recovery()
        d4.restore_confirm(self.source, {})
        for check in (self.check, self.closed, self.d2, self.d4, self.recorder, self.result):
            self.assertEqual([call.args[0] for call in check.call_args_list], [self.source, self.target, self.source])
        self.assertEqual([call.args[2] for call in self.check.call_args_list], [["migo_api"], [], ["migo_api"]])
        dump, restore = self.archive.call_args_list
        self.assertEqual(dump.args[2:-1], ("pg_dump", "--format=custom", "--file"))
        self.assertEqual(restore.args[2:-1], ("pg_restore", "--single-transaction", "--exit-on-error"))
        self.message.assert_called_once()

    def test_live_backend_blocks_dump(self):
        self.mock_recovery()
        self.closed.return_value = "f"
        with self.assertRaisesRegex(RuntimeError, "live backend"):
            d4.restore_confirm(self.source, {})
        self.archive.assert_not_called()
        self.message.assert_not_called()

    def test_same_cluster_blocks_restore(self):
        self.mock_recovery()
        self.markers.side_effect = ["1", "1"]
        with self.assertRaisesRegex(RuntimeError, "separate PostgreSQL"):
            d4.restore_confirm(self.source, {})
        self.prepare.assert_not_called()
        self.archive.assert_called_once()
        self.message.assert_not_called()

    def test_copy_drift_and_interruption_never_report_success(self):
        self.mock_recovery()
        changed = deepcopy(self.data)
        changed["migo_d4_confirm.receipt"][1]["fingerprint"] = "changed"
        for error, results in ((RuntimeError, [self.data, changed]),
                               (RuntimeError, [self.data, self.data, changed]),
                               (KeyboardInterrupt, [self.data, KeyboardInterrupt()])):
            self.markers.side_effect = ["1", "2"]
            self.result.side_effect = results
            with self.subTest(error=error, count=len(results)), self.assertRaises(error):
                d4.restore_confirm(self.source, {})
            self.message.assert_not_called()

    def test_scoped_copy_read_is_between_closed_image_checks(self):
        self.mock_recovery()
        roles = d4.recovery_roles(json.loads(d4.D2_CONTRACT.read_text(encoding="utf-8")))
        checked = []

        def observe(db, expected):
            checked.append(db)
            return self.data

        d4.restore_closed(self.source, roles, {}, observe, read_copy=lambda db: checked.append(("read", db)))
        self.assertEqual(checked, [self.source, self.target, ("read", self.target), self.target, self.source])
        self.assertEqual([call.args[2] for call in self.check.call_args_list], [["migo_api"], [], [], ["migo_api"]])

    def test_failed_reader_still_checks_closed_copy(self):
        self.mock_recovery()
        roles = d4.recovery_roles(json.loads(d4.D2_CONTRACT.read_text(encoding="utf-8")))

        def stop(db):
            raise KeyboardInterrupt

        with self.assertRaises(KeyboardInterrupt):
            d4.restore_closed(self.source, roles, {}, lambda db, expected: self.data, read_copy=stop)
        self.assertEqual([call.args[0] for call in self.check.call_args_list], [self.source, self.target, self.target])
        self.message.assert_not_called()


SOURCE_EVIDENCE = "D5 receipt evidence: v2/" + "A5" * 32
TAB_EVIDENCE = "D5 tab evidence: " + "B2" * 32
DIRECTORY_EVIDENCE = "D5 directory evidence: " + "C3" * 32
ORDER_BYTES = b'{"version":1,"fixture":true}'
ORDER_HASH = sha256(ORDER_BYTES).hexdigest().upper()
ORDER_LINE = "D5 order backup: " + ORDER_HASH
LESSON_BYTES = b"sealed-fixture"
LESSON_MARK = "01" + sha256(LESSON_BYTES).hexdigest().upper()
LESSON_LINE = "D5 lesson backup: " + LESSON_MARK


def lesson_fixture(case):
    root = Path(case.enterContext(tempfile.TemporaryDirectory(prefix="migo-d5-lessons-")))
    (root / "keys").mkdir()
    (root / "keys" / "key-10000000-0000-0000-0000-000000000001.xml").write_bytes(b"fixture")
    (root / "vault").mkdir()
    (root / "vault" / "latest.bin.lock").touch()
    (root / "vault" / "latest.bin").write_bytes(LESSON_BYTES)
    return d5.LessonBackup(root, LESSON_MARK, sha256(b"fixture").digest())
DIRECTORY_TIMES = "D5 directory us list/id/time n=100 p50/p95/p99: 10/20/30 11/21/31 12/22/32"


class ReplicaExchangeTest(TestCase):
    pair = {"Active": {"Contents": "active"}, "Neighbor": {"Contents": "neighbor"}}
    announcement = {"Revision": 4}
    transfer = base64.b64encode(json.dumps({
        **pair, "Stopped": {"Manifest": announcement, "Contents": "cGF1c2U="}
    }).encode())

    def setUp(self):
        self.sent = []

    def reader(self, label, replies=(b"active\n", b"withheld\n", b"paused\n"), trailing=b"", err=b""):
        reader = Mock(returncode=None)
        reader.stdin.write.side_effect = lambda value: self.sent.append((label, base64.b64decode(value)))
        reader.stdin.drain = AsyncMock()
        reader.stdout.readline = AsyncMock(side_effect=replies)

        async def finish():
            reader.returncode = 0
            return trailing, err

        reader.communicate = AsyncMock(side_effect=finish)
        return reader

    def test_both_readers_acknowledge_before_either_body_and_no_database_is_passed(self):
        left, right = self.reader("a"), self.reader("b")
        with patch.object(asyncio, "create_subprocess_exec", side_effect=[left, right]) as start:
            asyncio.run(d5.follow_tariffs("dotnet", self.transfer))
        self.assertEqual(len(start.await_args_list), 2)
        for call in start.await_args_list:
            self.assertEqual(call.args, ("dotnet", d5.SCHEDULE_READ_PROBE, "--follow-tariff-history"))
            self.assertEqual(call.kwargs["env"], d5.clean_env())
        self.assertEqual([label for label, _ in self.sent], list("ababba"))
        self.assertEqual([json.loads(data) for _, data in self.sent[:4]],
                         [self.pair, self.pair, self.announcement, self.announcement])
        self.assertEqual(self.sent[4:], [("b", b"pause"), ("a", b"pause")])
        for reader in (left, right):
            reader.kill.assert_not_called()
            reader.stdin.close.assert_called_once()

    def test_no_delivery_after_wrong_or_missing_ack_and_reap_both_readers(self):
        for reply in (b"", b"active\n", b"paused\n", b"withheld twice\n"):
            self.sent.clear()
            left = self.reader("a")
            right = self.reader("b", (b"active\n", reply))
            with patch.object(asyncio, "create_subprocess_exec", side_effect=[left, right]), self.assertRaises(RuntimeError):
                asyncio.run(d5.follow_tariffs("dotnet", self.transfer))
            self.assertEqual(len(self.sent), 4)
            for reader in (left, right):
                reader.kill.assert_called_once()
                reader.communicate.assert_awaited_once()

    def test_failed_second_start_and_unexpected_output_stop_the_first_reader(self):
        for second in (OSError(), self.reader("b", trailing=b"x"), self.reader("b", err=b"x")):
            first = self.reader("a")
            with patch.object(asyncio, "create_subprocess_exec", side_effect=[first, second]), \
                    self.assertRaises((OSError, RuntimeError)):
                asyncio.run(d5.follow_tariffs("dotnet", self.transfer))
            first.kill.assert_called_once()
            first.communicate.assert_awaited_once()


class PriceSelectionEvidenceTest(TestCase):
    lessons = "D5 web lessons: D2 and Next.js read A 45 and B 30/45/60/90, exact choice verified, second device isolated, stale view, club switch and changed amount denied, writes blocked."
    lesson_confirmation = "D5 lesson confirmation: Next.js West 30/45, verified 1950 - 150, one dispatch, discarded reply, exact receipt recovered by read, second device denied, fresh login read with original proof only, host restarted, protected journal unchanged and original receipt matched, stale snapshot rejected, writer stopped before and after acceptance, incomplete backup rejected, joint rollback rejected, independent backup restored into fresh directories."
    durations = "D5 durations: A 45 only before the break then none, B 30/45/60/90 at 1200/1800/2400/3600 both times, swapped choices denied, draft checked."
    free_starts = "D5 draft starts: A 1350/1350/0 then 0, B 1800/1800/1800/1700/1500 both times, foreign route denied, live prices unchanged."
    selection = "D5 selection: same time and price, new ID required for A, original B still valid."
    tariff = "D5 tariff: two independent books accepted one publication, waiting confirmation and selection declined, equal total in A, B unchanged."
    shared = "D5 shared tariff: repriced after inserts, all effects rolled back, both books require a new selection, B unchanged."
    revisions = "D5 tariff history: restart from pause and live catch-up agree, old version IDs rejected, B unchanged, no ledger writes."
    future = "D5 future rate: A interval repriced to 1300, original booking and receipt still 1100, B selection still 1800. Staff revocation denied, one local audit row after replay."
    batch = "D5 batch rates: two windows in revision 3, 1400 across five slices, one additional audit row after replay, original 1100 and B 1800 unchanged."
    preview = (
        "D5 staff draft: A agreed 1100, current 1300, proposed 1400. B agreed 1800, proposed 1500. Equal morning plan denied, no preview writes."
        " Without tab: time and ID matched both full previews, wrong offset, buffer, foreign and unpriced denied."
        " Ordinary receipt unchanged across refusal, unpriced denied by time and ID."
        " Published history by time and ID: A 1100/1300/1400/paused, B 1950 less 150, no later rates."
        " Stale group: 450 to 650 blocked, disjoint rows reviewed at 2 and published once at 3."
        " Resolution: 1250 or 1400 by time and ID, kept current row, alternative and old choices denied."
        " History preview: 650 to 450, 1400 to 1200 by time and ID, booked 1100 unchanged, paused publication denied."
    )
    transfer = "D5 tariff transfer: YWJj"
    comparison = "D5 tariff comparison: receipt A 1100 matched revision 1, later bases 1300 and 1400 then paused, writes blocked, B and revoked denied. A resumed at 1100 with new rates, B/A/B exact, swapped quotes denied."
    replica = "D5 replica: notice after inserts rolled back A, no old or new offers until valid data, fresh choice required at 1100, B stayed 1800."
    publisher = "D5 publisher: revision changed after inserts without notice, A rolled back, two readers refreshed at 1100, B stayed 1800, original booking retained."
    live = "D5 live replicas: two independent readers withheld A before delivery, paused in reverse order, B stayed 1800."
    offline = "D5 offline tariffs: A 1100/1300/1400 then paused, B 1800, old IDs denied, reader only."

    history = "D5 price history: original 1100 and two rates after reload, wrong receipt, club and revoked session denied, in-memory payload."

    priced = "D5 priced confirmation: tariff changed during wait, expiry rolled back pending rows, original replayed, equal-total replacement and missing selection denied."

    stored = "D5 stored price: lost response recovered with exact receipt and document, wrong offset, offer, edition, club and session revoked during tenant wait denied."
    choice = "D5 choice recovery: original selection matched without service configuration, no duplicate, wrong offer, resources, key, club and revoked session denied."
    left = "41000000-0000-0000-0000-000000000001"
    web_history = "D5 web history: shared staff login, current view and logout, two devices, Next.js and D2 on source with writes blocked, exact time and ID agreed at 1100, 2/1/0 venues for A/B/revoked, wrong placement, site and stale view denied, live A reorder during final D2 denied the pending receipt, both devices recovered court 2 at 1100, B unchanged, initial list changed twice during final D2, 503 then retry on both A devices, separate order publisher, cold and resumed desks at A4 B1, B retained its own UTC receipt at 1800 by time and ID."
    booking_history = "D5 booking history: without a tab, exact court time and booking ID agree at 1100, 12 scoped plans with both common buffer edges and overflow limits, writes blocked, B denied A, ID lookup cancelled during wait, time lookup denied after D2 revocation, held HTTP receipt denied with 403, B device still current, same clean backend."
    right = "41000000-0000-0000-0000-000000000002"
    tab = 'D5 tab transfer: {"key":"saved"}\t{"booking":"match"}' + f"\t{left}\t{right}\t{left}"
    tab_result = "D5 tab recovery: D2 partition survived a new session, sessionStorage retained 1100, late result ignored, exact receipt cleared only A, B and revoked denied."

    parallel = "".join(f"{n} {busy} 100 {busy * 510} 110/120/130 0/1/2 4/5/7 8/9/12 11/13/15 21/23/26 35/42/47\n"
                       for n, busy in ((1, 0), (1, 1), (2, 1), (2, 0), (3, 0), (3, 1)))
    permissions = "permission 299 1 800/1000/1100 150/189/250 810/900/975 148/240/250 803/909/996 152/222/227\n"
    recorder = "recorder 295 5 700/800/960 110/125/153 680/735/849 118/137/157 711/809/842 140/158/162\n"
    paced = "".join(f"{label} {n} {busy} 100 {busy * 200} {busy * 93} 0 2100/2500/3100 10/20/45 2110/2560/3160 " +
                    ("3 2300/2700/3300 120/890/5050 2540/3640/7720\n" if busy else "0 0/0/0 0/0/0 0/0/0\n")
                    for n, busy in ((1, 0), (1, 1), (2, 1), (2, 0), (3, 0), (3, 1))
                    for label in (("paced", "plain") if (n != 2) != bool(busy) else ("plain", "paced")))
    candidate = recorder.replace("recorder", "candidate")
    profiles = ("17 440 20400 300 18 1220 200 1024 0 34 101 32 2 0\n"
                "1220 4 200 11/100/125/201 20/150/200/202 30/160/190/203\n"
                "101 1 32 10/20/21/32 12/24/25/36 10/16/18/39\n" + parallel + permissions + recorder +
                "wait 2508\n" + paced + candidate)

    def check_run(self, *selection, tariff=(tariff,), history=(history,), priced=(priced,), stored=(stored,),
                  shared=(shared,), revisions=(revisions,), future=(future,), batch=(batch,), evidence=(SOURCE_EVIDENCE,),
                  transfer=(transfer,), comparison=(comparison,), replica=(replica,), preview=(preview,),
                  free_starts=(free_starts,), durations=(durations,), lessons=(lessons,),
                  confirmation=(lesson_confirmation,), profile=profiles, profile_code=0, profile_error="",
                  publisher=(publisher,), choice=(choice,), reader_output=offline, reader_code=0, reader_error="",
                  tab=(tab,), tab_code=0, tab_output='{"key":"saved"}', tab_error="", searches=(booking_history,),
                  web=(web_history,), directory=(DIRECTORY_EVIDENCE,), orders=(ORDER_LINE,), backups=(LESSON_LINE,)):
        vault = Path(self.enterContext(tempfile.TemporaryDirectory(prefix="migo-d5-orders-")))
        lesson = lesson_fixture(self)
        lines = [
            "Availability D5: five confirmations, five exact audit/outbox pairs.",
            *(f"Availability D5: fixture {n}" for n in range(4)), "D5 parity C3B2A: fixture",
            d5.PLACEMENT_RESULT, d5.SERVICE_RESULT, d5.OFFER_RESULT, d5.RELOAD_RESULT,
            d5.PUBLICATION_RESULT, d5.SLOT_RESULT, d5.STARTS_RESULT, d5.PRICES_RESULT, *free_starts, *durations,
            *lessons, *confirmation, *backups, *selection,
            *tariff, *shared, *revisions, *future, *batch, *history, *priced, *stored, *evidence, d5.DECISIONS,
            *transfer, *comparison, *replica, *publisher, *choice, *tab, *searches, *web, *directory, *orders, *preview,
            "ignored fixture detail",
        ]
        result = SimpleNamespace(returncode=0, stdout="\n".join(lines), stderr="")
        db = SimpleNamespace(env={}, socket="source", owner_password="fixture")
        logins = []

        def launch(args, **options):
            if args[2] == "--confirm-effective-availability":
                logins.extend(options["input"].splitlines()[:-1])
                self.assertEqual(options["env"], {"MIGO_D5_ORDER_VAULT": vault.name,
                                                  "MIGO_D5_LESSON_VAULT": lesson.folder.name})
                (vault / "orders.json").write_bytes(ORDER_BYTES)
                return result
            if args[2] == "--profile-d5-history":
                self.assertEqual(args, ["dotnet", d5.SCHEDULE_READ_PROBE, "--profile-d5-history", db.socket])
                self.assertEqual(options["env"], {})
                self.assertEqual(len(logins), 2)
                self.assertEqual(options["input"].splitlines(), logins)
                self.assertNotIn(db.owner_password, options["input"])
                self.assertEqual(bootstrap.call_count, 1)
                return SimpleNamespace(returncode=profile_code, stdout=profile, stderr=profile_error)
            if args[0] == "node":
                effective.assert_called_once_with(db, {}, {})
                self.assertEqual(args[-1], d5.TAB_PROBE)
                self.assertIn("--experimental-webstorage", args)
                self.assertLessEqual(set(options["env"]), {"PATH", "SystemRoot"})
                self.assertEqual(options["input"], '{"key":"saved"}\n{"booking":"match"}' +
                                 f"\n{self.left}\n{self.right}\n{self.left}")
                return SimpleNamespace(returncode=tab_code, stdout=tab_output, stderr=tab_error)
            self.assertEqual(args, ["dotnet", d5.SCHEDULE_READ_PROBE, "--read-tariff-history"])
            effective.assert_called_once_with(db, {}, {})
            self.assertEqual(options["input"], "YWJj")
            return SimpleNamespace(returncode=reader_code, stdout=reader_output, stderr=reader_error)

        with patch.object(d5.subprocess, "run", side_effect=launch), \
                patch.object(d5, "restored_read_enabled", return_value=True), \
                patch.object(d5, "follow_tariffs") as follow, \
                patch.object(d5, "bootstrap", return_value="t") as bootstrap, \
                patch.object(d5, "effective", return_value=True) as effective, patch("builtins.print") as log:
            try:
                expected = 'D5/tab/v1\n41000000-0000-0000-0000-000000000001\n{"booking":"match"}'
                self.assertEqual(d5.run(db, "dotnet", {}, {}, vault, lesson.folder),
                                 (SOURCE_EVIDENCE, "D5 tab evidence: " + sha256(expected.encode()).hexdigest().upper(),
                                  DIRECTORY_EVIDENCE, d5.OrderBackup(vault, ORDER_HASH), lesson))
                follow.assert_awaited_once_with("dotnet", "YWJj")
            finally:
                effective.assert_called_once_with(db, {}, {})
                self.assertEqual(bootstrap.call_count, 3)
                self.assertIn("NOLOGIN", bootstrap.call_args_list[1].args[2])
        log.assert_called_once()
        self.assertEqual(log.call_args.args[0].count("D5 history profile "), 2)
        for value in logins:
            self.assertNotIn(value, log.call_args.args[0])
        self.assertNotIn(SOURCE_EVIDENCE, log.call_args.args[0])
        self.assertNotIn("D5 tab evidence:", log.call_args.args[0])
        self.assertNotIn("D5 directory evidence:", log.call_args.args[0])
        self.assertNotIn(ORDER_HASH, log.call_args.args[0])
        self.assertNotIn(vault.name, log.call_args.args[0])
        self.assertNotIn(lesson.folder.name, log.call_args.args[0])
        self.assertNotIn(lesson.marker, log.call_args.args[0])
        self.assertNotIn(self.transfer, log.call_args.args[0])
        self.assertNotIn("D5 tab transfer", log.call_args.args[0])
        self.assertNotIn(self.left, log.call_args.args[0])
        self.assertNotIn(self.right, log.call_args.args[0])
        self.assertNotIn('{"key":"saved"}', log.call_args.args[0])
        self.assertNotIn('{"booking":"match"}', log.call_args.args[0])
        self.assertNotIn("YWJj", log.call_args.args[0])
        return log.call_args.args[0].splitlines()

    def test_compare_profiles_under_the_same_logins_and_reject_untrusted_output(self):
        logged = self.check_run(self.selection)
        self.assertIn("first_us=1220 estimated=4 actual=1 shared=200 temp=0", logged[-2])
        self.assertTrue(logged[-1].endswith("10/20/21/32 12/24/25/36 10/16/18/39"))
        for data in ("", self.profiles * 2, self.profiles.splitlines()[1], self.profiles + "sensitive",
                     self.profiles.replace("11/100", "110/100"), self.profiles.replace("1220 4", "1220 66"),
                     self.profiles.replace("18/39", "18/0"), self.profiles.replace("101 ", "100000000 ")):
            with self.subTest(data=data), self.assertRaises(RuntimeError) as error:
                self.check_run(self.selection, profile=data)
            self.assertNotIn("sensitive", str(error.exception))
        for failure in ({"profile_error": "sensitive"}, {"profile_code": 17},
                        {"profile": self.profiles.replace("300 ", "299 ")},
                        {"profile": self.profiles.replace("200 1024", "201 1024")},
                        {"profile": self.profiles.replace("32 2 0", "32 2 526850")},
                        {"profile_code": 18, "profile": "sensitive"}):
            with self.assertRaises(RuntimeError) as error:
                self.check_run(self.selection, **failure)
            self.assertNotIn("sensitive", str(error.exception))
        with self.assertRaisesRegex(RuntimeError, "D5 history join rejected more than 4096"):
            self.check_run(self.selection, profile_code=19)
        with self.assertRaisesRegex(RuntimeError, "Deadline exceeded.*stage=15.*pairs=90"):
            self.check_run(self.selection, profile_code=18,
                           profile="15 440 35000 90 18 1220 200 1024 0 34 101 32 2 0\n")

    def test_require_six_complete_batches_with_real_overlap_and_bounded_phase_timings(self):
        logged = self.check_run(self.selection)
        lines = [line for line in logged if line.startswith("D5 parallel history ")]
        self.assertEqual(len(lines), 6)
        self.assertEqual(lines[0], "D5 parallel history round=1 A=100 B=0 p50/p95/p99_us "
                         "total=110/120/130 connection=0/1/2 tenant=4/5/7 candidates=8/9/12 "
                         "route=11/13/15 permission=21/23/26 recorder=35/42/47")
        self.assertEqual(sum("B=510 " in line for line in lines), 3)
        for bad in ("", self.parallel + self.parallel, self.parallel.replace("1 1 100", "1 0 100"),
                    self.parallel.replace("510 ", "0 "), self.parallel.replace("100 0 ", "100 1 "),
                    self.parallel.replace("3 1 100", "1 1 100"), self.parallel.replace("100 ", "99 "),
                    self.parallel.replace("0/1/2", "0/2/1"), self.parallel.replace("4/5/7", "4/5/131"),
                    self.parallel.replace("110/120/130", "110/120/35000001"),
                    self.parallel.replace(" 35/42/47", ""), self.parallel.replace("21/23/26", "21/23/131"),
                    self.parallel.replace("11/13/15", "11/17/15"), self.parallel.replace("35/42/47", "35/42/200"),
                    self.parallel.replace("8/9/12", "8/9/12 sensitive")):
            with self.subTest(bad=bad), self.assertRaises(RuntimeError) as error:
                self.check_run(self.selection, profile=self.profiles.replace(self.parallel, bad))
            self.assertNotIn("sensitive", str(error.exception))
        with self.assertRaisesRegex(RuntimeError, "Deadline exceeded.*stage=20.*pairs=300"):
            self.check_run(self.selection, profile_code=18,
                           profile="20 440 35000 300 18 1220 200 1024 0 34 101 32 2 0\n")

    def test_require_exactly_three_permission_pairs_and_all_executions(self):
        for counts in ("299 1", "300 0", "0 300"):
            proof = self.permissions.replace("299 1", counts)
            lines = self.check_run(self.selection, profile=self.profiles.replace(self.permissions, proof))
            self.assertTrue(lines[-3].startswith("D5 permission pairs generic="))
            self.assertIn("A=1200/600 revoked=denied", lines[-3])
        for bad in ("", self.permissions * 2, self.permissions.replace("299 1", "298 1"),
                    self.permissions.replace("299 1", "300 1"), self.permissions.replace("150/189", "200/189"),
                    self.permissions.replace("150/189", "0/189"), self.permissions.replace("222/227", "222/35000001"),
                    self.permissions.replace("222/227", "222/227 secret")):
            with self.subTest(bad=bad), self.assertRaises(RuntimeError) as error:
                self.check_run(self.selection, profile=self.profiles.replace(self.permissions, bad))
            self.assertNotIn("secret", str(error.exception))

    def test_require_separate_recorder_measurement_and_reject_swapped_or_incomplete_rows(self):
        lines = self.check_run(self.selection)
        self.assertIn("D5 recorder pairs generic=295 custom=5 A=600/600 other=denied absent=denied", lines[-4])
        self.assertIn("authorized=unavailable foreign=hidden retry=matched", lines[-4])
        for bad in ("", self.recorder * 2, self.permissions, self.recorder.replace("295 5", "294 5"),
                    self.recorder.replace("110/125", "131/125"), self.recorder.replace("162", "35000001"),
                    self.recorder.replace("162", "162 sensitive")):
            with self.subTest(bad=bad), self.assertRaises(RuntimeError) as error:
                self.check_run(self.selection, profile=self.profiles.replace(self.recorder, bad))
            self.assertNotIn("sensitive", str(error.exception))
        with self.assertRaises(RuntimeError):
            self.check_run(self.selection, profile=self.profiles.replace(self.permissions + self.recorder,
                                                                        self.recorder + self.permissions))
        with self.assertRaisesRegex(RuntimeError, "Deadline exceeded.*stage=22.*pairs=300"):
            self.check_run(self.selection, profile_code=18,
                           profile="22 440 35000 300 18 1220 200 1024 0 34 101 32 2 0\n")

    def test_require_observed_tenant_wait_before_accepting_the_rollback(self):
        self.assertIn("tenant_wait_ms=2508 B=unavailable A=recovered", " ".join(self.check_run(self.selection)))
        for bad in ("", "wait 2508\n" * 2, "wait 1999\n", "wait 20401\n", "wait 2508 private\n"):
            with self.subTest(bad=bad), self.assertRaises(RuntimeError) as error:
                self.check_run(self.selection, profile=self.profiles.replace("wait 2508\n", bad))
            self.assertNotIn("private", str(error.exception))
        with self.assertRaisesRegex(RuntimeError, "Deadline exceeded.*stage=23.*pairs=300"):
            self.check_run(self.selection, profile_code=18,
                           profile="23 440 35000 300 18 1220 200 1024 0 34 101 32 2 0\n")

    def test_paced_deadlines_require_both_callers_and_account_for_late_starts(self):
        lines = [line for line in self.check_run(self.selection) if line.startswith("D5 paced history")]
        self.assertEqual(len(lines), 6)
        self.assertIn("A=100 B=0 overlap=0", lines[0])
        self.assertIn("A=100 B=200 overlap=93", lines[1])
        self.assertIn("B_late=3 B_service=2300/2700/3300 B_lag=120/890/5050 B_total=2540/3640/7720", lines[1])
        for old, new in (("paced 2 1", "paced 1 1"), ("100 200", "100 199"), ("100 200", "100 0"),
                         ("200 93", "200 0"), ("200 93", "200 101"), ("0 0/0/0", "0 0/0/5"),
                         ("93 0 ", "93 101 "), ("2100/2500", "2100/2099"), ("2560/3160", "2560/2600"),
                         ("120/890/5050", "120/890/4999"), ("3 2300", "2 2300"),
                         ("7720", "35000001"), ("7720", "7720 private"), ("20400", "14827"),
                         (self.paced, ""), (self.paced, self.paced * 2), ("candidate ", "recorder "),
                         ("candidate 295", "candidate 296"), (self.candidate, "")):
            with self.subTest(old=old), self.assertRaises(RuntimeError) as error:
                self.assertIn(old, self.profiles)
                self.check_run(self.selection, profile=self.profiles.replace(old, new))
            self.assertNotIn("private", str(error.exception))
        for stage in (24, 25):
            with self.assertRaisesRegex(RuntimeError, f"Deadline exceeded.*stage={stage}.*pairs=300"):
                self.check_run(self.selection, profile_code=18,
                               profile=f"{stage} 440 35000 300 18 1220 200 1024 0 34 101 32 2 0\n")

    def test_same_load_controls_must_be_adjacent_and_alternate_priority(self):
        rows = self.paced.splitlines(keepends=True)
        changed = self.profiles.replace("plain 1 1 100 200 93", "plain 1 1 100 200 56")
        series = [line for line in self.check_run(self.selection, profile=changed)
                  if line.startswith(("D5 plain history", "D5 paced history"))]
        self.assertEqual([line.split()[1] for line in series], ["paced", "plain", "plain", "paced"] * 3)
        self.assertIn("A=100 B=200 overlap=56", series[2])
        self.assertIn("A=100 B=200 overlap=93", series[3])
        for bad in (rows[0] + rows[0], rows[1] + rows[0], rows[0] + rows[2], rows[0],
                    rows[0] + rows[1].replace("0/0/0", "0/0/1"),
                    rows[0] + rows[1].replace("plain", "private")):
            with self.subTest(bad=bad), self.assertRaises(RuntimeError) as error:
                self.check_run(self.selection, profile=self.profiles.replace(rows[0] + rows[1], bad))
            self.assertNotIn("private", str(error.exception))

    def test_profile_requires_stand_and_never_opens_a_connection_elsewhere(self):
        with patch.object(d5, "restored_read_enabled", return_value=False), \
                patch.object(d5.subprocess, "run") as process, self.assertRaises(RuntimeError):
            d5.profile_history(None, "dotnet", [])
        process.assert_not_called()

    def test_require_one_exact_sealed_lesson_from_source(self):
        for case in ((), (LESSON_LINE,) * 2, (LESSON_LINE[:-1],), (LESSON_LINE.lower(),),
                     (LESSON_LINE.replace(": 01", ": 02"),), ("D5 lesson backup: 01" + "0" * 64,)):
            with self.subTest(case=case), self.assertRaises(RuntimeError):
                self.check_run(self.selection, backups=case)

    def test_require_one_well_formed_directory_from_source(self):
        for case in ((), (DIRECTORY_EVIDENCE,) * 2, (DIRECTORY_EVIDENCE[:-1],),
                     (DIRECTORY_EVIDENCE, "D5 directory evidence: invalid")):
            with self.subTest(case=case), self.assertRaises(RuntimeError):
                self.check_run(self.selection, directory=case)

    def test_require_exactly_one_digest_matching_the_separate_order_copy(self):
        for case in ((), (ORDER_LINE,) * 2, (ORDER_LINE[:-1],), (ORDER_LINE.lower(),),
                     ("D5 order backup: " + "0" * 64,), (ORDER_LINE, "D5 order backup: private")):
            with self.subTest(case=case), self.assertRaises(RuntimeError):
                self.check_run(self.selection, orders=case)

    def test_require_exact_web_result_after_role_cleanup(self):
        self.assertEqual(self.check_run(self.selection).count(self.web_history), 1)
        for case in ((), (self.web_history,) * 2, (self.web_history.replace("1100", "1800"),),
                     (self.web_history.replace("court 2", "court 1"),),
                     (self.web_history.split(", separate order publisher")[0] + ".",),
                     (self.web_history.replace("A4 B1", "A4 B2"),),
                     (self.web_history.replace("cold and resumed desks", "cold desk"),),
                     (self.web_history.split(", B retained")[0] + ".",),
                     (self.web_history.replace("1800", "1100"),),
                     (self.web_history.split(", initial list")[0] + ".",),
                     (self.web_history.replace("503 then retry", "200 then retry"),),
                     (self.web_history.split(", live A reorder")[0] + ".",),
                     (self.web_history, "D5 web history: unexpected")):
            with self.subTest(case=case), self.assertRaises(RuntimeError):
                self.check_run(self.selection, web=case)

    def test_require_one_exact_history_result_without_the_tab(self):
        self.assertEqual(self.check_run(self.selection).count(self.booking_history), 1)
        for case in ((), (self.booking_history,) * 2, (self.booking_history.replace("1100", "1800"),),
                     (self.booking_history.replace("12 scoped plans with both common buffer edges and overflow limits", "four scoped plans"),),
                     ("D5 booking history: without a tab, exact court time and booking ID agree at 1100, two scoped plans, writes blocked, B denied, ID lookup cancelled during wait, time lookup denied after D2 revocation, same clean backend.",),
                     ("D5 booking history: without a tab, exact court time and booking ID agree at 1100, two scoped plans, writes blocked, B and revoked denied.",),
                     (self.booking_history, "D5 booking history: unexpected")):
            with self.subTest(case=case), self.assertRaises(RuntimeError):
                self.check_run(self.selection, searches=case)

    def test_require_one_bounded_pair_after_role_cleanup(self):
        for case in ((), (self.tab, self.tab), (self.tab, "D5 tab transfer altered"),
                     (self.tab.replace(self.right, self.left),), (self.tab[:-1] + "3",),
                     (self.tab.replace(self.left, ""),), (self.tab.rsplit("\t", 1)[0],),
                     (self.tab.split("\t")[0],), (self.tab.replace("saved", "a" * 640),),
                     (self.tab.replace("match", "b" * 720),)):
            with self.subTest(case=case), self.assertRaises(RuntimeError):
                self.check_run(self.selection, tab=case)

    def test_require_exact_tab_roundtrip_before_reporting_success(self):
        for options in (dict(tab_code=1), dict(tab_error="error"), dict(tab_output=""),
                        dict(tab_output='{"key":"other"}'), dict(tab_output='{"key":"saved"}\n')):
            with self.subTest(options=options), self.assertRaises(RuntimeError):
                self.check_run(self.selection, **options)

    def test_require_one_bounded_tariff_transfer_after_role_cleanup(self):
        for case in ((), (self.transfer, self.transfer), ("D5 tariff transfer: ",),
                     (self.transfer + "!",), (self.transfer, "D5 tariff transfer altered"),
                     ("D5 tariff transfer: " + "A" * 32769,)):
            with self.subTest(length=len(case)), self.assertRaises(RuntimeError):
                self.check_run(self.selection, transfer=case)

    def test_require_actual_offline_tariff_result(self):
        for options in (dict(reader_code=1), dict(reader_error="error"), dict(reader_output=""),
                        dict(reader_output=self.offline.replace("1400", "1300")),
                        dict(reader_output=self.offline + "\n" + self.offline)):
            with self.subTest(options=options), self.assertRaises(RuntimeError):
                self.check_run(self.selection, **options)

    def test_require_rollback_even_without_tariff_notice(self):
        for case in ((), (self.publisher, self.publisher), (self.publisher.replace("1100", "1800"),),
                     (self.publisher.replace("without notice", "after notice"),),
                     (self.publisher, "D5 publisher: unexpected")):
            with self.subTest(case=case), self.assertRaises(RuntimeError):
                self.check_run(self.selection, publisher=case)

    def test_require_one_replica_rollback_and_fresh_choice(self):
        for case in ((), (self.replica, self.replica), (self.replica.replace("1100", "1400"),),
                     (self.replica, "D5 replica: unexpected")):
            with self.subTest(case=case), self.assertRaises(RuntimeError):
                self.check_run(self.selection, replica=case)

    def test_require_exact_tariff_comparison_under_no_write_locks(self):
        for case in ((), (self.comparison, self.comparison), (self.comparison.replace("1100", "1400"),),
                     (self.comparison.replace("writes blocked", "writes allowed"),),
                     (self.comparison.replace("B/A/B exact", "A only"),),
                     (self.comparison.replace("swapped quotes denied", "swapped quotes accepted"),),
                     (self.comparison, "D5 tariff comparison: unexpected")):
            with self.subTest(case=case), self.assertRaises(RuntimeError):
                self.check_run(self.selection, comparison=case)

    def test_require_atomic_rate_changes_and_original_receipt(self):
        for case in ((), (self.batch, self.batch), (self.batch.replace("1400", "1300"),),
                     (self.batch.replace("one additional", "two additional"),), (self.batch.replace("1100", "1400"),),
                     (self.batch, "D5 batch rates: unexpected")):
            with self.subTest(case=case), self.assertRaises(RuntimeError):
                self.check_run(self.selection, batch=case)

    def test_require_original_price_after_future_rate_change(self):
        for case in ((), (self.future, self.future), (self.future.replace("1100", "1300"),),
                     (self.future.split(" Staff")[0],), (self.future.replace("one local", "two local"),),
                     (self.future, "D5 future rate: unexpected")):
            with self.subTest(case=case), self.assertRaises(RuntimeError):
                self.check_run(self.selection, future=case)

    def test_require_complete_tariff_history_and_live_recovery(self):
        for case in ((), (self.revisions, self.revisions), ("D5 tariff history: skipped",),
                     (self.revisions, "D5 tariff history: unexpected")):
            with self.subTest(case=case), self.assertRaises(RuntimeError):
                self.check_run(self.selection, revisions=case)

    def test_require_lesson_web_choice_across_two_clubs(self):
        for case in ((), (self.lessons, self.lessons), (self.lessons.replace("45/60", "45/75"),),
                     (self.lessons.replace("second device isolated, ", ""),),
                     (self.lessons.replace("denied", "allowed"),), (self.lessons, "D5 web lessons: unexpected")):
            with self.subTest(case=case), self.assertRaises(RuntimeError):
                self.check_run(self.selection, lessons=case)

    def test_require_single_lesson_dispatch_and_readback(self):
        proof = self.lesson_confirmation
        for case in ((), (proof, proof), (proof.replace("one dispatch", "two dispatches"),),
                     (proof.replace("Next.js ", ""),), (proof.replace("discarded reply, ", ""),),
                     (proof.replace("second device denied", "second device allowed"),),
                     (proof.replace(", fresh login read with original proof only", ""),),
                     (proof.replace(", host restarted, protected journal unchanged and original receipt matched", ""),),
                     (proof.replace("journal unchanged", "journal rewritten"),),
                     (proof.replace(", stale snapshot rejected, writer stopped before and after acceptance", ""),),
                     (proof.replace("stale snapshot rejected", "stale snapshot accepted"),),
                     (proof.replace("before and after acceptance", "after acceptance"),),
                     (proof.replace(", incomplete backup rejected, joint rollback rejected, independent backup restored into fresh directories", ""),),
                     (proof.replace(", incomplete backup rejected", ""),),
                     (proof.replace("joint rollback rejected", "joint rollback accepted"),),
                     (proof.replace("fresh directories", "original directories"),),
                     (proof.replace("1950 - 150", "1800"),), (proof, "D5 lesson confirmation: unexpected")):
            with self.subTest(case=case), self.assertRaises(RuntimeError):
                self.check_run(self.selection, confirmation=case)

    def test_require_duration_search_with_exact_both_club_results(self):
        for case in ((), (self.durations, self.durations), (self.durations.replace("45 only", "45 and 90"),),
                     (self.durations.replace("2400", "1800"),), (self.durations.replace("denied", "allowed"),),
                     (self.durations, "D5 durations: unexpected")):
            with self.subTest(case=case), self.assertRaises(RuntimeError):
                self.check_run(self.selection, durations=case)

    def test_require_one_draft_comparison_of_free_starts_across_both_clubs(self):
        for case in ((), (self.free_starts, self.free_starts), (self.free_starts.replace("then 0", "then 1350"),),
                     (self.free_starts.replace("1700", "1800"),), (self.free_starts.replace("denied", "allowed"),),
                     (self.free_starts, "D5 draft starts: unexpected")):
            with self.subTest(case=case), self.assertRaises(RuntimeError):
                self.check_run(self.selection, free_starts=case)

    def test_require_one_authorized_draft_comparison_for_both_real_plans(self):
        for case in ((), (self.preview, self.preview), (self.preview.replace("1300", "1100"),),
                     (self.preview.replace("1500", "1800"),), (self.preview.replace("denied", "accepted"),),
                     (self.preview.split(" Without tab:")[0],), (self.preview.replace("and ID", "only"),),
                     (self.preview.replace("unpriced denied", "unpriced accepted"),),
                     (self.preview.split(" Ordinary receipt")[0],),
                     (self.preview.split(" Published history")[0],),
                     (self.preview.replace("1950 less 150", "1800 less 0"),),
                     (self.preview.replace("1400/paused", "1400/active"),),
                     (self.preview.split(" Stale group:")[0],),
                     (self.preview.replace("450 to 650 blocked", "450 to 650 saved"),),
                     (self.preview.replace("reviewed at 2", "reviewed at 1"),),
                     (self.preview.split(" Resolution:")[0],),
                     (self.preview.replace("1250 or 1400", "1250 or 1300"),),
                     (self.preview.replace("old choices denied", "old choices accepted"),),
                     (self.preview.split(" History preview:")[0],),
                     (self.preview.replace("650 to 450", "650 to 0"),),
                     (self.preview.replace("1400 to 1200", "1400 to 1100"),),
                     (self.preview.replace("booked 1100 unchanged", "booked 1200 changed"),),
                     (self.preview.replace("paused publication denied", "paused publication accepted"),),
                     (self.preview.replace("unchanged across refusal", "changed after refusal"),),
                     (self.preview, "D5 staff draft: unexpected")):
            with self.subTest(case=case), self.assertRaises(RuntimeError):
                self.check_run(self.selection, preview=case)

    def test_require_exactly_one_complete_receipt_comparison(self):
        for case in ((), (SOURCE_EVIDENCE[:-1],), (SOURCE_EVIDENCE + "0",),
                     (SOURCE_EVIDENCE.replace("v2/", ""),), (SOURCE_EVIDENCE.replace("v2/", "v3/"),),
                     (SOURCE_EVIDENCE, SOURCE_EVIDENCE), (SOURCE_EVIDENCE, "D5 receipt evidence: bad")):
            with self.subTest(case=case), self.assertRaises(RuntimeError):
                self.check_run(self.selection, evidence=case)

    def test_exact_selection_is_visible_but_unrelated_output_is_not(self):
        logged = self.check_run(self.selection)
        self.assertEqual(logged.count(self.selection), 1)
        self.assertEqual(logged.count(self.tariff), 1)
        self.assertEqual(logged.count(self.shared), 1)
        self.assertEqual(logged.count(self.revisions), 1)
        self.assertEqual(logged.count(self.future), 1)
        self.assertEqual(logged.count(self.batch), 1)
        self.assertEqual(logged.count(self.preview), 1)
        self.assertEqual(logged.count(self.free_starts), 1)
        self.assertEqual(logged.count(self.durations), 1)
        self.assertEqual(logged.count(self.lessons), 1)
        self.assertEqual(logged.count(self.lesson_confirmation), 1)
        self.assertEqual(logged.count(self.offline), 1)
        self.assertEqual(logged.count(self.comparison), 1)
        self.assertEqual(logged.count(self.replica), 1)
        self.assertEqual(logged.count(self.publisher), 1)
        self.assertEqual(logged.count(self.live), 1)
        self.assertEqual(logged.count(self.history), 1)
        self.assertEqual(logged.count(self.priced), 1)
        self.assertEqual(logged.count(self.stored), 1)
        self.assertEqual(logged.count(self.choice), 1)
        self.assertEqual(logged.count(self.tab_result), 1)
        self.assertNotIn("ignored fixture detail", logged)

    def test_choice_recovery_without_configuration_is_mandatory(self):
        for case in ((), (self.choice, self.choice), (self.choice.replace("without", "with"),),
                     (self.choice, "D5 choice recovery: unexpected")):
            with self.subTest(case=case), self.assertRaises(RuntimeError):
                self.check_run(self.selection, choice=case)

    def test_staged_history_cannot_substitute_for_storage(self):
        for case in ((), (self.stored + " changed",), (self.stored, self.stored),
                     ("D5 stored price: full original document matched, wrong edition, club and revoked session denied.",),
                     ("D5 stored price: lost response recovered with exact receipt and document, wrong offer, edition, club and revoked session denied.",),
                     (self.stored, "D5 stored price: unexpected")):
            with self.subTest(case=case), self.assertRaises(RuntimeError):
                self.check_run(self.selection, stored=case)

    def test_priced_confirmation_requires_one_exact_result(self):
        for case in ((), (self.priced + " changed",), (self.priced, self.priced),
                     (self.priced, "D5 priced confirmation: unexpected")):
            with self.subTest(case=case), self.assertRaises(RuntimeError):
                self.check_run(self.selection, priced=case)

    def test_price_history_requires_one_exact_result(self):
        for case in ((), (self.history + " changed",), (self.history, self.history),
                     (self.history, "D5 price history: unexpected")):
            with self.subTest(case=case), self.assertRaises(RuntimeError):
                self.check_run(self.selection, history=case)

    def test_tariff_wait_proof_is_mandatory_and_unique(self):
        for case in ((), (self.tariff + " changed",), (self.tariff, self.tariff),
                     ("D5 tariff: pending selection rejected after a real tenant wait, new rates with equal total in A, B unchanged.",),
                     (self.tariff, "D5 tariff: unexpected")):
            with self.subTest(case=case), self.assertRaises(RuntimeError):
                self.check_run(self.selection, tariff=case)

    def test_shared_rate_rollback_must_be_proven_separately_from_waiting(self):
        for case in ((), (self.shared + " changed",), (self.shared, self.shared),
                     (self.shared, "D5 shared tariff: unexpected")):
            with self.subTest(case=case), self.assertRaises(RuntimeError):
                self.check_run(self.selection, shared=case)

    def test_rejects_missing_changed_or_repeated_selection(self):
        for case in ((), (self.selection + " changed",), (self.selection, self.selection),
                     (self.selection, "D5 selection: unexpected")):
            with self.subTest(case=case), self.assertRaises(RuntimeError):
                self.check_run(*case)


class TypedPlacementTest(TestCase):
    def setUp(self):
        self.base = json.loads(d5.MANIFEST.read_text(encoding="utf-8"))
        self.env = self.enterContext(patch.dict(d5.os.environ, {
            "GITHUB_ACTIONS": "true", "GITHUB_REPOSITORY": "Xsenus/MiGO",
            "GITHUB_WORKFLOW": "Stand", "GITHUB_EVENT_NAME": "pull_request",
        }))

    def test_exact_overlay_preserves_enrolled_fixture(self):
        expected = deepcopy(self.base)
        signature = "migo_d5_bridge.matches_placement(uuid,uuid,uuid,uuid,uuid)"
        for role in ("readerGuard", "writerOverlay"):
            expected[role]["execute"].append(signature)
        expected["readerGuard"]["select"]["migo_catalog.resource_venue"] += " kind"
        self.assertEqual(d5.typed_contract(self.base), expected)
        self.assertEqual(self.base, json.loads(d5.MANIFEST.read_text(encoding="utf-8")))
        self.assertNotIn("migo_catalog.resource_venue", expected["writerOverlay"]["select"])

    def test_no_extra_grants_outside_ephemeral_stand(self):
        for key in ("GITHUB_ACTIONS", "GITHUB_REPOSITORY", "GITHUB_WORKFLOW", "GITHUB_EVENT_NAME"):
            with self.subTest(key=key), patch.dict(d5.os.environ, {key: "another"}), patch.object(d5, "bootstrap") as sql:
                with self.assertRaises(RuntimeError):
                    d5.install_placement(object())
                sql.assert_not_called()

    def test_price_overlay_only_on_the_approved_stand(self):
        contract = d5.typed_contract(self.base)
        expected = deepcopy(contract)
        fields = "tenant_id venue_id principal_id booking_id snapshot_id checksum payload"
        for privilege in ("select", "insert"):
            expected["writerOverlay"].setdefault(privilege, {})["migo_d5_availability.service_price"] = fields
        with patch.object(d5, "bootstrap") as sql:
            for key in ("GITHUB_ACTIONS", "GITHUB_WORKFLOW", "GITHUB_REPOSITORY", "GITHUB_EVENT_NAME"):
                with patch.dict(d5.os.environ, {key: ""}), self.assertRaises(RuntimeError):
                    d5.install_prices(object(), contract)
            sql.assert_not_called()
            self.assertEqual(d5.install_prices(object(), contract), expected)
            sql.assert_called_once()
            ddl = " ".join(sql.call_args.args[2].lower().split())
            for forbidden in ("create role", "alter role", "grant connect", "grant update", "grant delete"):
                self.assertNotIn(forbidden, ddl)
        self.assertEqual(contract, d5.typed_contract(self.base))

    def test_only_the_two_existing_roles_participate(self):
        with patch.object(d5, "bootstrap") as sql:
            d5.install_placement(object())
        sql.assert_called_once()
        ddl = " ".join(sql.call_args.args[2].lower().split())
        self.assertIn("grant select (kind) on migo_catalog.resource_venue to migo_d5_reader_guard", ddl)
        self.assertIn("grant execute on function migo_d5_bridge.matches_placement", ddl)
        self.assertIn("owner to migo_d5_reader_guard", ddl)
        self.assertNotIn("grant select (kind) on migo_catalog.resource_venue to migo_d4_writer", ddl)
        for forbidden in ("create role", "alter role", "grant connect", "grant insert", "grant update"):
            self.assertNotIn(forbidden, ddl)


class RestoredAvailabilityReadTest(TestCase):
    def setUp(self):
        self.vault = Path(self.enterContext(tempfile.TemporaryDirectory(prefix="migo-d5-orders-")))
        (self.vault / "orders.json").write_bytes(ORDER_BYTES)
        self.lesson = lesson_fixture(self)
        self.expected = (SOURCE_EVIDENCE, TAB_EVIDENCE, DIRECTORY_EVIDENCE, d5.OrderBackup(self.vault, ORDER_HASH),
                         self.lesson)
        self.env = self.enterContext(patch.dict(d5.os.environ, {
            "GITHUB_ACTIONS": "true", "GITHUB_REPOSITORY": "Xsenus/MiGO",
            "GITHUB_WORKFLOW": "Stand", "GITHUB_EVENT_NAME": "pull_request",
        }))
        self.db = SimpleNamespace(socket="fixture-socket", env={})
        self.run = self.enterContext(patch.object(d5, "run_joint",
            return_value=SimpleNamespace(returncode=0, stdout="D5 advisory: 34 exact decisions on one clean backend.\n"
                                         f"{SOURCE_EVIDENCE}\n{TAB_EVIDENCE}\n{DIRECTORY_EVIDENCE}\n"
                                         "D5 restored price: original 1100, two exact rate windows, stable receipt and quote, wrong offset and mismatches denied, both clubs denied mismatched D2 route, account and session by price, selection, ID and time, read only.\n"
                                         "D5 restored choice: matched the original receipt without service configuration or supplied buffers, read only.\n"
                                         "D5 restored history: original booking found by court time before reading the known key, exact ID and price matched before and after the same court reorder, B at 1800 with one exact UTC window, distinct B v2 receipt without price, B/A/B exact, swapped quotes denied, 12 scoped plans with both common buffer edges and overflow limits, read only.\n"
                                         "D5 restored orders: separate archive reopened A4 B1 after publisher exit, both receipts by time and ID, previous key and revoked session denied.\n"
                                         f"{DIRECTORY_TIMES}\nD5 restored lessons: independent results checked first, protected journal and fresh D2 access, later journal refused after one match, same path retried, receipt matched by court time and ID at 1800, read only.\n",
                                         stderr="")))
        self.sql = self.enterContext(patch.object(d5, "bootstrap", return_value="t"))
        self.logged = self.enterContext(patch("builtins.print"))

    def test_closed_outside_approved_stand(self):
        for key in ("GITHUB_ACTIONS", "GITHUB_REPOSITORY", "GITHUB_WORKFLOW", "GITHUB_EVENT_NAME"):
            with self.subTest(key=key), patch.dict(d5.os.environ, {key: "another"}):
                self.assertFalse(d5.restored_read_enabled())
                with self.assertRaises(RuntimeError):
                    d5.read_restored(self.db, "dotnet", self.expected)
        self.run.assert_not_called()
        self.sql.assert_not_called()

    def test_only_two_read_only_sessions_no_table_grants_or_owner(self):
        self.assertEqual(d5.read_restored(self.db, "dotnet", self.expected),
                         ((10, 20, 30), (11, 21, 31), (12, 22, 32)))
        self.run.assert_called_once()
        invocation = self.run.call_args
        self.assertEqual(invocation.args[0], ["dotnet", d5.SCHEDULE_READ_PROBE,
                                               "--read-restored-availability", "fixture-socket"])
        self.assertNotIn(self.lesson.folder.name, str(invocation))
        self.assertNotIn(self.lesson.marker, str(invocation))
        release = invocation.kwargs["release"]
        first = self.run.return_value.stdout.splitlines()[:-1]
        self.assertEqual(release(first), f"{self.lesson.folder.name} {self.lesson.marker}")
        for i in range(len(first)):
            with self.subTest(line=i), self.assertRaises(RuntimeError):
                release([*first[:i], "different", *first[i + 1:]])
        self.assertNotIn(SOURCE_EVIDENCE, str(invocation))
        self.assertNotIn(TAB_EVIDENCE, str(invocation))
        self.assertNotIn(DIRECTORY_EVIDENCE, str(invocation))
        self.assertEqual(invocation.kwargs["env"],
                         {"MIGO_D5_ORDER_VAULT": self.vault.name, "MIGO_D5_ORDER_DIGEST": ORDER_HASH})
        values = invocation.kwargs["credentials"].splitlines()
        self.assertEqual(len(set(values)), 2)
        self.assertEqual(len(values), 2)
        opened = self.sql.call_args_list[1].args[2]
        self.assertEqual(opened.count("GRANT "), 2)
        self.assertEqual(opened.count("SET default_transaction_read_only"), 2)
        for actor, secret in zip(("migo_probe_resolver", "migo_d4_writer"), values, strict=True):
            self.assertIn(f"ALTER ROLE {actor} LOGIN PASSWORD '{secret}'", opened)
            self.assertIn(f"GRANT CONNECT ON DATABASE migo_stand TO {actor}", opened)
            self.assertNotIn(secret, str(invocation.args[0]))
        self.assert_closed()
        self.logged.assert_not_called()

    def assert_closed(self):
        closed = self.sql.call_args_list[-2].args[2]
        for actor in ("migo_probe_resolver", "migo_d4_writer"):
            self.assertIn(f"ALTER ROLE {actor} NOLOGIN PASSWORD NULL", closed)
            self.assertIn(f"REVOKE CONNECT ON DATABASE migo_stand FROM {actor}", closed)
            self.assertIn(f"ALTER ROLE {actor} IN DATABASE migo_stand RESET default_transaction_read_only", closed)
        for field in ("pg_stat_activity", "pg_db_role_setting", "rolpassword", "rolcanlogin"):
            self.assertIn(field, self.sql.call_args_list[-1].args[2])

    def test_caller_opens_only_the_verified_copy_in_stand(self):
        source, copy = object(), object()
        with patch.object(d4, "restore_closed") as restore, patch.object(d5, "read_restored") as read:
            with patch.dict(d5.os.environ, {"GITHUB_ACTIONS": ""}):
                d5.restore_availability(source, {}, {}, dotnet="dotnet", evidence=self.expected)
                self.assertNotIn("read_copy", restore.call_args.kwargs)
            read.assert_not_called()
            read.return_value = ((10, 20, 30), (11, 21, 31), (12, 22, 32))
            restore.side_effect = lambda *args, read_copy: read_copy(copy)
            d5.restore_availability(source, {}, {}, dotnet="dotnet", evidence=self.expected)
            read.assert_called_once_with(copy, "dotnet", self.expected)
            self.logged.assert_any_call(DIRECTORY_TIMES, flush=True)

    def test_require_exact_aggregate_timings_and_cleanup_on_invalid_read(self):
        for changed in ("", "private", DIRECTORY_TIMES + "\n" + DIRECTORY_TIMES,
                        DIRECTORY_TIMES.replace("10/20/30", "10/40/30"),
                        DIRECTORY_TIMES.replace("11/21/31", "11/21/15000001"),
                        DIRECTORY_TIMES.replace("12/22/32", "12/22"),
                        DIRECTORY_TIMES.replace("n=100", "n=1")):
            output = self.run.return_value.stdout.replace(DIRECTORY_TIMES + "\n", changed + "\n" if changed else "")
            with self.subTest(changed=changed), patch.object(self.run.return_value, "stdout", output):
                with self.assertRaises(RuntimeError) as error:
                    d5.read_restored(self.db, "dotnet", self.expected)
                self.assertNotIn("private", str(error.exception))
                self.assert_closed()
        self.logged.assert_not_called()

    def test_no_timings_report_if_post_read_restore_checks_fail(self):
        def changed(*args, read_copy):
            read_copy(self.db)
            raise RuntimeError("copy changed")
        with patch.object(d4, "restore_closed", side_effect=changed), self.assertRaisesRegex(RuntimeError, "copy changed"):
            d5.restore_availability(object(), {}, {}, dotnet="dotnet", evidence=self.expected)
        self.assert_closed()
        self.logged.assert_not_called()

    def test_missing_source_evidence_keeps_logins_closed(self):
        orders = self.expected[3]
        for broken in (None, "", SOURCE_EVIDENCE, (SOURCE_EVIDENCE,), (SOURCE_EVIDENCE, None),
                       (SOURCE_EVIDENCE[:-1], TAB_EVIDENCE, DIRECTORY_EVIDENCE, orders, self.lesson),
                       (SOURCE_EVIDENCE + "\n", TAB_EVIDENCE, DIRECTORY_EVIDENCE, orders, self.lesson),
                       self.expected[::-1], (SOURCE_EVIDENCE, TAB_EVIDENCE[:-1], DIRECTORY_EVIDENCE, orders, self.lesson),
                       self.expected[:2], (*self.expected[:2], DIRECTORY_EVIDENCE[:-1], orders, self.lesson),
                       self.expected[:3], (*self.expected[:3], None, self.lesson), self.expected + (TAB_EVIDENCE,),
                       self.expected[:4], (*self.expected[:4], None)):
            with self.subTest(broken=broken), self.assertRaises(RuntimeError):
                d5.read_restored(self.db, "dotnet", broken)
        self.sql.assert_not_called()
        self.run.assert_not_called()

    def test_restored_receipt_must_match_source_even_when_both_messages_are_valid(self):
        for changed in ("", SOURCE_EVIDENCE + "\n" + SOURCE_EVIDENCE, SOURCE_EVIDENCE[:-1] + "6",
                        SOURCE_EVIDENCE.replace("v2/", "")):
            output = self.run.return_value.stdout.replace(SOURCE_EVIDENCE, changed)
            with self.subTest(changed=changed), patch.object(self.run.return_value, "stdout", output):
                with self.assertRaises(RuntimeError) as error:
                    d5.read_restored(self.db, "dotnet", self.expected)
                self.assertNotIn("receipt evidence:", str(error.exception))
                self.assert_closed()
        self.logged.assert_not_called()

    def test_receipt_alone_cannot_confirm_a_missing_changed_or_repeated_tab_reply(self):
        for changed in ("", TAB_EVIDENCE[:-1] + "3", TAB_EVIDENCE + "\n" + TAB_EVIDENCE):
            output = self.run.return_value.stdout.replace(TAB_EVIDENCE + "\n", changed + "\n" if changed else "")
            with self.subTest(changed=changed), patch.object(self.run.return_value, "stdout", output):
                with self.assertRaises(RuntimeError) as error:
                    d5.read_restored(self.db, "dotnet", self.expected)
                self.assertNotIn("tab evidence:", str(error.exception))
                self.assert_closed()
        self.logged.assert_not_called()

    def test_restored_directory_must_match_source_without_supplying_the_answer(self):
        for changed in ("", DIRECTORY_EVIDENCE[:-1] + "4", DIRECTORY_EVIDENCE + "\n" + DIRECTORY_EVIDENCE):
            output = self.run.return_value.stdout.replace(DIRECTORY_EVIDENCE + "\n", changed + "\n" if changed else "")
            with self.subTest(changed=changed), patch.object(self.run.return_value, "stdout", output):
                with self.assertRaises(RuntimeError) as error:
                    d5.read_restored(self.db, "dotnet", self.expected)
                self.assertNotIn("directory evidence:", str(error.exception))
                self.assert_closed()
        self.logged.assert_not_called()

    def test_read_requires_clean_start_and_cleanup(self):
        self.sql.return_value = "f"
        with self.assertRaises(RuntimeError):
            d5.read_restored(self.db, "dotnet", self.expected)
        self.run.assert_not_called()
        self.sql.side_effect = ["t", "", "", "f"]
        with self.assertRaises(RuntimeError):
            d5.read_restored(self.db, "dotnet", self.expected)
        self.assert_closed()

    def test_restored_price_must_confirm_d2_bindings_before_lesson_release(self):
        bound = "both clubs denied mismatched D2 route, account and session by price, selection, ID and time"
        complete = self.run.return_value.stdout
        d5.read_restored(self.db, "dotnet", self.expected)
        release = self.run.call_args.kwargs["release"]
        missing = complete.replace(bound + ", ", "")
        with self.assertRaises(RuntimeError):
            release(missing.splitlines()[:-1])
        for replaced in ("", "one club denied", bound.replace("account and ", ""),
                         bound.replace("ID and time", "ID"), bound.replace("denied", "accepted")):
            output = complete.replace(bound + ", ", replaced + ", " if replaced else "")
            with self.subTest(case=replaced), patch.object(self.run.return_value, "stdout", output):
                with self.assertRaises(RuntimeError):
                    release(output.splitlines()[:-1])
                with self.assertRaises(RuntimeError):
                    d5.read_restored(self.db, "dotnet", self.expected)
                self.assert_closed()
        self.logged.assert_not_called()

    def test_restored_selection_cannot_skip_the_read_without_configuration(self):
        prefix = f"{d5.DECISIONS}\n{SOURCE_EVIDENCE}\n{TAB_EVIDENCE}\n{DIRECTORY_EVIDENCE}\n{d5.RESTORED_PRICE}\n"
        for suffix in ("", d5.RESTORED_CHOICE.replace("without", "with"), (d5.RESTORED_CHOICE + "\n") * 2):
            output = prefix + suffix + "\n" + d5.RESTORED_HISTORY + "\n" + d5.RESTORED_ORDERS + "\n" + DIRECTORY_TIMES + "\n" + d5.RESTORED_LESSON + "\n"
            with self.subTest(suffix=suffix), patch.object(self.run.return_value, "stdout", output):
                with self.assertRaises(RuntimeError):
                    d5.read_restored(self.db, "dotnet", self.expected)
                self.assert_closed()
        self.logged.assert_not_called()

    def test_invalid_archive_before_or_during_recovery_never_passes(self):
        file = self.vault / "orders.json"
        file.unlink()
        with self.assertRaises(RuntimeError):
            d5.read_restored(self.db, "dotnet", self.expected)
        file.write_bytes(ORDER_BYTES + b" ")
        with self.assertRaises(RuntimeError):
            d5.read_restored(self.db, "dotnet", self.expected)
        self.sql.assert_not_called()
        self.run.assert_not_called()
        file.write_bytes(ORDER_BYTES)

        def altered(*args, **kwargs):
            file.write_bytes(b"changed")
            return self.run.return_value
        self.run.side_effect = altered
        with self.assertRaises(RuntimeError):
            d5.read_restored(self.db, "dotnet", self.expected)
        self.assert_closed()
        self.logged.assert_not_called()

    def test_offline_order_tool_requires_exact_output_without_database_or_session_data(self):
        self.run = self.enterContext(patch.object(d5.subprocess, "run"))
        created = []

        def invoke(args, **kwargs):
            self.assertEqual(args[:3], ["dotnet", d5.SCHEDULE_READ_PROBE, "--history-orders"])
            self.assertLessEqual({key.upper() for key in kwargs["env"]},
                                 {"PATH", "SYSTEMROOT", "TEMP", "TMP", "TMPDIR", "DOTNET_ROOT", "HOME"})
            self.assertEqual(kwargs["stdin"], d5.subprocess.DEVNULL)
            self.assertTrue(kwargs["capture_output"])
            action, target = args[3], args[5]
            created.append(target.parent)
            code, output = 1, "D5 order operation failed."
            if action == "restore" and args[-1] == ORDER_HASH and not target.exists():
                target.mkdir()
                code, output = 0, "D5 orders restored."
            if action == "verify" and args[-1] == ORDER_HASH:
                code, output = 0, "D5 orders match."
            if action == "save" and not args[-1].exists():
                args[-1].write_bytes(ORDER_BYTES)
                code, output = 0, ORDER_HASH
            if action in ("enroll", "current", "watch", "recover"):
                vault, register = args[6:8]
                archive, marker = vault / f"orders-{ORDER_HASH}.json", register / "accepted.sha256"
                if action == "enroll" and not marker.exists():
                    archive.write_bytes(ORDER_BYTES)
                    marker.write_bytes(ORDER_HASH.encode("ascii"))
                    code, output = 0, "D5 order enroll OK."
                elif action == "watch" and archive.exists():
                    self.assertEqual(args[8:], ["1", "2"])
                    code, output = 0, "D5 order sync OK.\nD5 order sync OK."
                elif action == "recover" and archive.exists():
                    target.mkdir()
                    code, output = 0, "D5 order recover OK."
                elif action == "current" and target.is_dir() and archive.exists():
                    code, output = 0, "D5 order current OK."
            return SimpleNamespace(returncode=code, stdout=output + "\n", stderr="")

        self.run.side_effect = invoke
        d5.check_order_tool("dotnet", self.expected[3])
        self.assertEqual(self.run.call_count, 16)
        self.assertFalse(any(path.exists() for path in created))
        self.assertNotIn(ORDER_HASH, str(self.logged.call_args))
        self.logged.reset_mock()
        self.run.side_effect = None
        self.run.return_value = SimpleNamespace(returncode=1, stdout="D5 order operation failed.\n", stderr="detail")
        with self.assertRaises(RuntimeError):
            d5.check_order_tool("dotnet", self.expected[3])
        self.run.side_effect = d5.subprocess.TimeoutExpired(["restore", ORDER_HASH, self.vault.name], 10)
        with self.assertRaisesRegex(RuntimeError, "TimeoutExpired") as error:
            d5.check_order_tool("dotnet", self.expected[3])
        self.assertNotIn(ORDER_HASH, str(error.exception))
        self.assertNotIn(self.vault.name, str(error.exception))
        self.sql.assert_not_called()
        self.logged.assert_not_called()

    def test_changed_lesson_copy_or_key_prevents_access_and_partial_results(self):
        root = self.lesson.folder
        for file in (root / "vault" / "latest.bin", next((root / "keys").iterdir())):
            original = file.read_bytes()
            file.write_bytes(b"changed")
            with self.assertRaises(RuntimeError):
                d5.read_restored(self.db, "dotnet", self.expected)
            file.write_bytes(original)
        self.sql.assert_not_called()
        self.run.assert_not_called()

        def altered(*args, **kwargs):
            (root / "vault" / "latest.bin").write_bytes(b"changed")
            return self.run.return_value
        self.run.side_effect = altered
        with self.assertRaises(RuntimeError):
            d5.read_restored(self.db, "dotnet", self.expected)
        self.assert_closed()
        self.logged.assert_not_called()

    def test_require_the_independent_joint_restore_after_receipt_comparison(self):
        marker = d5.RESTORED_LESSON
        for replacement in ("", marker + "\n" + marker, marker.replace("1800", "1950"),
                            marker.replace("fresh D2 access", "reused login"), marker.replace("read only", "write"),
                            marker.replace(", later journal refused after one match, same path retried", ""),
                            marker.replace("one match", "zero matches"), marker.replace("same path", "another path")):
            output = self.run.return_value.stdout.replace(marker + "\n", replacement + "\n" if replacement else "")
            with self.subTest(case=replacement), patch.object(self.run.return_value, "stdout", output):
                with self.assertRaises(RuntimeError):
                    d5.read_restored(self.db, "dotnet", self.expected)
                self.assert_closed()
        self.logged.assert_not_called()

    def test_restore_requires_one_exact_result_from_the_separate_order_copy(self):
        marker = d5.RESTORED_ORDERS
        for replacement in ("", marker + "\n" + marker, marker.replace("A4 B1", "A1 B1")):
            output = self.run.return_value.stdout.replace(marker + "\n", replacement + "\n" if replacement else "")
            with self.subTest(case=replacement), patch.object(self.run.return_value, "stdout", output):
                with self.assertRaises(RuntimeError):
                    d5.read_restored(self.db, "dotnet", self.expected)
                self.assert_closed()
        self.logged.assert_not_called()

    def test_restore_cannot_skip_or_repeat_the_search_without_a_key(self):
        marker = d5.RESTORED_HISTORY
        for replacement in ("", marker + "\n" + marker, marker.replace("before", "after"),
                            marker.replace(", B at 1800 with one exact UTC window", ""),
                            marker.replace(", distinct B v2 receipt without price", ""),
                            marker.replace(", 12 scoped plans with both common buffer edges and overflow limits", ""),
                            marker.replace(", B/A/B exact", ""),
                            marker.replace("swapped quotes denied", "swapped quotes accepted"),
                            marker.replace("1800", "1100")):
            output = self.run.return_value.stdout.replace(marker + "\n", replacement + "\n" if replacement else "")
            with self.subTest(replacement=replacement), patch.object(self.run.return_value, "stdout", output):
                with self.assertRaises(RuntimeError):
                    d5.read_restored(self.db, "dotnet", self.expected)
                self.assert_closed()
        self.logged.assert_not_called()

    def test_reject_partial_or_noisy_proof_with_finally_cleanup(self):
        for field, value in (("returncode", 2), ("stdout", ""), ("stderr", "private diagnostics"),
                             ("stdout", d5.DECISIONS + "\n"), ("stdout", d5.RESTORED_PRICE + "\n"),
                             ("stdout", d5.DECISIONS + "\nD5 restored price: original 1100, two rates, exact scope and intent, read only.\n"),
                             ("stdout", d5.DECISIONS + "\nD5 restored price: original 1100, two exact rate windows, stable receipt and quote, mismatches denied, read only.\n"),
                             ("stdout", f"{d5.DECISIONS}\n{d5.RESTORED_PRICE}\n{d5.RESTORED_PRICE}\n"),
                             ("stdout", "D5 advisory: 26 exact decisions on one clean backend.\n")):
            with self.subTest(field=field), patch.object(self.run.return_value, field, value):
                with self.assertRaises(RuntimeError) as error:
                    d5.read_restored(self.db, "dotnet", self.expected)
                self.assertNotIn("private diagnostics", str(error.exception))
                self.assert_closed()
        self.logged.assert_not_called()

    def test_interrupt_revokes_both_roles(self):
        self.run.side_effect = KeyboardInterrupt
        with self.assertRaises(KeyboardInterrupt):
            d5.read_restored(self.db, "dotnet", self.expected)
        self.assert_closed()
        self.logged.assert_not_called()


class AvailabilityRecoveryTest(TestCase):
    def setUp(self):
        self.data = {name: [{"version": 1}] * (total or 1) for name, total in d5.RECOVERY_TABLES.items()}
        self.data["guards"] = True
        self.data["migo_d5_availability.publication"] = [
            {"tenant_id": uid(1, tenant), "venue_id": uid(2, site), "revision": revision}
            for tenant, site, last in ((1, 1, 7), (1, 2, 12), (2, 1, 3)) for revision in range(1, last+1)
        ]
        rows = [
            {"tenant_id": uid(1, tenant), "venue_id": uid(2, 1), "booking_id": uid(4, i), "snapshot_id": uid(5, i)}
            for i, tenant in enumerate((1, 1, 2, 2, 2))
        ]
        self.data["migo_d4_confirm.receipt"] = [
            {**row, "operation": "confirm_booking", "principal_id": uid(3, 6), "command_key": key} for row, key in zip(rows, (
                "fixture-d5-confirmed", "fixture-d5-pause", "fixture-d5-confirmed", "fixture-d5-hold-companion",
                "fixture-d5-west"
            ), strict=True)
        ]
        self.data[d5.PRICE] = [dict(rows[i], principal_id=uid(3, 6)) for i in (0, 4)]
        self.set_document(
            '{"format":1,"tenant":"10000000-0000-0000-0000-000000000001","subject":"30000000-0000-0000-0000-000000000006",'
            '"venue":"20000000-0000-0000-0000-000000000001","plan":"40000000-0000-0000-0000-000000000024",'
            '"tariff":"40000000-0000-0000-0000-000000000025","quote":"41000000-0000-0000-0000-000000000006",'
            '"service":{"serviceId":"40000000-0000-0000-0000-000000000021","versionId":"40000000-0000-0000-0000-000000000022"},'
            '"publication":1,"court":{"id":"30000000-0000-0000-0000-000000000001","before":300,"after":600},'
            '"coach":{"id":"30000000-0000-0000-0000-000000000003","before":120,"after":180},'
            '"start":644720547000000000,"end":644720574000000000,"zone":"Europe/Berlin",'
            '"startOffsetSeconds":3600,"endOffsetSeconds":3600,"issued":644720475000000000,'
            '"checked":644720475000000000,"expires":644720511000000000,"currency":"XXX","base":1100,'
            '"discount":null,"total":1100,"rates":[{"from":644720547000000000,"to":644720562000000000,"perHour":1200},'
            '{"from":644720562000000000,"to":644720574000000000,"perHour":1800}]}')
        self.set_document(
            '{"format":1,"tenant":"10000000-0000-0000-0000-000000000002","subject":"30000000-0000-0000-0000-000000000006",'
            '"venue":"20000000-0000-0000-0000-000000000001","plan":"40000000-0000-0000-0000-000000000026",'
            '"tariff":"40000000-0000-0000-0000-000000000025","quote":"41000000-0000-0000-0000-000000000007",'
            '"service":{"serviceId":"40000000-0000-0000-0000-000000000021","versionId":"40000000-0000-0000-0000-000000000022"},'
            '"publication":1,"court":{"id":"30000000-0000-0000-0000-000000000001","before":300,"after":600},'
            '"coach":{"id":"30000000-0000-0000-0000-000000000003","before":120,"after":180},'
            '"start":644720763000000000,"end":644720790000000000,"zone":"UTC",'
            '"startOffsetSeconds":0,"endOffsetSeconds":0,"issued":644720691000000000,'
            '"checked":644720691000000000,"expires":644720694000000000,"currency":"XXX","base":1950,'
            '"discount":150,"total":1800,"rates":[{"from":644720763000000000,"to":644720790000000000,"perHour":2600}]}',
            index=1)
        for table in (d4.confirm_effects.AUDIT, d4.confirm_effects.OUTBOX):
            self.data[table] = [{**row, "recorded_at": "2042-01-01T10:00:00+00:00",
                                 "event_kind": "booking.confirmed", "event_version": 1} for row in rows]

    def set_document(self, payload, index=0):
        key = ("fixture-d5-confirmed", "fixture-d5-west")[index]
        digest = sha256((f"service-price:v1\n{key}\n" + payload).encode()).hexdigest().upper()
        self.data[d5.PRICE][index].update(payload=payload, checksum=digest)

    def test_west_price_requires_its_own_receipt_not_legacy_or_neighbor(self):
        self.data[d5.PRICE].reverse()
        d5.verify_recovery(self.data)
        for index in (0, 2, 3):
            data = deepcopy(self.data)
            for key in d4.confirm_effects.IDENTITY:
                data[d5.PRICE][0][key] = data["migo_d4_confirm.receipt"][index][key]
            with self.subTest(wrong_receipt=index), self.assertRaises(RuntimeError):
                d5.verify_recovery(data)

    def test_west_price_requires_the_original_utc_window_rate_and_distinct_quote(self):
        payload = self.data[d5.PRICE][1]["payload"]
        for before, after in (("2600", "1200"), ("UTC", "Europe/Berlin"), ('Seconds":0', 'Seconds":3600'),
                              ("644720763000000000", "644720763000000010"), ("1800", "1100"),
                              ("644720694000000000", "644720727000000000"),
                              ("41000000-0000-0000-0000-000000000007", "41000000-0000-0000-0000-000000000006")):
            altered = payload.replace(before, after)
            self.assertNotEqual(altered, payload)
            self.set_document(altered, index=1)
            with self.subTest(field=before), self.assertRaises(RuntimeError):
                d5.verify_recovery(self.data)

    def test_same_west_total_cannot_hide_a_lost_or_changed_discount(self):
        payload = self.data[d5.PRICE][1]["payload"]
        for rate, base, discount in ((2400, 1800, "null"), (2400, 1800, "0"), (2800, 2100, "300")):
            altered = payload.replace('"perHour":2600', f'"perHour":{rate}').replace(
                '"base":1950,"discount":150', f'"base":{base},"discount":{discount}')
            self.assertIn('"total":1800', altered)
            self.set_document(altered, index=1)
            with self.subTest(discount=discount), self.assertRaises(RuntimeError):
                d5.verify_recovery(self.data)

    def test_check_full_source_price_before_comparing_the_copy(self):
        payload = self.data[d5.PRICE][0]["payload"]
        for case, altered in (
                ("total alone", '{"total":1100}'),
                ("same total, other rates", payload.replace(":1200", ":1440").replace(":1800", ":1500")),
                ("shift boundary", payload.replace("644720562000000000", "644720562000000010")),
                ("different offset", payload.replace('"startOffsetSeconds":3600', '"startOffsetSeconds":7200')),
                ("foreign tenant", payload.replace(uid(1, 1), uid(1, 2))),
                ("empty offer", payload.replace("41000000-0000-0000-0000-000000000006", uid(0, 0))),
                ("duplicate field", payload.replace('"total":', '"total":0,"total":')),
                ("noncanonical", payload.replace('"total":', '"total": '))):
            with self.subTest(case=case):
                self.assertNotEqual(altered, payload)
                self.set_document(altered)
                with self.assertRaises(RuntimeError) as failure:
                    d5.verify_recovery(self.data)
                self.assertNotIn(altered, str(failure.exception))

    def test_price_is_bound_to_exact_receipt_and_source_text(self):
        for field, value in (("principal_id", uid(3, 7)), ("venue_id", uid(2, 2)), ("tenant_id", uid(1, 2)),
                             ("snapshot_id", uid(5, 2)), ("booking_id", uid(4, 1)), ("payload", '{"total": 1100}'),
                             ("checksum", "F" * 64), ("payload", None), ("extra", True)):
            with self.subTest(field=field), self.assertRaises(RuntimeError):
                data = deepcopy(self.data)
                data[d5.PRICE][0][field] = value
                d5.verify_recovery(data)

    def test_both_original_prices_are_insufficient_if_the_guard_body_drifted(self):
        contents = {**self.data, **d4.confirmation_metadata(availability=True)}
        contents["pricePolicies"] = d5.PRICE_POLICIES
        contents.update(priceConstraints=d5.PRICE_CONSTRAINTS, priceColumns=d5.PRICE_ATTRIBUTES)
        with patch.object(d5, "bootstrap", return_value=json.dumps(contents)):
            d5.verify_recovery(d5.recovery_snapshot(object()))
        binding = next(t for t in contents["triggers"] if t["name"] == "d5_price_immutable")
        guard = next(f for f in contents["routines"] if f["name"] == binding["function"])
        guard["body"] = sha256(b"changed").hexdigest()
        with patch.object(d5, "bootstrap", return_value=json.dumps(contents)):
            with self.assertRaisesRegex(RuntimeError, "^routines$"):
                d5.recovery_snapshot(object())

    def test_tenant_alone_is_insufficient_for_price_visibility_and_insert(self):
        contents = {**self.data, **d4.confirmation_metadata(availability=True)}
        tenant = "tenant_id = migo_catalog.tenant_scope()"
        contents["pricePolicies"] = [
            ["d5_price_append", "a", True, ["migo_d4_writer"], None, tenant],
            ["d5_price_read", "r", True, ["migo_d4_writer"], tenant, None],
        ]
        with patch.object(d5, "bootstrap", return_value=json.dumps(contents)):
            with self.assertRaisesRegex(RuntimeError, "^D5: price policies"):
                d5.recovery_snapshot(object())

    def test_two_matching_prices_do_not_prove_the_key_or_receipt_link(self):
        contents = {**self.data, **d4.confirmation_metadata(availability=True),
                    "pricePolicies": d5.PRICE_POLICIES}
        # Neither the source nor a clone of it can supply the expected key definitions.
        with patch.object(d5, "bootstrap", return_value=json.dumps(contents)):
            with self.assertRaisesRegex(RuntimeError, "^D5: price constraints"):
                d5.recovery_snapshot(object())

    def test_exact_snapshot_and_closed_observer(self):
        contents = {**self.data, **d4.confirmation_metadata(availability=True)}
        contents["pricePolicies"] = d5.PRICE_POLICIES
        contents.update(priceConstraints=d5.PRICE_CONSTRAINTS, priceColumns=d5.PRICE_ATTRIBUTES)
        with patch.object(d5, "bootstrap", return_value=json.dumps(contents)) as sql:
            snapshot = d5.recovery_snapshot(object())
        d5.verify_recovery(snapshot, deepcopy(self.data))
        query = sql.call_args.args[2].strip()
        self.assertTrue(query.startswith("BEGIN READ ONLY;") and query.endswith("ROLLBACK;"))
        self.assertIn("sha256(convert_to(p.prosrc", query)
        self.assertIn("FROM pg_trigger", query)
        self.assertIn("pg_get_expr(p.polqual,p.polrelid,true)", query)
        self.assertIn("pg_get_expr(p.polwithcheck,p.polrelid,true)", query)
        for field in ("pg_get_constraintdef(c.oid,false)", "pg_get_expr(c.conbin,c.conrelid,true)",
                      "c.conenforced", "i.indisvalid", "i.indisready", "i.indisprimary", "a.attnotnull"):
            self.assertIn(field, query)
        self.assertNotIn("SET ROLE", query)
        for name in self.data.keys() - {"guards"}:
            self.assertIn("FROM " + name, query)

    def test_price_keys_need_the_whole_snapshot_and_live_unique_indexes(self):
        contents = {**self.data, **d4.confirmation_metadata(availability=True),
                    "pricePolicies": d5.PRICE_POLICIES, "priceColumns": d5.PRICE_ATTRIBUTES}
        keys = d5.PRICE_CONSTRAINTS
        variants = [[], keys[:-1], keys[1:], keys * 2]
        for index, field, value in (
            (0, 2, keys[0][2].replace("snapshot_id", "principal_id", 1)),
            (0, 2, keys[0][2].replace("venue_id", "principal_id")),
            (3, 2, keys[3][2].replace("tenant_id, ", "")),
            (0, 3, False), (0, 4, False), (0, 5, True), (0, 6, True),
            (0, 7, None), (3, 7, False), (3, 7, 1),
            (1, 2, "private-fixture-sentinel"), (2, 2, keys[2][2].replace("65536", "65537")),
        ):
            changed = deepcopy(keys)
            changed[index][field] = value
            variants.append(changed)
        for index, variant in enumerate(variants):
            with self.subTest(case=index), patch.object(d5, "bootstrap", return_value=json.dumps(
                    dict(contents, priceConstraints=variant))):
                with self.assertRaisesRegex(RuntimeError, "^D5: price constraints differ from the PG18 contract[.]$"):
                    d5.recovery_snapshot(object())

    def test_price_columns_require_typed_non_null_values_without_defaults(self):
        contents = {**self.data, **d4.confirmation_metadata(availability=True),
                    "pricePolicies": d5.PRICE_POLICIES, "priceConstraints": d5.PRICE_CONSTRAINTS}
        columns = d5.PRICE_ATTRIBUTES
        variants = [None, columns[1:], columns + [columns[-1]]]
        for index, field, value in ((0, 1, "text"), (2, 2, False), (5, 3, True), (6, 4, False)):
            changed = deepcopy(columns)
            changed[index][field] = value
            variants.append(changed)
        for index, variant in enumerate(variants):
            with self.subTest(case=index), patch.object(d5, "bootstrap", return_value=json.dumps(
                    dict(contents, priceColumns=variant))):
                with self.assertRaisesRegex(RuntimeError, "^D5: price columns differ from the PG18 contract[.]$"):
                    d5.recovery_snapshot(object())

    def test_price_policies_check_the_subject_venue_and_exact_new_receipt(self):
        contents = {**self.data, **d4.confirmation_metadata(availability=True)}
        variants = [None, [], d5.PRICE_POLICIES[:1], d5.PRICE_POLICIES * 2]
        for index, field, before in (
            (0, 5, "r.xmin = pg_current_xact_id()::xid"), (0, 5, "r.snapshot_id = service_price.snapshot_id"),
            (0, 5, "r.principal_id = service_price.principal_id"), (0, 5, "r.operation = 'confirm_booking'::text"),
            (1, 4, "migo.d4_venue_id"), (1, 4, "migo.session_subject_id"), (1, 4, "migo_catalog.tenant_scope()"),
        ):
            policies = deepcopy(d5.PRICE_POLICIES)
            self.assertIn(before, policies[index][field])
            policies[index][field] = policies[index][field].replace(before, "private-fixture-sentinel")
            variants.append(policies)
        for policies in variants:
            contents["pricePolicies"] = policies
            with patch.object(d5, "bootstrap", return_value=json.dumps(contents)):
                with self.assertRaisesRegex(RuntimeError, "^D5: price policies differ from the PG18 contract[.]$"):
                    d5.recovery_snapshot(object())

    def test_reject_incomplete_source_and_missing_guards(self):
        for name in self.data:
            with self.subTest(name=name), self.assertRaises(RuntimeError):
                data = deepcopy(self.data)
                if name == "guards":
                    data[name] = 1
                else:
                    data[name].pop()
                d5.verify_recovery(data)

    def test_reject_replaced_revision_or_confirmation_even_before_dump(self):
        for table, field, value in (
                ("migo_d5_availability.publication", "revision", True),
                ("migo_d5_availability.publication", "revision", 2),
                ("migo_d5_availability.publication", "tenant_id", uid(1, 2)),
                ("migo_d4_confirm.receipt", "command_key", "fixture-d5-hold-companion"),
                (d4.confirm_effects.AUDIT, "booking_id", uid(4, 2)),
                (d4.confirm_effects.OUTBOX, "recorded_at", "2042-01-01T10:00:00.000001+00:00")):
            with self.subTest(table=table, field=field), self.assertRaises(RuntimeError):
                data = deepcopy(self.data)
                data[table][0][field] = value
                d5.verify_recovery(data)

    def test_equal_counts_cannot_hide_changes_in_any_table(self):
        for name in self.data.keys() - {"guards"}:
            with self.subTest(name=name), self.assertRaises(RuntimeError):
                data = deepcopy(self.data)
                data[name][0] = {**data[name][0], "changed": False}
                d5.verify_recovery(data, self.data)

    def test_compare_three_images_and_report_only_after_cleanup(self):
        source, copy = object(), object()
        snapshot = self.enterContext(patch.object(d5, "recovery_snapshot", return_value=self.data))
        overlay = self.enterContext(patch.object(d5, "effective", return_value=True))
        output = self.enterContext(patch("builtins.print"))

        def check_copy(db, roles, d2, inspect):
            before = inspect(source, None)
            self.assertIs(before, self.data)
            inspect(copy, before)
            inspect(source, before)
            output.assert_not_called()

        with patch.object(d4, "restore_closed", side_effect=check_copy):
            d5.restore_availability(source, {}, {})
        for check in (overlay, snapshot):
            self.assertEqual([call.args[0] for call in check.call_args_list], [source, copy, source])
        output.assert_called_once()
        self.assertNotIn("fixture-d5-confirmed", str(output.call_args_list))

    def test_only_d5_bridge_added_as_offline_role_and_overlay_rechecked(self):
        source, copy = object(), object()
        snapshot = self.enterContext(patch.object(d5, "recovery_snapshot", return_value=self.data))
        overlay = self.enterContext(patch.object(d5, "effective", side_effect=[True, False]))
        output = self.enterContext(patch("builtins.print"))

        def check_copy(db, roles, d2, inspect):
            self.assertIs(db, source)
            base = d4.recovery_roles(d2)
            self.assertEqual(roles, {**base, "offlineRoles": [*base["offlineRoles"], "migo_d5_reader_guard"]})
            inspect(copy, inspect(source, None))

        with patch.object(d4, "restore_closed", side_effect=check_copy), self.assertRaises(RuntimeError):
            d5.restore_availability(source, {}, {})
        self.assertEqual([call.args[0] for call in overlay.call_args_list], [source, copy])
        snapshot.assert_called_once_with(source)
        output.assert_not_called()
