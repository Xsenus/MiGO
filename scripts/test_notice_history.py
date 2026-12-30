import io
from pathlib import Path
import subprocess
import sys
import unittest
from unittest.mock import patch
from uuid import uuid4

import inspect_notice_history as history
from run_local_club import ROOT


class NoticeHistoryTests(unittest.TestCase):
    def test_waiting_jobs_are_separate_from_last_attempts(self):
        response = (b'migo_notice_counts = "0|"\n'
                    b'migo_notice_waiting = "30|6|1,2,3|0"\n'
                    b'migo_notice_review = "0|0,0,0"\n'
                    b'migo_notice_done = "0|0,0,0,0|0"\n'
                    b'migo_notice_complete = "ok"')
        snapshot = history.parse_snapshot(response, 30)
        self.assertEqual(snapshot.counts, {})
        self.assertEqual(snapshot.waiting, (1, 2, 3))
        lines = history.report(snapshot).splitlines()
        self.assertIn("Ожидают обработки не менее 30 мин — 6", lines)
        self.assertIn("  Первая попытка — 1", lines)
        self.assertIn("  Повтор после отказа — 2", lines)
        self.assertIn("  Истекла аренда до последней попытки — 3", lines)
        parts = response.splitlines()
        for bad in (response.replace(b"30|", b"31|"), response.replace(b"|6|", b"|5|"),
                    response.replace(b"1,2,3", b"1,5"), response.replace(b"1,2,3", b"-1,4,3"),
                    response.replace(b"1,2,3", b"1,2,3,0"), b"\n".join(parts[::2]),
                    b"\n".join((parts[0], parts[2], parts[1], parts[3], parts[4])), response + parts[1]):
            with self.subTest(bad=bad), self.assertRaises(ValueError):
                history.parse_snapshot(bad, 30)

    def test_final_lease_threshold_is_a_subset_not_another_pending_delivery(self):
        response = (b'migo_notice_counts = "5|elapsed:absent:1,elapsed:unknown:2,active:absent:1,dead:confirmed:1"\n'
                    b'migo_notice_waiting = "60|2|0,1,1|1"\n'
                    b'migo_notice_review = "legacy"\n'
                    b'migo_notice_done = "0|0,0,0,0|0"\n'
                    b'migo_notice_complete = "ok"')
        data = history.parse_snapshot(response, 60)
        self.assertEqual(data.final_overdue, 1)
        self.assertEqual(data.waiting, (0, 1, 1))
        lines = history.report(data).splitlines()
        self.assertIn("Истекла последняя аренда — 3", lines)
        self.assertIn("  Из них ждут передачи в разбор не менее 60 мин — 1", lines)
        self.assertIn("Ожидают обработки не менее 60 мин — 2", lines)
        for invalid in (b"60|2|0,1,1", b"60|2|0,1,1|-1", b"60|2|0,1,1|4", b"60|2|0,1,1|1|1"):
            with self.subTest(invalid=invalid), self.assertRaises(ValueError):
                history.parse_snapshot(response.replace(b"60|2|0,1,1|1", invalid), 60)
        all_ages = response.replace(b"60|2|0,1,1|1", b"0|2|0,1,1|3")
        self.assertEqual(history.parse_snapshot(all_ages, 0).final_overdue, 3)
        with self.assertRaises(ValueError):
            history.parse_snapshot(response.replace(b"60|2|", b"0|2|"), 0)

    def test_recoveries_are_an_overlay_on_matching_exhausted_messages(self):
        response = (b'migo_notice_counts = "5|dead:unrouted:2,dead:absent:1,dead:different:1,elapsed:confirmed:1"\n'
                    b'migo_notice_waiting = "0|0|0,0,0|1"\n'
                    b'migo_notice_review = "3|1,1,1"\n'
                    b'migo_notice_done = "0|0,0,0,0|0"\n'
                    b'migo_notice_complete = "ok"')
        summary = history.report(history.parse_snapshot(response, 0))
        for label in ("Исчерпаны попытки — 4", "восстановлено вручную — 2", "Владельцем — 1",
                      "Администратором — 1", "Расхождения в журнале восстановления — 1"):
            self.assertIn(label, summary)
        legacy = history.parse_snapshot(response.replace(b"3|1,1,1", b"legacy"), 0)
        self.assertIsNone(legacy.recovery)
        self.assertIn("нет журнала", history.report(legacy))
        self.assertNotIn("восстановлено вручную", history.report(legacy))
        parts = response.splitlines()
        for invalid in (b"3|1,2,0", b"4|1,1,1", b"1|0,1", b"0|-1,1,0", b"", b"old"):
            with self.subTest(invalid=invalid), self.assertRaises(ValueError):
                history.parse_snapshot(response.replace(b"3|1,1,1", invalid), 0)
        for order in ((0, 1, 3, 4), (0, 2, 1, 3, 4), (0, 1, 3, 4, 2), (0, 1, 2, 2, 3, 4)):
            with self.assertRaises(ValueError):
                history.parse_snapshot(b"\n".join(parts[i] for i in order), 0)

    def test_completed_notices_are_separate_from_last_attempts_and_manual_recoveries(self):
        response = (b'migo_notice_counts = "1|dead:different:1"\n'
                    b'migo_notice_waiting = "0|0|0,0,0|0"\n'
                    b'migo_notice_review = "legacy"\n'
                    b'migo_notice_done = "10|4,3,2,1|3"\n'
                    b'migo_notice_complete = "ok"')
        data = history.parse_snapshot(response, 0)
        self.assertEqual(data.completed, history.Completed(4, 3, 2, 1))
        self.assertEqual(data.invalid_sequences, 3)
        lines = history.report(data).splitlines()
        for line in ("Заданий с ошибкой или на последней попытке — 1", "Завершённые задания — 10",
                     "    Из них нарушен порядок попыток канала — 3",
                     "  Запись в ящике совпадает — 4", "  Содержимое записи в ящике отличается — 3",
                     "  Записи нет, срок не задан или ещё действует — 2",
                     "  Записи нет, срок истёк к моменту сверки — 1"):
            self.assertIn(line, lines)
        with self.assertRaises(ValueError):
            history.parse_snapshot(response.replace(b"legacy", b"1|1,0,0"), 0)

    def test_reject_incomplete_or_inconsistent_completed_totals(self):
        response = (b'migo_notice_counts = "0|"\n'
                    b'migo_notice_waiting = "0|0|0,0,0|0"\n'
                    b'migo_notice_review = "legacy"\n'
                    b'migo_notice_done = "7|2,2,2,1|2"\n'
                    b'migo_notice_complete = "ok"')
        self.assertEqual(sum(history.parse_snapshot(response, 0).completed), 7)
        for invalid in (b"7|2,2,2|0", b"7|2,2,2,1,0|1", b"0|2,2,2,1|0", b"5|2,2,2,-1|0", b"legacy", b"",
                        b"7|2,2,2,1", b"7|2,2,2,1|3", b"7|2,2,2,1|-1", b"7|2,2,2,1|1|0"):
            with self.subTest(invalid=invalid), self.assertRaises(ValueError):
                history.parse_snapshot(response.replace(b"7|2,2,2,1|2", invalid), 0)
        parts = response.splitlines()
        for order in ((0, 1, 2, 4), (0, 1, 3, 2, 4), (0, 1, 2, 4, 3), (0, 1, 2, 3, 3, 4)):
            with self.subTest(order=order), self.assertRaises(ValueError):
                history.parse_snapshot(b"\n".join(parts[i] for i in order), 0)

    def test_invalid_waiting_period_stops_before_reading_any_data(self):
        for value in ("-1", "1.5", "2147483648", "one"):
            with self.subTest(value=value), patch.object(sys, "stderr", new_callable=io.StringIO), \
                    patch.object(sys, "argv", ["report", "--state-dir", "saved", "--waiting-minutes", value]), \
                    patch.object(history, "inspect_history") as inspect, self.assertRaises(SystemExit) as exit_code:
                history.main()
            self.assertEqual(exit_code.exception.code, 2)
            inspect.assert_not_called()

    def test_only_complete_bounded_groups(self):
        output = b'migo_notice_counts = "3|dead:unrouted:1,elapsed:unknown:2"\nmigo_notice_complete = "ok"'
        counts = history.parse_counts(output)
        self.assertEqual(counts, {("dead", "unrouted"): 1, ("elapsed", "unknown"): 2})
        summary = history.report(history.Snapshot(counts, (0, 0, 0)))
        self.assertIn("Исчерпаны попытки — 1", summary)
        self.assertIn("Истекла последняя аренда — 2", summary)
        self.assertIn("результат канала неизвестен — 2", summary)
        self.assertIn("При сверке сообщения не отправлялись", summary)
        empty = b'migo_notice_counts = "0|"\nmigo_notice_complete = "ok"'
        self.assertEqual(history.parse_counts(empty), {})
        for bad in (b"", output + output, output.splitlines()[0], output.splitlines()[1],
                    b"\n".join(reversed(output.splitlines())), output.replace(b"3|", b"4|"),
                    output.replace(b"unrouted", b"invalid"), output.replace(b"dead", b"other"),
                    output.replace(b"dead:unrouted", b"elapsed:unknown"),
                    empty.replace(b"0|", b"0|dead:absent:0"), empty.replace(b"0|", b"1|")):
            with self.subTest(bad=bad), self.assertRaises(ValueError):
                history.parse_counts(bad)

    def test_read_only_single_user_copy_with_typed_identity(self):
        state = dict(format="local-club/5", CLUB_INSTALLATION=uuid4().hex)
        db = Path("example/data")
        with patch.object(subprocess, "run") as process:
            process.return_value.stdout = (b'migo_notice_counts = "0|"\n'
                                           b'migo_notice_waiting = "10|0|0,0,0|0"\n'
                                           b'migo_notice_review = "legacy"\n'
                                           b'migo_notice_done = "0|0,0,0,0|0"\nmigo_notice_complete = "ok"')
            self.assertEqual(history.inspect_copy(db, state, {}, 10), history.Snapshot({}, (0, 0, 0), 10))
        args, kwargs = process.call_args
        self.assertEqual(args[0][:4], ["postgres", "--single", "-D", db])
        self.assertIn("default_transaction_read_only=on", args[0])
        self.assertTrue(kwargs["capture_output"] and kwargs["check"])
        sql = kwargs["input"]
        self.assertIn(b"REPEATABLE READ READ ONLY", sql)
        self.assertIn(b"format=5", sql)
        self.assertIn(b"make_interval(mins=>10)", sql)
        self.assertLess(sql.index(b"migo_notice_waiting"), sql.index(b"COMMIT;"))
        self.assertLess(sql.index(b"migo_notice_review"), sql.index(b"COMMIT;"))
        self.assertLess(sql.index(b"migo_notice_done"), sql.index(b"COMMIT;"))
        self.assertNotIn(b"@", sql)
        self.assertEqual(sql.count(b"\n\n"), 1)
        self.assertLess(sql.index(b"COMMIT;"), sql.index(b"migo_notice_complete"))

    def test_refusal_produces_no_counts_or_raw_diagnostics(self):
        for error in (ValueError("private"), OSError("private"), subprocess.TimeoutExpired("private", 30),
                      subprocess.CalledProcessError(1, "private", output=b"private")):
            with self.subTest(error=type(error)), patch.object(sys, "argv", ["report", "--state-dir", "saved"]), \
                    patch.object(history, "inspect_history", side_effect=error), \
                    patch.object(sys, "stdout", new_callable=io.StringIO) as out, \
                    patch.object(sys, "stderr", new_callable=io.StringIO) as err:
                self.assertEqual(history.main(), 1)
                self.assertFalse(out.getvalue())
                self.assertNotIn("private", err.getvalue())
                self.assertIn("Сверка не завершена", err.getvalue())

    def test_reject_relative_or_repository_path_before_starting_postgres(self):
        with patch.object(subprocess, "run") as process:
            for path in (Path("saved"), ROOT / "saved", ROOT / ".." / "outside"):
                with self.subTest(path=path), self.assertRaises(ValueError):
                    history.inspect_history(path)
            process.assert_not_called()
