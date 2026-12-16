from datetime import date, datetime, time, timedelta, timezone
import unittest
from zoneinfo import ZoneInfo, ZoneInfoNotFoundError

from catalog_time_proof import BERLIN_DAYS, BERLIN_WALLS, NOVOSIBIRSK_DAYS, UTC_DAYS, check_evidence


def stamp(value):
    return value.astimezone(timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ")


class CatalogTimeProofTests(unittest.TestCase):
    def zone(self, name):
        try:
            return ZoneInfo(name)
        except ZoneInfoNotFoundError:
            self.skipTest("IANA tzdata не установлена для локальной сверки эталона")

    def test_golden_calendar_days_match_independent_zoneinfo(self):
        for zone, days in (("Europe/Berlin", BERLIN_DAYS), ("Asia/Novosibirsk", NOVOSIBIRSK_DAYS), ("UTC", UTC_DAYS)):
            z = self.zone(zone)
            for label, expected in days.items():
                with self.subTest(zone=zone, day=label):
                    local = date.fromisoformat(label)
                    start = datetime.combine(local, time.min, z).astimezone(timezone.utc)
                    end = datetime.combine(local + timedelta(days=1), time.min, z).astimezone(timezone.utc)
                    self.assertEqual(stamp(start), expected["start"])
                    self.assertEqual(stamp(end), expected["end"])
                    self.assertEqual((end - start).total_seconds() // 60, expected["minutes"])

    def test_golden_wall_candidates_have_exact_roundtrip_and_no_implicit_choice_in_fold(self):
        z = self.zone("Europe/Berlin")
        for label, value, requested, expected in BERLIN_WALLS:
            with self.subTest(case=label):
                wall = datetime.fromisoformat(value)
                valid = {}
                for fold in (0, 1):
                    candidate = wall.replace(tzinfo=z, fold=fold)
                    utc = candidate.astimezone(timezone.utc)
                    if utc.astimezone(z).replace(tzinfo=None) == wall:
                        valid[int(candidate.utcoffset().total_seconds() // 60)] = stamp(utc)
                pick = next(iter(valid)) if requested is None and len(valid) == 1 else requested
                self.assertEqual({"offsets": sorted(valid), "utc": valid.get(pick)}, expected)

    def test_equal_case_count_does_not_hide_wrong_offset_or_utc(self):
        expected = {probe: result for probe, _, _, result in BERLIN_WALLS}
        check_evidence(expected, expected, "эталон")
        incorrect = {**expected, "fall-unspecified": expected["fall-second"]}
        self.assertEqual(len(expected), len(incorrect))
        with self.assertRaises(RuntimeError):
            check_evidence(incorrect, expected, "неявно принят повторный час")


if __name__ == "__main__":
    unittest.main()
