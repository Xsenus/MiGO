import tempfile
import unittest
from pathlib import Path

from check_foundation import REQUIRED, ROOT, TASK, check, check_preview, check_roadmap


def synthetic_roadmap(accepted):
    # Переключаем отметки только во временной копии реального графа.
    roadmap = (ROOT / "docs/ROADMAP.md").read_text(encoding="utf-8")
    evidence = []

    def mark(match):
        task = match[3]
        if accepted(task):
            evidence.append(f"| {task} | принято | гипотеза | тест графа |")
        # TASK захватывает строку зависимостей эпика: сохраняем остальной текст без правок.
        offset = match.start(2) - match.start(0)
        return match[0][:offset] + ("x" if accepted(task) else " ") + match[0][offset + 1:]

    return TASK.sub(mark, roadmap), "\n".join(evidence)

class FoundationTest(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.root = Path(tmp.name)
        self.tracked = set(REQUIRED)
        for name in self.tracked:
            self.write(name, "")
        self.write("docs/ROADMAP.md", "- [ ] **MIGO-001** · task\n  - Зависимости: —.\n")

    def write(self, name, value):
        p = self.root / name
        p.parent.mkdir(parents=True, exist_ok=True)
        p.write_text(value, encoding="utf-8")

    def errors(self):
        return "\n".join(check(self.root, self.tracked))

    def test_valid_files(self):
        self.assertEqual("", self.errors())

    def test_progress_entry_belongs_below_the_table_header(self):
        heading = "# Журнал работы\n\n"
        table = "| ID | Статус | Что сделано |\n|---|---|---|\n"
        entry = "| MIGO-001 | на проверке | тест |\n"
        self.write("docs/PROGRESS.md", heading + entry + "\n" + table)
        self.assertIn("entry before progress table header", self.errors())
        self.write("docs/PROGRESS.md", heading + table + entry)
        self.assertEqual("", self.errors())

    def test_duplicate_id(self):
        self.write("docs/ROADMAP.md", "- [ ] **MIGO-001** a\n- [ ] **MIGO-001** b")
        self.assertIn("unique IDs", self.errors())

    def test_closed_requires_progress(self):
        self.write("docs/ROADMAP.md", "- [x] **MIGO-001** · done\n  - Зависимости: —.")
        self.assertIn("no accepted evidence: MIGO-001", self.errors())
        self.write("docs/PROGRESS.md", "| MIGO-001 | принято | done | verified via PR |")
        self.assertEqual("", self.errors())

    def test_child_parent_and_unknown_dependency(self):
        content = (
            "- [ ] **MIGO-001** · x\n  - Зависимости: `MIGO-404`.\n"
            "  - [ ] **MIGO-102-01** · misplaced\n"
        )
        text = "\n".join(check_roadmap(content, ""))
        self.assertIn("Unknown roadmap dependency", text)
        self.assertIn("not under its declared parent", text)

    def test_cycles_and_unclosed_child(self):
        content = (
            "- [x] **MIGO-001** · x\n  - Зависимости: `MIGO-102`.\n"
            "  - [ ] **MIGO-001-01** · child. Доказательство: отчёт.\n"
            "- [ ] **MIGO-102** · y\n  - Зависимости: `MIGO-001`.\n"
        )
        text = "\n".join(check_roadmap(content, "| MIGO-001 | принято | done | evidence |"))
        self.assertIn("Circular roadmap dependency", text)
        self.assertIn("Closed parent depends on open", text)
        self.assertIn("Closed parent contains open child", text)

    def test_rejects_malformed_task_instead_of_silently_skipping(self):
        content = ("- [ ] **MIGO-001** · ok\n  - Зависимости: —.\n"
                   "  - [ ] **MIGO-001- broken** undefined\n")
        self.assertIn("Malformed roadmap checklist", "\n".join(check_roadmap(content, "")))

    def test_unknown_child_reference(self):
        content = ("- [ ] **MIGO-001** · ok\n  - Зависимости: —.\n"
                   "  - [ ] **MIGO-001-01** · x. Доказательство: отчёт. [после: MIGO-001-99]\n")
        self.assertIn("Unknown roadmap dependency", "\n".join(check_roadmap(content, "")))

    def test_child_cycles(self):
        content = ("- [ ] **MIGO-001** · ok\n  - Зависимости: —.\n"
                   "  - [ ] **MIGO-001-01** · x. Доказательство: отчёт. [после: MIGO-001-02]\n"
                   "  - [ ] **MIGO-001-02** · y. Доказательство: отчёт. [после: MIGO-001-01]\n")
        self.assertIn("Circular roadmap dependency", "\n".join(check_roadmap(content, "")))

    def test_acceptance_status_proof_and_top_level_id(self):
        content = ("- [x] **MIGO-001** · ok\n  - Зависимости: —.\n"
                   "  - [x] **MIGO-001-01** · no proof\n"
                   "- [ ] **MIGO-102-01** · invalid epic\n  - Зависимости: —.\n")
        text = "\n".join(check_roadmap(content, "| MIGO-001 | на проверке | done | result |"))
        self.assertIn("no accepted evidence", text)
        self.assertIn("Child task needs a title and evidence", text)
        self.assertIn("Invalid top-level roadmap task", text)

    def test_reject_hidden_dependency_marker(self):
        content = ("- [ ] **MIGO-001** · ok\n  - Зависимости: —.\n"
                   "  - [ ] **MIGO-001-01** · test. Доказательство: отчёт. "
                   "[после: MIGO-001] [после:MIGO-999-01]\n")
        self.assertIn("Malformed child dependencies", "\n".join(check_roadmap(content, "")))

    def synthetic_acceptance(self, accepted):
        return check_roadmap(*synthetic_roadmap(accepted))

    def test_g1_keeps_all_internal_g0_requirements(self):
        base_open = {"MIGO-D02", "MIGO-D02-05"}

        def accepted(task):
            return task not in base_open and not task.startswith(
                ("MIGO-206", "MIGO-303", "MIGO-304", "MIGO-4")
            )

        self.assertEqual([], self.synthetic_acceptance(accepted))
        for required in ("MIGO-D01", "MIGO-D02-01", "MIGO-D02-02", "MIGO-D02-03",
                         "MIGO-D02-04", "MIGO-D02-06", "MIGO-D03", "MIGO-D03-04"):
            with self.subTest(required=required):
                errors = self.synthetic_acceptance(lambda task: accepted(task) and task != required)
                blocker = "MIGO-D03" if required == "MIGO-D03-04" else required
                if required == "MIGO-D03-04":
                    self.assertIn("Closed parent contains open child: MIGO-D03 -> MIGO-D03-04", errors)
                else:
                    self.assertIn("Closed parent depends on open task: MIGO-101 -> " + blocker, errors)

    def test_release_still_requires_opening_scope(self):
        errors = self.synthetic_acceptance(lambda task: task not in {"MIGO-D02", "MIGO-D02-05"})
        self.assertIn("Closed parent depends on open task: MIGO-303-03 -> MIGO-D02-05", errors)
        self.assertEqual([], self.synthetic_acceptance(lambda _task: True))

    def test_parent_dependencies_reject_unknown_child_or_duplicate(self):
        for refs, expected in (("`MIGO-001-99`", "Unknown roadmap dependency"),
                               ("`MIGO-001-01`, `MIGO-001-01`", "missing or malformed")):
            with self.subTest(refs=refs):
                content = ("- [ ] **MIGO-001** · ok\n  - Зависимости: —.\n"
                           "  - [ ] **MIGO-001-01** · x. Доказательство: отчёт.\n"
                           f"- [ ] **MIGO-102** · y\n  - Зависимости: {refs}.\n")
                self.assertIn(expected, "\n".join(check_roadmap(content, "")))

    def test_preview_assets_and_labels(self):
        errors = check_preview(
            self.root, self.root / "index.html",
            '<script src="trial.js"></script><img src="https://example.org/x">'
            '<label for="no-input">X</label><p id="same"></p><i id="same"></i>',
            set(),
        )
        text = "\n".join(errors)
        self.assertIn("Missing tracked preview resource", text)
        self.assertIn("External reference in offline preview", text)
        self.assertIn("Unknown label target", text)
        self.assertIn("Duplicate element ID", text)

    def test_markdown_link(self):
        self.write("README.md", "[missing](no-such-file.md)")
        self.assertIn("Invalid local Markdown link", self.errors())

    def test_local_config(self):
        self.write(".env.production", "EXAMPLE=1")
        self.tracked.add(".env.production")
        self.assertIn("Content not allowed", self.errors())

    def test_private_key_marker(self):
        self.write("README.md", "-----" + "BEGIN " + "PRIVATE KEY" + "-----")
        self.assertIn("Private key marker", self.errors())


if __name__ == "__main__":
    unittest.main()
