"""Checks intentionally limited to the public project foundation."""
import re
import subprocess
from html.parser import HTMLParser
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
ROADMAP = Path("docs/ROADMAP.md")
PROGRESS = Path("docs/PROGRESS.md")
REQUIRED = {
    "README.md", "AGENTS.md", "SECURITY.md", "docs/ARCHITECTURE.md",
    "docs/CLIENT_SURFACES.md", "docs/data/MODEL.md", "docs/data/PERFORMANCE.md",
    "docs/COMPONENTS.md", "docs/MASCOT.md", "docs/component-lab/index.html",
    "docs/component-lab/lab.css", "docs/component-lab/catalog.js",
    "docs/design-preview/index.html", "docs/design-preview/preview.css",
    "docs/design-preview/preview.js",
    "docs/product-preview/README.md", "docs/product-preview/player.html",
    "docs/product-preview/admin.html", "docs/product-preview/shared.css",
    "docs/product-preview/shared.js", "docs/product-preview/player.css",
    "docs/product-preview/player.js", "docs/product-preview/admin.css",
    "docs/product-preview/admin.js", "scripts/smoke_product_preview.py",
    "docs/UI_SYSTEM.md", "scripts/smoke_open_states.py", "docs/ui-controls/tokens.css",
    "docs/ui-controls/pickers.css", "docs/ui-controls/pickers.js",
    "docs/ui-controls/feedback.css", "docs/ui-controls/feedback.js",
    "docs/ui-controls/fonts/manrope-cyrillic.woff2", "docs/ui-controls/fonts/manrope-latin.woff2",
    "docs/ui-controls/fonts/MANROPE-LICENSE.txt",
    "docs/DESIGN.md", "docs/QUALITY.md", str(ROADMAP.as_posix()),
    str(PROGRESS.as_posix()), "docs/SKILLS.md", "docs/adr/TEMPLATE.md",
    ".agents/skills/migo-delivery/SKILL.md", ".agents/skills/migo-ui-quality/SKILL.md",
    ".github/pull_request_template.md", ".github/workflows/foundation.yml",
}
ID = re.compile(r"MIGO-(?:D\d{2}|\d{3})(?:-\d{2})?")
TASK = re.compile(r"^( *)- \[([ xX])\] \*\*(MIGO-(?:D\d{2}|\d{3})(?:-\d{2})?)\*\*([^\n]*)(?:\n  - Зависимости: ([^\n]+))?", re.MULTILINE)
REF = re.compile(r"\x60(MIGO-(?:D\d{2}|\d{3})(?:-\d{2})?)\x60")
LINK = re.compile(r"\]\(([^)\s]+)\)")
PRIVATE_KEY = re.compile(r"-----BEGIN (?:[A-Z0-9]+ )*PRIVATE KEY-----")
BLOCKED_EXT = {".key", ".pem", ".pfx", ".p12", ".jks", ".dump", ".bak", ".docx", ".xlsx"}
TEXT_EXT = {".md", ".yml", ".yaml", ".json", ".py", ".txt", ".ts", ".tsx", ".cs", ".sql", ".html", ".css", ".js"}


class PreviewParser(HTMLParser):
    def __init__(self):
        super().__init__()
        self.refs = []
        self.ids = []
        self.labels = []

    def handle_starttag(self, tag, pairs):
        attrs = dict(pairs)
        if attrs.get("id"):
            self.ids.append(attrs["id"])
        if tag == "label" and attrs.get("for"):
            self.labels.append(attrs["for"])
        self.refs.extend(attrs[key] for key in ("src", "href", "action") if attrs.get(key))


def check_preview(root, path, content, tracked):
    parser = PreviewParser()
    parser.feed(content)
    errors = []
    if len(set(parser.ids)) != len(parser.ids):
        errors.append(f"Duplicate element ID: {path.name}")
    if set(parser.labels) - set(parser.ids):
        errors.append(f"Unknown label target: {path.name}")
    for ref in parser.refs:
        if ref.startswith("#"):
            continue
        if ref.startswith("/") or re.match(r"^[A-Za-z][A-Za-z0-9+.-]*:", ref):
            errors.append(f"External reference in offline preview: {path.name}")
            continue
        target = (path.parent / ref.split("#", 1)[0]).resolve()
        if not target.is_relative_to(root.resolve()) or target.relative_to(root.resolve()).as_posix() not in tracked:
            errors.append(f"Missing tracked preview resource: {path.name} -> {ref}")
    return errors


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
        if rel.suffix.lower() == ".html" and rel.parent.as_posix() in ("docs/design-preview", "docs/component-lab", "docs/product-preview"):
            errors.extend(check_preview(root, path, value, tracked))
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
        header = re.search(r"^\|\s*ID\s*\|\s*Статус\s*\|", progress, re.M)
        if header and re.search(r"^\|\s*MIGO-", progress[:header.start()], re.M):
            errors.append("docs/PROGRESS.md: task entry before progress table header")
        errors.extend(check_roadmap(roadmap, progress))
    return errors


