"""D2: the probe must prove every distinct phase before reporting success."""

import io
from contextlib import redirect_stdout
from types import SimpleNamespace
import unittest
from unittest.mock import patch

import probe_joined_session as joined

# Exact child protocol. Keep this fixture independent of the parser constants.
# Not the surrounding wrapper's own manifest/cleanup lines.
GOLDEN = """Joined session D2: reader and writer reject tenant changes; SQL error, savepoints, clean A to B pool reuse, cancellation and retry on a new backend verified.
Joined session D2: A1/A2/B and no legacy fallback, latest PostgreSQL snapshot denies read/replay/reconcile/new Move after committed admission revoke; observed PostgreSQL advisory ordering.
Joined session D2: venue calendar pages, scoped cursors, invalid projection, concurrent disable and 256-row limit verified.
Joined session D2: calendar overlap before limit, window-bound cursors and 256/257 in-window candidates verified.
Joined session D2: 10000 historical bookings, two current rows and scoped window index verified.
Joined session D2: client-only RLS, own card and pages, binding revoke and reissue verified.
Joined session D2: coach-only RLS, venue schedule, reassignment and concurrent revoke verified.
Joined session D2: coach card, list and window avoid 1024 unrelated lessons in custom and generic plans.
Joined session D2: three simultaneous coach reads, dense 256/257 window, isolated revoke and clean reused backends verified.
Joined session D2: fresh incarnation requires new scoped venue membership, no ABA; write-first observed before session revoke, exact A1/A2/B snapshots and reused clean backend.
Joined session D2: EF, receipt, audit and outbox share one real pending PID/XID; PostgreSQL expiry before final authority rolls all back, then authorized commit produces a single effect set.
Joined session D2: live A reads A1 only, lost Move denies receipt and new commands, wrong subject and venue denied, B still authorized.""".splitlines()


class JoinedSessionEvidenceTests(unittest.TestCase):
    def run_child(self, lines, code=0, *, profiles=True):
        result = SimpleNamespace(stdout="\r\n".join(lines) + "\r\n", stderr="", returncode=code)
        db = SimpleNamespace(env={}, socket="not-opened", owner_password="")
        with patch.object(joined, "bootstrap", return_value="t") as sql, \
             patch.object(joined.subprocess, "run", return_value=result) as process, redirect_stdout(io.StringIO()) as output:
            try:
                joined.run_proof(db, "synthetic-dotnet", profiles=profiles)
            finally:
                # The normal cleanup path must still execute on rejected receipts.
                self.assertEqual(3, sql.call_count)
                self.assertIn("NOLOGIN", sql.call_args_list[1].args[2])
                self.assertIn("--joined-profile-session" if profiles else "--joined-durable-session",
                              process.call_args.args[0])
                self.assertEqual(len(process.call_args.kwargs["input"].splitlines()), 7 if profiles else 5)
                for role in ("migo_d2_client_reader", "migo_d2_coach_reader"):
                    if profiles:
                        self.assertIn(f"ALTER ROLE {role} NOLOGIN PASSWORD NULL", sql.call_args_list[1].args[2])
                    else:
                        for call in sql.call_args_list:
                            self.assertNotIn(role, call.args[2])
            return output.getvalue().splitlines()

    def test_base_cannot_use_profile_receipt_or_omit_a_line(self):
        base = [*GOLDEN[:2], *GOLDEN[-3:]]
        self.assertEqual(len(GOLDEN), 12)
        self.assertEqual(base, self.run_child(base, profiles=False))
        for i in range(len(base)):
            with self.subTest(phase=i), self.assertRaisesRegex(RuntimeError, "missing evidence phase"):
                self.run_child(base[:i] + base[i+1:], profiles=False)
        with self.assertRaisesRegex(RuntimeError, "unrecognized"):
            self.run_child(GOLDEN, profiles=False)
        with self.assertRaisesRegex(RuntimeError, "missing evidence phase"):
            self.run_child(base)
        with self.assertRaisesRegex(RuntimeError, "phases out of order"):
            self.run_child(list(reversed(base)), profiles=False)
        with self.assertRaisesRegex(RuntimeError, "duplicate evidence phase"):
            self.run_child([*base, base[1]], profiles=False)

    def test_base_recovery_cannot_run_the_full_profile_setup(self):
        with patch.object(joined, "bootstrap") as sql, patch.object(joined.subprocess, "run") as process:
            with self.assertRaises(RuntimeError):
                joined.run_proof(None, "synthetic-dotnet", profiles=True, restored=True)
            sql.assert_not_called()
            process.assert_not_called()
        for text in (GOLDEN, GOLDEN[:2] + GOLDEN[-3:]):
            with self.assertRaises(RuntimeError):
                joined.verified_evidence("\n".join(text), restored=True)

    def test_complete_receipt_with_unrelated_stdout(self):
        self.assertEqual(GOLDEN, self.run_child(["unrelated output", *GOLDEN]))

    def test_duplicate_does_not_substitute_for_missing_phases(self):
        with self.assertRaisesRegex(RuntimeError, "duplicate.*scope-binding"):
            self.run_child([GOLDEN[0]] * len(GOLDEN))

    def test_each_phase_required(self):
        for i in range(len(GOLDEN)):
            with self.subTest(phase=i), self.assertRaisesRegex(RuntimeError, "missing evidence phase"):
                self.run_child(GOLDEN[:i] + GOLDEN[i + 1:])

    def test_each_phase_must_occur_only_once(self):
        for i, line in enumerate(GOLDEN):
            with self.subTest(phase=i), self.assertRaisesRegex(RuntimeError, "duplicate evidence phase"):
                self.run_child([*GOLDEN[:i], line, *GOLDEN[i:]])

    def test_every_adjacent_pair_must_stay_in_order(self):
        for i in range(len(GOLDEN) - 1):
            with self.subTest(pair=i), self.assertRaisesRegex(RuntimeError, "phases out of order"):
                self.run_child([*GOLDEN[:i], GOLDEN[i+1], GOLDEN[i], *GOLDEN[i+2:]])

    def test_calendar_cannot_replace_another_phase(self):
        calendar = next(line for line in GOLDEN if "venue calendar pages" in line)
        with self.assertRaisesRegex(RuntimeError, "duplicate.*venue-calendar"):
            self.run_child([calendar] * len(GOLDEN))

    def test_partial_or_unknown_evidence_does_not_echo_payload(self):
        marker = "private-fixture-sentinel"
        for line in (marker + GOLDEN[0], GOLDEN[0] + marker, "Joined session D2: " + marker):
            for rows in ([line, *GOLDEN[1:]], [*GOLDEN, line]):
                with self.subTest(count=len(rows)):
                    with self.assertRaisesRegex(RuntimeError, "unrecognized") as error:
                        self.run_child(rows)
                    self.assertNotIn(marker, str(error.exception))

    def test_failed_process_cannot_be_rescued_by_valid_text(self):
        with self.assertRaises(RuntimeError):
            self.run_child(GOLDEN, code=1)
