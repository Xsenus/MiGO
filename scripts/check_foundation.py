"""Checks intentionally limited to the public project foundation."""
import re
import subprocess
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
ROADMAP = Path("docs/ROADMAP.md")
PROGRESS = Path("docs/PROGRESS.md")
REQUIRED = {
    "README.md", "AGENTS.md", "SECURITY.md", "docs/ARCHITECTURE.md",
    "docs/DESIGN.md", "docs/QUALITY.md", str(ROADMAP.as_posix()),
    str(PROGRESS.as_posix()), "docs/SKILLS.md", "docs/adr/TEMPLATE.md",
    ".agents/skills/migo-delivery/SKILL.md", ".agents/skills/migo-ui-quality/SKILL.md",
    ".github/pull_request_template.md", ".github/workflows/foundation.yml",
}
TASK = re.compile(r"^- \[([ xX])\] \*\*(MIGO-(?:D\d{2}|\d{3}))\*\*", re.MULTILINE)
LINK = re.compile(r"\]\(([^)\s]+)\)")
PRIVATE_KEY = re.compile(r"-----BEGIN (?:[A-Z0-9]+ )*PRIVATE KEY-----")
BLOCKED_EXT = {".key", ".pem", ".pfx", ".p12", ".jks", ".dump", ".bak", ".docx", ".xlsx"}
TEXT_EXT = {".md", ".yml", ".yaml", ".json", ".py", ".txt", ".ts", ".tsx", ".cs", ".sql"}


def tracked_paths(root):
    output = subprocess.check_output(["git", "ls-files", "-z"], cwd=root)
    return {item.decode("utf-8") for item in output.split(b"\0") if item}


def check(root, tracked):
    errors = [f"Missing tracked file: {name}" for name in sorted(REQUIRED - tracked)]
    for name in sorted(tracked):
        rel = Path(name)
        path = root / rel
        if not path.is_file() or path.is_symlink():
            errors.append(f"Invalid tracked path: {name}")
            continue
        if (rel.suffix.lower() in BLOCKED_EXT
            or any(part.lower() == "local-private" for part in rel.parts)
            or any(part.lower().startswith(".env") and part.lower() != ".env.example"
                   for part in rel.parts)):
            errors.append(f"Content not allowed in the public repository: {name}")
            continue
        if rel.suffix.lower() not in TEXT_EXT and rel.name != ".env.example":
            continue
        try:
            value = path.read_text(encoding="utf-8")
        except UnicodeDecodeError:
            errors.append(f"Expected UTF-8: {name}")
            continue
        if PRIVATE_KEY.search(value):
            errors.append(f"Private key marker in: {name}")
        if rel.suffix.lower() != ".md":
            continue
        for ref in LINK.findall(value):
            if "://" in ref or ref.startswith(("#", "mailto:")):
                continue
            target = (path.parent / ref.split("#", 1)[0]).resolve()
            if not target.is_relative_to(root.resolve()) or not target.exists():
                errors.append(f"Invalid local Markdown link: {name} -> {ref}")
    if (root / ROADMAP).is_file() and (root / PROGRESS).is_file():
        roadmap = (root / ROADMAP).read_text(encoding="utf-8")
        progress = (root / PROGRESS).read_text(encoding="utf-8")
        tasks = TASK.findall(roadmap)
        ids = [task for _, task in tasks]
        if not ids or len(ids) != len(set(ids)):
            errors.append("Roadmap must contain tasks with unique IDs.")
        for mark, task in tasks:
            if mark.lower() == "x" and not re.search(r"^\|\s*" + task + r"\s*\|", progress, re.M):
                errors.append(f"Closed roadmap task has no progress record: {task}")
    return errors


if __name__ == "__main__":
    problems = check(ROOT, tracked_paths(ROOT))
    if problems:
        for problem in problems:
            print(f"ERROR: {problem}")
        raise SystemExit(1)
    print("Foundation checks passed (docs, roadmap accounting and obvious private material).")
