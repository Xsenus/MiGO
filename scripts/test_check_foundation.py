import tempfile
import unittest
from pathlib import Path

from check_foundation import REQUIRED, check, check_preview, check_roadmap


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
