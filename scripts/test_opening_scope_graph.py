"""Regression for the agreed minimal opening and its release graph, without business data."""
import re
import unittest

from check_foundation import PROGRESS, ROADMAP, ROOT, TASK, check_roadmap
from test_check_foundation import synthetic_roadmap


class MinimalOpeningGraphTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.plan = (ROOT / ROADMAP).read_text(encoding="utf-8")
        cls.progress = (ROOT / PROGRESS).read_text(encoding="utf-8")
        cls.tasks = {task: (mark.lower(), title, deps) for _, mark, task, title, deps in TASK.findall(cls.plan)}

    def require(self, task, *dependencies):
        title = self.tasks[task][1]
        match = re.search(r"\[после: ([^\]]+)\]$", title)
        self.assertIsNotNone(match, task)
        self.assertTrue(set(dependencies).issubset(match.group(1).split(", ")), task)

    def test_release_graph_is_acyclic_and_keeps_full_groups_and_tournaments_after_launch(self):
        self.assertEqual([], check_roadmap(self.plan, self.progress))
        self.require("MIGO-303-03", "MIGO-D02-05", "MIGO-206", "MIGO-303-04")
        for task in ("MIGO-101", "MIGO-301-01", "MIGO-302-02"):
            self.assertNotIn("MIGO-206", "".join(self.tasks[task]), task)
        for task in ("MIGO-401", "MIGO-403"):
            self.assertIn("`MIGO-304`", self.tasks[task][2])
        self.require("MIGO-401-01", "MIGO-206-02", "MIGO-206-05")
        self.require("MIGO-401-02", "MIGO-206-04")

    def test_two_queue_domains_and_underfill_are_required_for_acceptance(self):
        self.require("MIGO-206-02", "MIGO-206-01", "MIGO-103-05")
        self.require("MIGO-206-03", "MIGO-206-01", "MIGO-103-05", "MIGO-204-02")
        self.require("MIGO-206-04", "MIGO-206-02", "MIGO-204-02")
        self.require("MIGO-206-05", "MIGO-206-02", "MIGO-206-04", "MIGO-203-05")
        self.require("MIGO-206-06", "MIGO-206-03", "MIGO-206-04", "MIGO-206-05", "MIGO-205-02")
        title = self.tasks["MIGO-206-03"][1]
        self.assertNotIn("MIGO-206-04", title)
        self.assertNotIn("MIGO-206-02", title)

    def test_accepting_scope_does_not_accept_policy_implementation_or_deployment(self):
        # Согласован состав запуска, но свидетельств реализации и выпуска пока нет.
        plan, evidence = synthetic_roadmap(
            lambda task: not task.startswith(("MIGO-206", "MIGO-303", "MIGO-304", "MIGO-4"))
        )
        self.assertIn("[x] **MIGO-D02-05**", plan)
        self.assertEqual([], check_roadmap(plan, evidence))
        self.assertIn("`MIGO-D02-05`", self.tasks["MIGO-206"][2])

        policy = plan.replace("[ ] **MIGO-206-01**", "[x] **MIGO-206-01**", 1)
        self.assertEqual(["Closed roadmap task has no accepted evidence: MIGO-206-01"],
                         check_roadmap(policy, evidence))
        evidence += "\n| MIGO-206-01 | принято | синтетика | протокол проверки |"
        self.assertEqual([], check_roadmap(policy, evidence))

    def test_promoting_post_release_work_without_moving_it_would_create_cycle(self):
        for late in ("MIGO-401-01", "MIGO-403-01"):
            with self.subTest(late=late):
                faulty = self.plan.replace("MIGO-303-04, MIGO-206]", f"MIGO-303-04, MIGO-206, {late}]")
                self.assertTrue(any("Circular roadmap dependency" in error
                                    for error in check_roadmap(faulty, self.progress)))
