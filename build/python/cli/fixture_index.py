"""Find synthetic financial fixtures and reproduce pinned known defects.

``buildctl fixtures`` indexes the fixture directories that already exist (``tests/fixtures``,
per-project ``Fixtures``/``TestData``/``golden`` folders, dashboard dev fixtures) and answers
"is there already a fixture for X, and which tests read it?":

    python build/python/cli/buildctl.py fixtures                 # every fixture set
    python build/python/cli/buildctl.py fixtures accrual 30/360  # ranked search
    python build/python/cli/buildctl.py fixtures --json corporate-actions

``buildctl defects`` lists the characterization tests tagged ``Category=KnownDefect`` (each pins
today's defective financial behavior and states the TARGET), with the registry row and an exact
focused command. ``--run`` executes that command through ``buildctl test``:

    python build/python/cli/buildctl.py defects
    python build/python/cli/buildctl.py defects SCH-DEF-007
    python build/python/cli/buildctl.py defects CA-DEF-001 --run

Both commands only read files. The index is computed from the tree on every call, so it never
goes stale and there is nothing generated to commit. Matches are text heuristics: "no consumer
found" means no literal path or file-name reference, not proof that nothing reads the fixture.
"""

from __future__ import annotations

import argparse
import json
import os
import re
import shlex
import subprocess
import sys
from dataclasses import asdict, dataclass, field
from pathlib import Path

FIXTURE_DIR_NAMES = {"fixtures", "dev-fixtures", "testdata", "golden"}
SEARCH_ROOTS = ("tests", "src", "scripts/dev", "tools")
SKIP_DIRS = {"node_modules", "bin", "obj", ".git", "artifacts", "dist", "TestResults", "__pycache__"}
CONSUMER_SUFFIXES = {".cs", ".fs", ".py", ".ts", ".tsx", ".mjs", ".js", ".csproj", ".fsproj", ".ps1", ".sh"}
TEXT_SUFFIXES = {".json", ".jsonl", ".csv", ".md", ".txt", ".yml", ".yaml", ".xml", ".ts", ".py"}
DESCRIPTION_KEYS = ("description", "scenario", "title", "name", "purpose", "summary", "case")
MAX_DESCRIPTIONS = 6
BUILDCTL = "python build/python/cli/buildctl.py"

_DEFECT_ID = re.compile(r"(?<![A-Za-z0-9])([A-Z]{2,5})[-_]DEF[-_](\d{3})(?!\d)")
_TRAIT = re.compile(r"Trait\(\s*\"Category\"\s*,\s*\"KnownDefect\"\s*\)")
_CS_METHOD = re.compile(r"^\s*(?:public|internal|private|protected)\s+(?:static\s+)?(?:async\s+)?"
                        r"(?:Task|void|ValueTask)\s+(\w+)\s*\(")
_CS_CLASS = re.compile(r"^\s*(?:public|internal)?\s*(?:sealed\s+|static\s+|partial\s+|abstract\s+)*class\s+(\w+)")
_CS_NAMESPACE = re.compile(r"^\s*namespace\s+([\w.]+)")
_FS_TEST = re.compile(r"^\s*(?:let|member\s+\w+\.)\s*``([^`]+)``|^\s*let\s+(\w+)\s*\(\s*\)")
_TEST_ATTRIBUTE = re.compile(r"\[<?\s*(Fact|Theory)\b")
_STRING_LITERAL = re.compile(r"\"([A-Za-z0-9][A-Za-z0-9_.\-/]{3,80})\"")


def _walk(root: Path, relative_roots=SEARCH_ROOTS):
    for start in relative_roots:
        base = root / start
        if not base.is_dir():
            continue
        for directory, dirnames, filenames in os.walk(base):
            dirnames[:] = sorted(d for d in dirnames if d not in SKIP_DIRS)
            yield Path(directory), dirnames, sorted(filenames)


def _rel(root: Path, path: Path) -> str:
    return path.relative_to(root).as_posix()


