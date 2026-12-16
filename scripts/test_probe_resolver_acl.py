import subprocess
import unittest

from probe_resolver_acl import require_stand_marker, sql_result


class ResolverHarnessContractTests(unittest.TestCase):
    def test_only_exact_unix_run_and_login_pass(self):
        run = "migo-stand-fixture"
        role = "migo_probe_resolver"
        require_stand_marker(f"{role}|{role}|unix|{run}", run, role)
        for observed in (
            "",
            None,
            f"{role}|{role}|unix|",
            f"{role}|{role}|unix|{run}-other",
            f"{role}|{role}|tcp|{run}",
            f"migo_api|{role}|unix|{run}",
            f"{role}|migo_owner|unix|{run}",
        ):
            with self.subTest(observed=observed), self.assertRaisesRegex(RuntimeError, "Проверка остановлена"):
                require_stand_marker(observed, run, role)
        with self.assertRaises(RuntimeError):
            require_stand_marker(f"{role}|{role}|unix|unsafe-fixture", "unsafe-fixture", role)

    def test_failure_diagnostics_expose_only_the_fixed_label_and_sqlstate(self):
        detail = "synthetic-unpublished-detail"
        result = subprocess.CompletedProcess([], 1, "", f"ERROR:  42501: {detail}\n")
        with self.assertRaises(RuntimeError) as error:
            sql_result(result, "учебный этап")
        self.assertIn("42501", str(error.exception))
        self.assertNotIn(detail, str(error.exception))
        sql_result(result, "ожидаемый отказ", "42501")
        with self.assertRaises(RuntimeError):
            sql_result(subprocess.CompletedProcess([], 0, "", ""), "ожидаемый отказ", "42501")


if __name__ == "__main__":
    unittest.main()
