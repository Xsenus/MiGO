"""D2 recovery must keep independent role, receipt and snapshot checks."""

import json
from types import SimpleNamespace
import unittest
from unittest.mock import patch

import joined_restore as restore
import persistent_move_restore_proof as c6
import probe_joined_session as joined


class JoinedRestoreTests(unittest.TestCase):
    def test_only_api_connect_and_no_active_roles_on_new_target(self):
        base = json.loads(c6.MANIFEST.read_text(encoding="utf-8"))
        contract = json.loads(joined.CONTRACT.read_text(encoding="utf-8"))
        roles = restore.target_roles(base, contract)
        self.assertEqual(["migo_api"], list(roles["standActors"]))
        expected = {*base["offlineRoles"], *base["standActors"], restore.READER,
                    restore.REVOKER, *contract["roles"]} - {"migo_api"}
        self.assertEqual(set(roles["offlineRoles"]), expected)
        self.assertEqual(len(expected), len(roles["offlineRoles"]))
        self.assertIn("migo_d2_revoker_a", expected)
        self.assertIn("migo_probe_resolver", base["standActors"])

    def test_source_and_restore_evidence_are_not_interchangeable(self):
        rows = [line for _, line in joined.RESTORED_EVIDENCE]
        self.assertEqual(len(rows), 2)
        restored = "\n".join(rows)
        source = "\n".join(line for _, line in joined.D2_EVIDENCE)
        self.assertEqual(joined.verified_evidence(restored, restored=True), rows)
        with self.assertRaises(RuntimeError):
            joined.verified_evidence(restored)
        for text in ("", source, *rows, "\n".join(reversed(rows)), restored + "\n" + restored, restored + "\n" + source):
            with self.subTest(length=len(text)), self.assertRaises(RuntimeError):
                joined.verified_evidence(text, restored=True)

    def test_restore_failure_still_closes_three_logins_without_revoker(self):
        db = SimpleNamespace(env={}, socket="not-opened", owner_password="")
        result = SimpleNamespace(stdout="\n".join(line for _, line in joined.RESTORED_EVIDENCE), stderr="", returncode=1)
        with patch.object(joined, "bootstrap", return_value="t") as sql, \
                patch.object(joined.subprocess, "run", return_value=result) as process:
            with self.assertRaises(RuntimeError):
                joined.run_proof(db, "synthetic-dotnet", restored=True)
            self.assertEqual(sql.call_count, 3)
            self.assertIn("--joined-restored-session", process.call_args.args[0])
            self.assertEqual(4, len(process.call_args.kwargs["input"].splitlines()))
            self.assertEqual(sql.call_args_list[1].args[2].count("NOLOGIN"), 3)
            for call in sql.call_args_list:
                self.assertNotIn("migo_d2_revoker_a", call.args[2])

    def test_missing_empty_or_changed_domain_fails_without_logging_values(self):
        baseline = {table: [{"id": 1}] for table in restore.TABLES}
        for name in baseline:
            for replacement in (None, [], [{"id": "private-fixture-sentinel"}]):
                changed = {**baseline, name: replacement}
                with self.subTest(table=name), patch.object(restore, "bootstrap", return_value=json.dumps(changed)):
                    with self.assertRaises(RuntimeError) as error:
                        restore.verify_copy(None, baseline)
                    self.assertNotIn("private-fixture-sentinel", str(error.exception))
        with patch.object(restore, "bootstrap", return_value=json.dumps(baseline)):
            restore.verify_copy(None, baseline)