# ---------------------------------------------------------------------------
# Fixture sets
# ---------------------------------------------------------------------------

@dataclass
class FixtureSet:
    path: str
    files: list[str]
    descriptions: list[str] = field(default_factory=list)
    readme: str | None = None
    consumers: list[str] = field(default_factory=list)
    score: int = 0


def _fixture_roots(root: Path) -> list[Path]:
    roots = []
    for directory, dirnames, _ in _walk(root):
        for name in list(dirnames):
            if name.lower() in FIXTURE_DIR_NAMES:
                candidate = directory / name
                # A nested golden/ under a fixture root belongs to its parent set.
                if not any(parent in roots for parent in candidate.parents):
                    roots.append(candidate)
    return sorted(roots)


def _set_dirs(root: Path, fixture_root: Path) -> list[Path]:
    """tests/fixtures holds one set per child directory; other fixture folders are one set."""
    children = [c for c in sorted(fixture_root.iterdir()) if c.is_dir() and c.name not in SKIP_DIRS]
    loose = [c for c in fixture_root.iterdir() if c.is_file()]
    if _rel(root, fixture_root) == "tests/fixtures":
        return children + ([fixture_root] if loose else [])
    return [fixture_root]


def _first_line(text: str) -> str | None:
    for line in text.splitlines():
        line = line.strip().lstrip("#").strip()
        if line and not line.startswith(("<!--", "```", "|")):
            return line[:200]
    return None


def _descriptions(path: Path) -> list[str]:
    if path.suffix.lower() not in (".json", ".jsonl"):
        return []
    try:
        text = path.read_text(encoding="utf-8", errors="replace")
    except OSError:
        return []
    found = []
    for key in DESCRIPTION_KEYS:
        for match in re.finditer(rf"\"{key}\"\s*:\s*\"([^\"]{{4,200}})\"", text, flags=re.IGNORECASE):
            found.append(match.group(1))
            if len(found) >= 2:
                return found
    return found


def collect_fixture_sets(root: Path) -> list[FixtureSet]:
    sets = []
    for fixture_root in _fixture_roots(root):
        for set_dir in _set_dirs(root, fixture_root):
            recursive = set_dir != fixture_root or _rel(root, set_dir) != "tests/fixtures"
            iterator = set_dir.rglob("*") if recursive else set_dir.iterdir()
            files = sorted(_rel(root, f) for f in iterator
                           if f.is_file() and not (set(f.relative_to(root).parts) & SKIP_DIRS))
            if not files:
                continue
            fixture = FixtureSet(path=_rel(root, set_dir), files=files)
            for name in ("README.md", "KNOWN-DEFECTS.md"):
                readme = set_dir / name
                if readme.is_file():
                    fixture.readme = _first_line(readme.read_text(encoding="utf-8", errors="replace"))
                    break
            for file in files:
                for description in _descriptions(root / file):
                    if description not in fixture.descriptions:
                        fixture.descriptions.append(description)
                if len(fixture.descriptions) >= MAX_DESCRIPTIONS:
                    break
            sets.append(fixture)
    return sets


def _consumer_needles(fixture: FixtureSet) -> list[str]:
    """Distinctive strings a reader would contain: the set's last two path segments and file names."""
    parts = fixture.path.split("/")
    needles = {"/".join(parts[-2:])}
    for file in fixture.files:
        name, stem = Path(file).name, Path(file).stem
        if name.lower() in ("readme.md", "known-defects.md") or len(stem) < 6:
            continue
        needles.add(name)
        # Bare stems are used by loaders such as Load("dividend-missing-prior-bar"); only
        # long hyphenated stems are distinctive enough to count.
        if len(stem) >= 10 and "-" in stem:
            needles.add(stem)
    return sorted(needles)


# Every byte that cannot be part of a file name becomes a space, "/" and "\\" included.
_NAME_BYTES = frozenset(b"abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789_.-")
_SEPARATE = bytes(value if value in _NAME_BYTES else 0x20 for value in range(256))


