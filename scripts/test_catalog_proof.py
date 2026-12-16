import unittest

from check_catalog import expected_runtime, verify_runtime_snapshots


class CatalogProofTests(unittest.TestCase):
    def test_equal_counts_do_not_hide_wrong_tenant_or_assignment(self):
        empty, a, b = expected_runtime()
        snapshots = [{"backend": 17, **scope} for scope in (empty, a, empty, b, empty, empty, empty)]
        clean = {"backend": 18, **empty}
        verify_runtime_snapshots(clean, snapshots)
        for table in ("tenant", "venue", "resource", "resource_venue"):
            with self.subTest(table=table):
                observed = [dict(value) for value in snapshots]
                expected_rows = observed[1][table]
                observed[1][table] = [b[table][0], *expected_rows[1:]]
                self.assertEqual(len(expected_rows), len(observed[1][table]))
                with self.assertRaises(RuntimeError):
                    verify_runtime_snapshots(clean, observed)

    def test_clean_session_leaks_and_backend_changes_are_not_accepted(self):
        empty, a, b = expected_runtime()
        snapshots = [{"backend": 17, **scope} for scope in (empty, a, empty, b, empty, empty, empty)]
        with self.assertRaises(RuntimeError):
            verify_runtime_snapshots({"backend": 18, **a}, snapshots)
        snapshots[3]["backend"] = 18
        with self.assertRaises(RuntimeError):
            verify_runtime_snapshots({"backend": 18, **empty}, snapshots)


if __name__ == "__main__":
    unittest.main()
