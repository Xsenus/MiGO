"""The interactive fixture cannot connect to another club or display codes in redirected output."""
from pathlib import Path
import subprocess
import sys
import unittest
from unittest.mock import Mock
from uuid import uuid4

from channel_lab import operate


class ChannelLabTest(unittest.TestCase):
    def test_isolated_launch_only(self):
        for other in (["--state-dir", "."], ["--channel-links"], ["--port", "3100"],
                      ["--channel-lab"], ["--staff-codes", "other.txt"], ["--check"]):
            with self.subTest(other=other):
                runner = Path(__file__).with_name("run_local_club.py")
                result = subprocess.run([sys.executable, "-B", str(runner), "--channel-lab", *other],
                                        capture_output=True, timeout=10)
                self.assertEqual(result.returncode, 2)
                self.assertIn(b"--channel-lab runs separately", result.stderr)

    def test_refusal_precedes_approval(self):
        for answers in (["4"], ["3", "2", "1", "1234"], ["3", "1", "1", "１２３４５６７８"],
                        ["1", "2", "1", "not a request"], ["2", "1", "1", str(uuid4()), ""],
                        ["3", "2", "1", "1234 5678", "нет"], ["1", "1", "2"], ["2", "3"]):
            with self.subTest(action=answers[0]):
                post = Mock()
                client = Mock()
                messages = []
                items = iter(answers)
                self.assertTrue(operate(post, client, [("coach", "Тренер")], lambda _: next(items),
                                        messages.append, None))
                self.assertIsNone(next(items, None))
                post.assert_not_called()
                self.assertFalse(client.mock_calls)
                self.assertTrue(messages)

    def test_bad_reply_never_confirms_or_discloses(self):
        def step():
            return dict(request=str(uuid4()), expires="2026-01-01T10:01:00Z")

        member = dict(role="coach", enabled=True)
        review = dict(step(), notBefore="2026-01-01T10:00:00Z", members=[member])
        ticket = uuid4().hex
        for invalid in ({}, {"cancelled": False}, {"cancelled": 1}, {"accepted": True},
                        {"cancelled": True, "extra": True}, None, []):
            self.check_failure([step(), (review, ticket), invalid], "нет")
        for invalid in ({}, {"code": 1}, {"code": None}, {"code": "x"}, {"code": "a" * 24, "extra": True}):
            self.check_failure([step(), (review, ticket), invalid], "заменить")
        for members in ([], [member, member], [None], [dict(member, enabled=1)],
                        [dict(member, role="other")], [dict(role="coach")], None):
            self.check_failure([step(), (dict(review, members=members), ticket)], "заменить")
        for invalid in ({}, [], None, dict(step(), request=123), dict(step(), expires="bad")):
            self.check_failure([invalid], "заменить")

    def check_failure(self, replies, decision):
        client, show, reveal = Mock(), Mock(), Mock()
        client.launch.return_value = {"request": str(uuid4())}
        post = Mock(side_effect=replies)
        answers = iter(["4", "1", "1", "да", decision])
        with self.assertRaises(ValueError):
            operate(post, client, [("coach", "Тренер")], lambda _: next(answers), show, reveal)
        self.assertEqual(post.call_count, len(replies))
        reveal.assert_not_called()
        self.assertNotIn("Отменено", str(show.call_args_list))

    def test_service_stops_with_keyboard_still_open(self):
        # The second poll happens during an input wait. Keep the parent end of
        # the pipe open until the child exits, so EOF cannot hide a stuck menu.
        for service, label in (("web", "веб-сервер"), ("api", "API")):
            with self.subTest(service=service):
                script = """
import sys
from channel_lab import monitored_input
statuses = iter([None, 0])
def stopped():
    return next(statuses, 0)
def live():
    return None
polls = (live, stopped) if sys.argv[1] == "web" else (stopped, live)
with monitored_input(*polls) as ask:
    ask("menu > ")
"""
                with subprocess.Popen([sys.executable, "-B", "-X", "utf8", "-c", script, service],
                                      cwd=Path(__file__).parent, stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                                      stderr=subprocess.PIPE, encoding="utf-8") as child:
                    try:
                        self.assertEqual(child.wait(timeout=10), 1)
                    finally:
                        child.stdin.close()
                    self.assertEqual(child.stdout.read(), "menu > ")
                    self.assertEqual(child.stderr.read().strip(), "Учебный клуб остановлен. Завершился процесс "+label+".")

    def test_buffered_answers_eof_and_no_confirmation_on_service_exit(self):
        script = """
from channel_lab import monitored_input
def live():
    return None
with monitored_input(live, live) as ask:
    assert ask("one") == "да"
    assert ask("two") == "0"
    try:
        ask("end")
    except EOFError:
        pass
    else:
        raise AssertionError("Missing EOF")
"""
        result = subprocess.run([sys.executable, "-B", "-X", "utf8", "-X", "dev", "-c", script],
                                cwd=Path(__file__).parent, input="да\n0\n", encoding="utf-8",
                                capture_output=True, timeout=10)
        self.assertEqual((result.returncode, result.stdout, result.stderr), (0, "onetwoend", ""))
        late = """
from channel_lab import monitored_input
statuses = iter([None, 1])
with monitored_input(lambda: next(statuses, 1), lambda: None) as ask:
    ask("decision")
    raise AssertionError("A late response reached the application")
"""
        result = subprocess.run([sys.executable, "-B", "-X", "utf8", "-c", late],
                                cwd=Path(__file__).parent, input="да\n", encoding="utf-8",
                                capture_output=True, timeout=10)
        self.assertEqual(result.returncode, 1)
        self.assertEqual(result.stdout, "decision")
        self.assertEqual(result.stderr.strip(), "Учебный клуб остановлен. Завершился процесс API.")