def _may_name_a_fixture(needles: set[str], pairs: list[tuple[str, str]]):
    """A fast test that is true for every file the exact matching below can match, and few others.

    Exact matching splits each file into tokens in Python, which took 10 s over the 160 MB of source
    here. This test only compares the file's names, found with two C-level passes, with the wanted ones.
    """
    if not all(name.isascii() for name in [*needles, *(part for pair in pairs for part in pair)]):
        return lambda data: True
    # A needle such as "golden/onboarding" is two names here; both must be present.
    joined = {tuple(name.split("/")) for name in needles if "/" in name} | set(pairs)
    wanted_pairs = [tuple(part.encode() for part in pair) for pair in joined]
    single = {name.encode() for name in needles if "/" not in name}

    # Exact matching also drops one extension: Load("x.v2") names the fixture x. Most names recur in
    # many files, so each is examined once.
    examined: set[bytes] = set()
    extended: set[bytes] = set()

    def test(data: bytes) -> bool:
        names = set(data.translate(_SEPARATE).split())
        new = names - examined
        examined.update(new)
        extended.update(name for name in new if name.rpartition(b".")[0] in single)
        return (not single.isdisjoint(names) or not extended.isdisjoint(names)
                or any(first in names and second in names for first, second in wanted_pairs))

    return test


def attach_consumers(root: Path, sets: list[FixtureSet]) -> None:
    """Record files that name a set by path, by file name, or by quoted path segments."""
    owners: dict[str, list[FixtureSet]] = {}
    segment_pairs: list[tuple[str, str, FixtureSet]] = []
    for fixture in sets:
        for needle in _consumer_needles(fixture):
            owners.setdefault(needle, []).append(fixture)
        parts = fixture.path.split("/")
        segment_pairs.append((parts[-2], parts[-1], fixture))
    fixture_files = {f for s in sets for f in s.files}
    token_pattern = re.compile(r"[\w.\-/]+")
    quoted_pattern = re.compile(r"\"([^\"\n]{1,120})\"")
    may_match = _may_name_a_fixture(set(owners), [(parent, leaf) for parent, leaf, _ in segment_pairs])
    for directory, _, filenames in _walk(root, ("tests", "src", "scripts", "build")):
        for filename in filenames:
            if os.path.splitext(filename)[1].lower() not in CONSUMER_SUFFIXES:
                continue
            path = directory / filename
            try:
                data = path.read_bytes()
            except OSError:
                continue
            if not may_match(data):
                continue
            relative = _rel(root, path)
            if relative in fixture_files:
                continue
            text = data.decode("utf-8", errors="replace")
            text = text.replace("\\\\", "/").replace("\\", "/")
            matched: dict[int, FixtureSet] = {}
            for token in set(token_pattern.findall(text)):
                # Every needle contains "/", "." or "-"; plain identifiers cannot match.
                if "/" not in token and "." not in token and "-" not in token:
                    continue
                components = [c for c in token.split("/") if c]
                keys = set(components)
                keys.update(f"{a}/{b}" for a, b in zip(components, components[1:]))
                keys.update(c.rpartition(".")[0] for c in components if "." in c)
                for key in keys:
                    for fixture in owners.get(key, ()):
                        matched[id(fixture)] = fixture
            # Path.Combine("fixtures", "corporate-actions") style references.
            quoted = set(quoted_pattern.findall(text))
            for parent, leaf, fixture in segment_pairs:
                if parent in quoted and leaf in quoted:
                    matched[id(fixture)] = fixture
            for fixture in matched.values():
                fixture.consumers.append(relative)


MAX_CONTENT_BYTES = 512 * 1024


def _content(root: Path, fixture: FixtureSet) -> str:
    """Lower-cased text of the set's small text files, so terms like "accrual" match inside them."""
    chunks = []
    for file in fixture.files:
        path = root / file
        if path.suffix.lower() in TEXT_SUFFIXES and path.stat().st_size <= MAX_CONTENT_BYTES:
            chunks.append(path.read_text(encoding="utf-8", errors="replace").lower())
    return "\n".join(chunks)


