import tempfile
import unittest
from pathlib import Path

from check_foundation import REQUIRED, check


class FoundationTest(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.root = Path(tmp.name)
        self.tracked = set(REQUIRED)
        for name in self.tracked:
            self.write(name, "")
        self.write("docs/ROADMAP.md", "- [ ] **MIGO-001** task\n")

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
        self.write("docs/ROADMAP.md", "- [x] **MIGO-001** done")
        self.assertIn("no progress record: MIGO-001", self.errors())
        self.write("docs/PROGRESS.md", "| MIGO-001 | done | verified via PR |")
        self.assertEqual("", self.errors())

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