def check_roadmap(roadmap, progress):
    errors = []
    tasks = TASK.findall(roadmap)
    ids = [task for _, _, task, _, _ in tasks]
    checklist = re.findall(r"^\s*-\s*\[[^\]\n]*\][^\n]*", roadmap, re.M)
    if len(checklist) != len(tasks) or re.search(r"\b(?:undefined|TODO_ID)\b", roadmap, re.I):
        errors.append("Malformed roadmap checklist entry or placeholder.")
    if not ids or len(ids) != len(set(ids)):
        errors.append("Roadmap must contain tasks with unique IDs.")
    task_graph = {}
    explicit = {}
    child_parent = {}
    parent = None
    marks = {}
    for pad, mark, task, title, deps in tasks:
        marks[task] = mark.lower()
        if pad:
            if len(pad) != 2 or task.count("-") != 2 or task.rsplit("-", 1)[0] != parent:
                errors.append(f"Child task is not under its declared parent: {task}")
            child_parent[task] = parent
            suffixes = re.findall(r"\[после: ([^\]\n]+)\]", title)
            markers = re.findall(r"\[\s*после\b", title, re.I)
            if len(markers) != len(suffixes) or len(markers) > 1 or (suffixes and not title.strip().endswith("[после: " + suffixes[0] + "]")):
                errors.append(f"Malformed child dependencies: {task}")
            values = [item.strip() for item in suffixes[0].split(",")] if suffixes else []
            if any(not ID.fullmatch(item) for item in values) or len(values) != len(set(values)):
                errors.append(f"Malformed child dependencies: {task}")
            explicit[task] = values
            prose = re.sub(r"\[после: [^\]\n]+\]$", "", title.strip())
            if not re.fullmatch(r"·\s+.+?\.\s+Доказательство:\s+\S.*", prose.strip()):
                errors.append(f"Child task needs a title and evidence: {task}")
        else:
            if task.count("-") != 1 or not title.strip().startswith("· "):
                errors.append(f"Invalid top-level roadmap task: {task}")
            parent = task
            needs = REF.findall(deps)
            normalized = ", ".join(chr(96) + item + chr(96) for item in needs) + "."
            if deps.strip() != (normalized if needs else "—.") or len(needs) != len(set(needs)):
                errors.append(f"Parent dependency line is missing or malformed: {task}")
            explicit[task] = needs
        if marks[task] == "x" and not re.search(r"^\|\s*" + task + r"\s*\|\s*принято\s*\|[^|\n]+\|\s*[^|\n\s][^|\n]*\|", progress, re.M | re.I):
            errors.append(f"Closed roadmap task has no accepted evidence: {task}")

    for task in ids:
        owner = child_parent.get(task)
        depends = list(explicit[task])
        if task in child_parent:
            depends += explicit.get(owner, [])
        else:
            depends += [child for child, scope in child_parent.items() if scope == task]
        task_graph[task] = list(dict.fromkeys(depends))
    visited, path = set(), set()

    def visit(task):
        if task in path:
            errors.append(f"Circular roadmap dependency: {task}")
            return
        if task in visited:
            return
        path.add(task)
        for needed in task_graph[task]:
            if needed not in task_graph:
                errors.append(f"Unknown roadmap dependency: {task} -> {needed}")
            else:
                visit(needed)
                if marks.get(task) == "x" and marks.get(needed) != "x":
                    if child_parent.get(needed) == task:
                        errors.append(f"Closed parent contains open child: {task} -> {needed}")
                    else:
                        errors.append(f"Closed parent depends on open task: {task} -> {needed}")
        path.remove(task)
        visited.add(task)

    for task in task_graph:
        visit(task)
    return errors


if __name__ == "__main__":
    problems = check(ROOT, tracked_paths(ROOT))
    if problems:
        for problem in problems:
            print(f"ERROR: {problem}")
        raise SystemExit(1)
    print("Foundation checks passed (docs, roadmap accounting and obvious private material).")