def _score(fixture: FixtureSet, terms: list[str], content: str = "") -> int:
    haystacks = [
        (5, fixture.path.lower()),
        (3, " ".join(fixture.files).lower()),
        (2, " ".join(fixture.descriptions + [fixture.readme or ""]).lower()),
        (1, " ".join(fixture.consumers).lower()),
        (1, content),
    ]
    total = 0
    for term in terms:
        hit = sum(weight for weight, text in haystacks if term in text)
        if hit == 0:
            return 0  # every term must match somewhere
        total += hit
    return total


def search_fixtures(root: Path, terms: list[str]) -> list[FixtureSet]:
    sets = collect_fixture_sets(root)
    attach_consumers(root, sets)
    lowered = [t.lower() for t in terms if t.strip()]
    if not lowered:
        return sets
    for fixture in sets:
        fixture.score = _score(fixture, lowered, _content(root, fixture))
    return sorted((s for s in sets if s.score), key=lambda s: (-s.score, s.path))


def _print_sets(sets: list[FixtureSet], verbose: bool) -> None:
    for fixture in sets:
        print(f"{fixture.path}  ({len(fixture.files)} file{'s' if len(fixture.files) != 1 else ''})")
        if fixture.readme:
            print(f"  about:     {fixture.readme}")
        for description in fixture.descriptions[: (MAX_DESCRIPTIONS if verbose else 2)]:
            print(f"  scenario:  {description}")
        shown = fixture.files if verbose else fixture.files[:3]
        for file in shown:
            print(f"  file:      {file}")
        if len(fixture.files) > len(shown):
            print(f"  ...        {len(fixture.files) - len(shown)} more (--verbose)")
        consumers = fixture.consumers if verbose else fixture.consumers[:4]
        if not fixture.consumers:
            print("  read by:   no literal reference found (may be loaded by convention)")
        for consumer in consumers:
            print(f"  read by:   {consumer}")
        if len(fixture.consumers) > len(consumers):
            print(f"  ...        {len(fixture.consumers) - len(consumers)} more readers (--verbose)")


def cmd_fixtures(args: argparse.Namespace, repo_root: Path) -> int:
    sets = search_fixtures(repo_root, args.terms)
    if args.json:
        print(json.dumps([asdict(s) for s in sets], indent=2))
        return 0 if sets else 1
    if not sets:
        print(f"No fixture set matches {' '.join(args.terms)!r}. Try fewer or broader terms; "
              "`buildctl defects` lists pinned financial defects.")
        return 1
    _print_sets(sets, args.verbose)
    print(f"\n{len(sets)} fixture set(s). Fixtures are synthetic; never add real account or client data.")
    return 0


# ---------------------------------------------------------------------------
# Known defects
# ---------------------------------------------------------------------------

@dataclass
class KnownDefectTest:
    ids: list[str]
    test: str
    file: str
    line: int
    project: str
    language: str
    target: str | None
    fixtures: list[str]
    registry: dict | None = None
    command: str = ""


def _owning_project(root: Path, file: Path) -> str | None:
    for parent in file.parents:
        if parent == root:
            return None
        projects = sorted(list(parent.glob("*.csproj")) + list(parent.glob("*.fsproj")))
        if projects:
            return _rel(root, projects[0])
    return None


def _comment_target(lines: list[str], start: int) -> str | None:
    for index in range(start, min(start + 30, len(lines))):
        stripped = lines[index].strip()
        if stripped.startswith("//") and "TARGET" in stripped:
            parts = [stripped.lstrip("/ ").strip()]
            for follow in lines[index + 1:index + 6]:
                follow = follow.strip()
                if not follow.startswith("//") or "CURRENT" in follow:
                    break
                parts.append(follow.lstrip("/ ").strip())
            text = " ".join(parts)
            return text[text.index("TARGET"):][:400]
    return None


