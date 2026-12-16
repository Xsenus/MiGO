import json
import os
from pathlib import Path
import tempfile
import unittest

from bench_seed import decode_output, measurement_sql, summarize
from run_stand import private_socket_path
from seed_fixture import DEFAULT_SEED, PROFILES, build_dataset, query_shapes

GOLDEN = {
    "small": "b504e03faa1d10843cfe632505777ceca2a2c9d1164a0b25f0bfa9230346567c",
    "normal": "6134528b5766f79b7d83a179b9e1101e6620cc7c9fbea9d10222e5a8b5f77a7c",
    "stress": "cfada49aae4b25d1e2276f7d33f4e69a9f3e6bd38c69f791daac00c1c6c3e1c7",
    "growth": "b742875750778d5b33ecc39c11ba0cec1c710b302b15df3f265579c8bdc12ba5",
}


class FixtureTests(unittest.TestCase):
    def test_golden_and_four_profiles_have_expected_distribution(self):
        for name, profile in PROFILES.items():
            with self.subTest(name=name):
                dataset = build_dataset(name, DEFAULT_SEED)
                man = dataset.manifest
                self.assertEqual(GOLDEN[name], man["sha256"])
                self.assertEqual(profile.facts, len(dataset.facts))
                self.assertEqual(profile.facts, sum(man["by_site"].values()))
                self.assertEqual(profile.facts, sum(man["by_org"].values()))
                self.assertEqual(profile.sites, len(man["by_site"]))
                self.assertEqual(profile.organizations, len(man["by_org"]))
                if profile.hot_percent:
                    self.assertEqual(19_200, man["by_site"][1])
                    self.assertLessEqual(max(value for site, value in man["by_site"].items() if site != 1), 209)
                else:
                    self.assertLessEqual(max(man["by_site"].values()) - min(man["by_site"].values()), 1)
        self.assertEqual(PROFILES["normal"].facts * 10, PROFILES["growth"].facts)
        self.assertEqual(PROFILES["normal"].sites * 10, PROFILES["growth"].sites)
        self.assertEqual(PROFILES["normal"].organizations * 10, PROFILES["growth"].organizations)

    def test_same_seed_has_byte_identical_copy_data_and_different_seed_has_new_digest(self):
        first = build_dataset("small", DEFAULT_SEED)
        self.assertEqual(first, build_dataset("small", DEFAULT_SEED))
        self.assertNotEqual(first.manifest["sha256"], build_dataset("small", DEFAULT_SEED + 1).manifest["sha256"])
        for bad in (0, 1_000_000_001):
            with self.assertRaises(ValueError):
                build_dataset("small", bad)

    def test_expected_rows_exercise_intervals_limits_and_cursor_tie(self):
        for name in PROFILES:
            data = build_dataset(name, DEFAULT_SEED)
            identity = {fact.id: fact for fact in data.facts}
            quiet = next(r for r in data.facts if r.site == data.manifest["sites"])
            queries = query_shapes(data)
            self.assertEqual(7, len(queries))
            self.assertIn(1, queries["calendar_hot"].expected)
            self.assertNotIn(quiet.id, queries["calendar_quiet"].expected)
            self.assertTrue(all(identity[row].org == quiet.org and identity[row].site == quiet.site
                                for row in queries["calendar_quiet"].expected))
            self.assertEqual(50, len(queries["crm_page"].expected))
            history, later = [queries[page].expected for page in ("history_first", "history_after")]
            self.assertFalse(set(history) & set(later))
            self.assertEqual(identity[history[-1]].happened, identity[later[0]].happened)
            self.assertGreater(history[-1], later[0])
            self.assertLessEqual(len(queries["queue_batch"].expected), 32)
            self.assertEqual([1], queries["settlement_key"].expected)


@unittest.skipUnless(os.name == "posix" and os.uname().sysname == "Linux", "Linux Unix socket path")
class SocketPathTests(unittest.TestCase):
    def test_owned_exact_temp_dir_works_without_needing_a_socket(self):
        with tempfile.TemporaryDirectory(prefix="migo-socket-test-", dir="/tmp") as folder:
            path = Path(folder)
            self.assertEqual(path, private_socket_path(path))

    def test_comma_in_any_component_symlink_permissions_and_length_fail_before_any_connection(self):
        with tempfile.TemporaryDirectory(prefix="migo-socket-test-", dir="/tmp") as folder:
            source = Path(folder)
            malformed = (source / "bad,name", source / "bad,ancestor" / "nested",
                         source / ("x" * 100), source / "public")
            for path in malformed:
                path.mkdir(mode=0o700, parents=True)
            malformed[-1].chmod(0o755)
            link = source / "alias"
            link.symlink_to(source, target_is_directory=True)
            for path in (*malformed, link):
                with self.subTest(path=path.name), self.assertRaises(ValueError):
                    private_socket_path(path)


class MeasurementTests(unittest.TestCase):
    def setUp(self):
        self.dataset = build_dataset("small", DEFAULT_SEED)
        query = query_shapes(self.dataset)["settlement_key"]
        self.queries = {"settlement_key": query}
        self.repeats = 3
        self.frames = []
        for iteration, ms in enumerate((6.0, .4, .3, .5)):
            self.frames.extend((f"MIGO_PLAN settlement_key {iteration}",
                json.dumps([{"Plan": {"Actual Rows": 1, "Local Hit Blocks": 2}, "Execution Time": ms}], indent=2),
                "MIGO_END"))
        self.check = "MIGO_MANIFEST " + json.dumps({key: self.dataset.manifest[key]
                    for key in ("facts", "sha256", "by_site", "by_org")})
        self.result = "MIGO_RESULT settlement_key [1]"

    def test_sql_requires_a_clean_owned_socket_before_a_temp_transaction(self):
        sql = "".join(measurement_sql(self.dataset, self.queries, "migo-stand-example_1", self.repeats))
        self.assertLess(sql.index("inet_server_addr() IS NULL"), sql.index("CREATE TEMP TABLE"))
        self.assertIn("current_setting('migo.stand_run', true) = 'migo-stand-example_1'", sql)
        self.assertIn("COPY pg_temp.migo_seed_fact", sql)
        self.assertTrue(sql.endswith("ROLLBACK;\n"))
        with self.assertRaises(ValueError):
            list(measurement_sql(self.dataset, self.queries, "unowned_socket", self.repeats))

    def test_decode_preserves_first_and_warm_timings(self):
        plans = decode_output("\n".join([self.check, *self.frames, self.result]),
                              self.dataset.manifest, self.queries, self.repeats)
        self.assertEqual({"first_ms": 6.0, "warm_samples": 3, "warm_p50_ms": .4,
                          "warm_p95_ms": .5, "warm_p99_ms": .5, "warm_local_hit_blocks_total": 6},
                         summarize(plans["settlement_key"]))

    def test_bad_digest_duplicate_plans_and_wrong_or_missing_rows_fail_closed(self):
        cases = (
            [self.check.replace(GOLDEN["small"], GOLDEN["normal"]), *self.frames, self.result],
            [self.check, *self.frames[:-3], self.result],
            [self.check, *self.frames, *self.frames, self.result],
            [self.check, *self.frames, "MIGO_RESULT settlement_key [2]"],
            [self.check, *(line.replace('"Actual Rows": 1', '"Actual Rows": 2') for line in self.frames), self.result],
            [self.check, *self.frames],
        )
        for lines in cases:
            with self.assertRaises(ValueError):
                decode_output("\n".join(lines), self.dataset.manifest, self.queries, self.repeats)


if __name__ == "__main__":
    unittest.main()
