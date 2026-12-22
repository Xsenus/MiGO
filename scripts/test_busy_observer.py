import unittest
from dataclasses import replace

from busy_observer import MatrixError, NativePair, Observation, check_matrix


class BusyMatrixTests(unittest.TestCase):
    def setUp(self):
        self.logins = {"A1": "fixture_1", "A2": "fixture_2", "B": "fixture_3"}
        # Independent fixed golden rows: no expected data imported from the checker.
        expected = {
            "only-A1": ("Busy", "Unavailable", "Unavailable"),
            "only-A2": ("Unavailable", "Busy", "Unavailable"),
            "only-B": ("Unavailable", "Unavailable", "Busy"),
            "no-pair": ("Unavailable", "Unavailable", "Unavailable"),
        }
        self.baselines, self.observations = [], []
        for phase, results in expected.items():
            for reader, result in zip(("A1", "A2", "B"), results, strict=True):
                busy = result == "Busy"
                self.baselines.append(NativePair(phase, reader, int(busy), busy))
                self.observations.append(Observation(phase, reader, self.logins[reader], result))

    def test_complete_matrix_in_any_order(self):
        check_matrix(self.logins, reversed(self.baselines), reversed(self.observations))

    def test_missing_pair_is_not_a_general_free_assertion(self):
        self.baselines[1] = replace(self.baselines[1], court_occupied=True)
        check_matrix(self.logins, self.baselines, self.observations)

    def test_each_single_inverted_reply_is_detected(self):
        for i, row in enumerate(self.observations):
            with self.subTest(row=row), self.assertRaises(MatrixError):
                items = self.observations.copy()
                items[i] = replace(row, result="Unavailable" if row.result == "Busy" else "Busy")
                check_matrix(self.logins, self.baselines, items)

    def test_false_identity_on_a_negative_does_not_pass(self):
        # Same neutral answer, but a different physical login served the call.
        items = self.observations.copy()
        items[1] = replace(items[1], session_user=self.logins["B"])
        with self.assertRaises(MatrixError):
            check_matrix(self.logins, self.baselines, items)

    def test_bindings_stay_fixed_while_independent_streams_are_consumed(self):
        def captured_baselines():
            self.logins["A2"] = self.logins["B"]
            yield from self.baselines

        check_matrix(self.logins, captured_baselines(), self.observations)

    def test_bindings_must_be_complete_and_distinct(self):
        for logins in ({}, {**self.logins, "B": "fixture_1"}, {**self.logins, "A1": " "}):
            with self.subTest(logins=logins), self.assertRaises(MatrixError):
                check_matrix(logins, self.baselines, self.observations)

    def test_missing_duplicate_and_unknown_cells_rejected_on_either_stream(self):
        for use_native in (True, False):
            original = self.baselines if use_native else self.observations
            for changed in (original[:-1], [*original[:-1], original[0]],
                            [replace(original[0], phase="other"), *original[1:]]):
                with self.subTest(native=use_native), self.assertRaises(MatrixError):
                    check_matrix(self.logins, changed if use_native else self.baselines,
                                 self.observations if use_native else changed)

    def test_invalid_independent_baseline_refuses_even_correct_replies(self):
        for patch in ({"exact_live_pairs": 0}, {"exact_live_pairs": 2},
                      {"exact_live_pairs": True}, {"court_occupied": False}):
            with self.subTest(patch=patch), self.assertRaises(MatrixError):
                check_matrix(self.logins, [replace(self.baselines[0], **patch), *self.baselines[1:]],
                             self.observations)

    def test_extra_payload_is_rejected_without_echoing_it(self):
        items = self.observations.copy()
        for payload in ({"result": "Busy", "secret": "private-sentinel"}, "Busy:private-sentinel"):
            with self.subTest(payload=payload):
                items[0] = replace(self.observations[0], result=payload)
                with self.assertRaises(MatrixError) as error:
                    check_matrix(self.logins, self.baselines, items)
                self.assertNotIn("private-sentinel", str(error.exception))