def _body_end(lines: list[str], start: int, language: str) -> int:
    """Index just past a test body: the next test attribute, trait, class or test declaration."""
    limit = min(start + 60, len(lines))
    for index in range(start + 1, limit):
        line = lines[index]
        if _TEST_ATTRIBUTE.search(line) or _TRAIT.search(line) or _CS_CLASS.match(line):
            return index
        if language == "csharp" and _CS_METHOD.match(line):
            return index
        if language == "fsharp" and _FS_TEST.match(line):
            return index
    return limit


def _defect_ids(text: str) -> list[str]:
    return sorted({f"{prefix}-DEF-{number}" for prefix, number in _DEFECT_ID.findall(text)})


def _scan_file(root: Path, path: Path) -> list[KnownDefectTest]:
    lines = path.read_text(encoding="utf-8", errors="replace").splitlines()
    if not any(_TRAIT.search(line) for line in lines):
        return []
    language = "fsharp" if path.suffix == ".fs" else "csharp"
    namespace = ""
    results = []
    class_tagged: dict[str, bool] = {}
    current_class = None
    pending_trait = False
    pending_test = False
    for index, line in enumerate(lines):
        if match := _CS_NAMESPACE.match(line):
            namespace = match.group(1).rstrip(";")
        if _TRAIT.search(line):
            pending_trait = True
            continue
        if _TEST_ATTRIBUTE.search(line):
            pending_test = True
        if match := _CS_CLASS.match(line):
            current_class = match.group(1)
            class_tagged[current_class] = class_tagged.get(current_class, False) or pending_trait
            pending_trait = False
            continue
        name = None
        if language == "csharp":
            if match := _CS_METHOD.match(line):
                name = match.group(1)
        elif match := _FS_TEST.match(line):
            name = match.group(1) or match.group(2)
        if not name:
            continue
        tagged = pending_trait or (current_class is not None and class_tagged.get(current_class, False))
        is_test = pending_test
        pending_trait = pending_test = False
        if not (tagged and is_test):
            continue
        end = _body_end(lines, index, language)
        body = "\n".join(lines[index:end])
        # The name is authoritative when it carries an ID; section comments between tests do not count.
        ids = _defect_ids(name) or _defect_ids(body)
        qualified = ".".join(p for p in (namespace, current_class, name) if p) if language == "csharp" else name
        results.append(KnownDefectTest(
            ids=ids, test=qualified, file=_rel(root, path), line=index + 1,
            project=_owning_project(root, path) or "", language=language,
            target=_comment_target(lines[:end], index + 1),
            fixtures=sorted({m for m in _STRING_LITERAL.findall(body) if "-" in m and " " not in m}
                            & set(_fixture_names(root))),
        ))
    return results


_FIXTURE_NAME_CACHE: dict[Path, set[str]] = {}


def _fixture_names(root: Path) -> set[str]:
    if root not in _FIXTURE_NAME_CACHE:
        names = set()
        for fixture in collect_fixture_sets(root):
            for file in fixture.files:
                names.add(Path(file).stem)
        _FIXTURE_NAME_CACHE[root] = names
    return _FIXTURE_NAME_CACHE[root]


def _registry(root: Path) -> dict[str, dict]:
    """Rows of every KNOWN-DEFECTS.md table keyed by defect ID."""
    rows: dict[str, dict] = {}
    for registry in sorted((root / "tests").rglob("KNOWN-DEFECTS.md")):
        for line in registry.read_text(encoding="utf-8", errors="replace").splitlines():
            if not line.startswith("|"):
                continue
            cells = [cell.strip() for cell in line.strip().strip("|").split("|")]
            ids = _defect_ids(cells[0]) if cells else []
            if len(ids) == 1 and len(cells) >= 4:
                rows[ids[0]] = {"registry": _rel(root, registry), "location": cells[1][:240],
                                "resolved": "resolved" in cells[0].lower(), "target": cells[3][:400]}
    return rows


