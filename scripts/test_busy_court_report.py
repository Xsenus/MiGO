"""Protocol between the Windows fixture and the offline Busy observer, with no server."""

import unittest

from busy_observer import MatrixError
from probe_busy_court import check_report


def fixture():
    rows = []
    for phase in ("no-pair", "only-A2", "only-B", "only-A1"):
        for reader in ("A1", "A2", "B"):
            occupied = phase == "only-" + reader
            evidence = "1 Occupied" if occupied else "0 Eligible"
            result = "Busy" if occupied else "Unavailable"
            rows.append(f"Cell {phase} {reader} {evidence} migo_busy_{reader.lower()} {result}")
    return [*rows, "Measured 54 46 3 5", "Busy court: closed"]


class BusyReportTests(unittest.TestCase):
    def reject(self, rows):
        with self.assertRaises((RuntimeError, MatrixError)) as caught:
            check_report("\n".join(rows) + "\n")
        self.assertNotIn("fixture-marker", str(caught.exception))

    def test_complete_native_report(self):
        for newline in ("\n", "\r\n"):
            check_report(newline.join(fixture()) + newline)

    def test_cannot_omit_duplicate_or_reorder_evidence(self):
        rows = fixture()
        for i, row in enumerate(rows):
            with self.subTest(line=i):
                self.reject(rows[:i] + rows[i+1:])
                self.reject(rows[:i] + [row] + rows[i:])
                if i:
                    self.reject(rows[:i-1] + [row, rows[i-1]] + rows[i+1:])

    def test_only_canonical_fields_without_payload_echo(self):
        rows = fixture()
        for index in range(7):
            fields = rows[0].split()
            fields[index] = "fixture-marker"
            self.reject([" ".join(fields), *rows[1:]])
        for value in ("+0", "-0", "00", "０", "1", "0  ", "\t0", "0\v", ""):
            with self.subTest(value=value):
                self.reject([rows[0].replace(" 0 ", f" {value} "), *rows[1:]])
        self.reject(["fixture-marker", *rows[1:]])
        self.reject([*rows, "fixture-marker"])
        self.reject([rows[0] + " fixture-marker", *rows[1:]])

    def test_wrong_reader_or_verdict_never_passes(self):
        rows = fixture()
        self.reject([rows[0].replace("migo_busy_a1", "migo_busy_b"), *rows[1:]])
        self.reject([row.replace(" Busy", " Unavailable") for row in rows])
        self.reject([row.replace("1 Occupied", "1 Eligible") for row in rows])

    def test_previous_counters_and_missing_teardown_are_rejected(self):
        rows = fixture()
        for counters in ("Measured 50 43 3 4", "Measured 54 45 4 5", "Measured 54 46 3 5 fixture-marker"):
            self.reject([*rows[:-2], counters, rows[-1]])
        self.reject([*rows[:-1], "Busy court: fixture-marker"])