def _filter_for(test: KnownDefectTest) -> str:
    # F# backtick names contain spaces, so they match on DisplayName; C# uses the qualified name.
    return f"FullyQualifiedName~{test.test}" if test.language == "csharp" else f"DisplayName~{test.test}"


def collect_known_defects(root: Path) -> list[KnownDefectTest]:
    tests: list[KnownDefectTest] = []
    for directory, _, filenames in _walk(root, ("tests",)):
        for filename in filenames:
            if filename.endswith((".cs", ".fs")):
                tests += _scan_file(root, directory / filename)
    registry = _registry(root)
    for test in tests:
        test.registry = next((registry[i] for i in test.ids if i in registry), None)
        test.command = (f"{BUILDCTL} test --project {test.project} "
                        f"--filter {shlex.quote(_filter_for(test))}")
    return sorted(tests, key=lambda t: (t.ids or ["~"], t.file, t.line))


def cmd_defects(args: argparse.Namespace, repo_root: Path) -> int:
    tests = collect_known_defects(repo_root)
    selected = tests
    if args.query:
        query = args.query.upper().replace("_", "-")
        selected = [t for t in tests if query in t.ids or query.lower() in t.test.lower()
                    or query.lower() in t.file.lower()]
    if args.json:
        print(json.dumps([asdict(t) for t in selected], indent=2))
    elif not selected:
        print(f"No KnownDefect test matches {args.query!r}. {len(tests)} pinned test(s) exist; "
              "run without a query to list them.")
    else:
        for test in selected:
            label = ", ".join(test.ids) or "(no defect ID)"
            print(f"{label}  {test.test}")
            print(f"  at:       {test.file}:{test.line}  [{test.project}]")
            if test.registry:
                state = " (resolved; pin kept as a regression)" if test.registry["resolved"] else ""
                print(f"  registry: {test.registry['registry']}{state}")
                print(f"  location: {test.registry['location']}")
            if test.target:
                print(f"  target:   {test.target}")
            elif test.registry:
                print(f"  target:   {test.registry['target']}")
            for fixture in test.fixtures:
                print(f"  fixture:  {fixture} (`buildctl fixtures {fixture}`)")
            print(f"  run:      {test.command}")
        print(f"\n{len(selected)} pinned test(s). A KnownDefect test passes while the defect is present; "
              "a fix makes it fail and must flip it to the TARGET and update the registry in the same PR.")
    if not selected:
        return 1
    if not args.run:
        return 0
    projects = {t.project for t in selected}
    if len(projects) != 1 or not next(iter(projects)):
        print("--run needs a query whose tests share one test project; narrow it (for example by defect ID "
              "or test name).", file=sys.stderr)
        return 64
    expression = "|".join(_filter_for(t) for t in selected)
    command = [sys.executable, str(repo_root / "build/python/cli/buildctl.py"), "test",
               "--project", next(iter(projects)), "--filter", expression]
    print("Running: " + " ".join(shlex.quote(part) for part in command), flush=True)
    return subprocess.run(command, cwd=repo_root, check=False).returncode


def add_parser(subparsers: argparse._SubParsersAction) -> None:
    fixtures = subparsers.add_parser("fixtures", help="Search synthetic fixture sets and the tests that read them")
    fixtures.add_argument("terms", nargs="*", help="Search terms; every term must match (default: list all)")
    fixtures.add_argument("--json", action="store_true")
    fixtures.add_argument("--verbose", "-v", action="store_true", help="Show every file and reader")
    defects = subparsers.add_parser("defects", help="List KnownDefect characterization tests and how to reproduce them")
    defects.add_argument("query", nargs="?", help="Defect ID (SCH-DEF-007), or part of a test name or path")
    defects.add_argument("--json", action="store_true")
    defects.add_argument("--run", action="store_true", help="Run the selected tests through `buildctl test`")
