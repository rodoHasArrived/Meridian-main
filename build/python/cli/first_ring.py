"""Fast first ring: the test classes that name a changed type, as one filtered run per test project.

``recommend-validation`` maps a changed file to every test project that transitively references
its project. For a file in a core library that is a dozen projects and the 24,000-test
``Meridian.Tests`` run, which is the right final proof but slow feedback while editing. This
module answers the narrower question "which tests name what I changed?" and prints one
``buildctl test --filter`` command per test project, with the reason for every selected class:

    python build/python/cli/buildctl.py first-ring --base origin/main          # plan, read-only
    python build/python/cli/buildctl.py first-ring --changed-file src/X/Y.cs --explain
    python build/python/cli/buildctl.py first-ring --from-git --run           # run the filtered tests

Everything except ``--run`` reads files only. Selection is a text heuristic shared with
``gated-tests``: a test file is in the ring when it names a type declared in a changed source file
(type names shorter than eight characters are ignored because they match unrelated code), or when
the test file itself changed. A test that reaches the change only through another type is not in the
ring, so a passing first ring is quick feedback, never proof: run the project-level checks from
``recommend-validation`` and let the hosted gates decide.

Filters select whole classes with ``FullyQualifiedName~Namespace.Class``. Contains-matching may
select a few extra classes whose names extend a selected one; it never drops tests from a selected
class. ``--filter`` shortens test execution only: ``buildctl test`` still compiles the whole project.
"""

from __future__ import annotations

import argparse
import importlib.util
import json
import os
import re
import shlex
import subprocess
import sys
from pathlib import Path, PurePosixPath

BUILDCTL = ["python3", "build/python/cli/buildctl.py"]
SOURCE_SUFFIXES = {".cs", ".fs"}
DEFAULT_MAX_CLASSES = 40
# A type named by more test files than this is a shared vocabulary type (Money, a common DTO).
# Selecting every one of those classes would approach a whole-project run, so it is reported instead.
DEFAULT_BROAD_FILES = 60
# Keep generated command lines well below the Windows 8,191-character limit.
MAX_FILTER_CHARS = 6000
POLICY = ("First ring: test classes that name a changed type or are themselves changed. A text heuristic for fast "
          "feedback, not coverage: run the project-level checks from recommend-validation, and the hosted "
          "Meridian CI / quality-gate and integration-gate remain authoritative.")

_TEST_ATTRIBUTE = re.compile(r"^\s*\[<?\s*(?:[\w.]+\.)?\w*(?:Fact|Theory)\b", re.MULTILINE)
_FS_NAMESPACE = re.compile(r"^namespace\s+(?:rec\s+)?([\w.]+)\s*$", re.MULTILINE)
_FS_TOP_MODULE = re.compile(r"^module\s+(?:rec\s+)?([\w.]+)\s*$", re.MULTILINE)
_FS_NESTED = re.compile(r"^(?:module|type)\s+(?:private\s+|internal\s+)?([A-Za-z_]\w*)\b[^=\n]*=?", re.MULTILINE)


def _gated():
    """Load gated_tests.py beside this file (shares the type-declaration and test-file scanners)."""
    name = "meridian_first_ring_gated_tests"
    if name in sys.modules:
        return sys.modules[name]
    path = Path(__file__).resolve().with_name("gated_tests.py")
    spec = importlib.util.spec_from_file_location(name, path)
    if spec is None or spec.loader is None:
        raise ImportError(f"cannot load {path}")
    module = importlib.util.module_from_spec(spec)
    sys.modules[name] = module
    try:
        spec.loader.exec_module(module)
    except BaseException:
        sys.modules.pop(name, None)
        raise
    return module


def _plan():
    """Load validation_plan.py beside this file (path normalisation, git changes, build profiles)."""
    name = "meridian_first_ring_validation_plan"
    if name in sys.modules:
        return sys.modules[name]
    path = Path(__file__).resolve().with_name("validation_plan.py")
    spec = importlib.util.spec_from_file_location(name, path)
    if spec is None or spec.loader is None:
        raise ImportError(f"cannot load {path}")
    module = importlib.util.module_from_spec(spec)
    sys.modules[name] = module
    try:
        spec.loader.exec_module(module)
    except BaseException:
        sys.modules.pop(name, None)
        raise
    return module


_ITEM_REFERENCE = re.compile(r"^@\(\s*([A-Za-z_][\w.-]*)\s*(?:->.*)?\)$")
_SKIP_PARTS = {"bin", "obj", "node_modules", "TestResults", ".git", "artifacts"}


def _expand(root: Path, base: Path, spec: str, warnings: list[str], origin: str) -> set[str]:
    """Repository-relative files matched by a semicolon-separated MSBuild path or glob list."""
    found: set[str] = set()
    for raw in (part.strip() for part in spec.split(";")):
        if not raw:
            continue
        text = raw.replace("$(MSBuildThisFileDirectory)", base.as_posix() + "/").replace("$(MSBuildProjectDirectory)",
                                                                                          base.as_posix())
        text = text.replace("\\", "/")
        if "$(" in text or "@(" in text or "%(" in text:
            warnings.append(f"{origin} uses {raw!r}; compile ownership it implies is not evaluated.")
            continue
        candidate = Path(text) if Path(text).is_absolute() else base / text
        parts = candidate.as_posix().split("/")
        static = next((i for i, part in enumerate(parts) if any(c in part for c in "*?[")), len(parts))
        anchor = Path("/".join(parts[:static]) or "/")
        try:
            anchor = anchor.resolve()
        except OSError:
            continue
        if not anchor.is_relative_to(root):
            continue
        matches = [anchor] if static == len(parts) else anchor.glob("/".join(parts[static:]))
        for match in matches:
            if match.is_file() and match.suffix in SOURCE_SUFFIXES:
                resolved = match.resolve()
                if not resolved.is_relative_to(root):
                    continue
                relative = resolved.relative_to(root)
                if not _SKIP_PARTS.intersection(relative.parts):
                    found.add(relative.as_posix())
    return found


def manifest_items(root: Path, project: Path, within: Path, warnings: list[str]) -> dict[str, set[str]]:
    """{item name: files} for the source lists a project declares or imports from under WITHIN."""
    import xml.etree.ElementTree as ET
    relative = project.relative_to(root).as_posix()
    documents = [(project, None)]
    items: dict[str, set[str]] = {}
    index = 0
    while index < len(documents):
        path, _ = documents[index]
        index += 1
        try:
            tree = ET.parse(path)
        except (ET.ParseError, OSError) as exc:
            warnings.append(f"Cannot parse {path.relative_to(root).as_posix()}: {exc}; compile ownership unknown.")
            continue
        for element in tree.iter():
            tag = element.tag.split("}")[-1]
            if tag == "Import":
                target = (path.parent / element.get("Project", "").replace("\\", "/")).resolve()
                if target.is_file() and target.is_relative_to(within.resolve()) and \
                        all(target != doc for doc, _ in documents):
                    documents.append((target, path))
                continue
            include, remove = element.get("Include"), element.get("Remove")
            if tag in {"Compile", "PackageReference", "ProjectReference", "None", "Content", "Reference",
                       "EmbeddedResource", "Using", "InternalsVisibleTo", "Folder"} or not (include or remove):
                continue
            # Evaluation order matters: a later <Item Remove="..."/> takes files back out of the manifest.
            if include:
                files = _expand(root, path.parent, include, warnings, relative)
                files -= _expand(root, path.parent, element.get("Exclude", ""), warnings, relative)
                items.setdefault(tag, set()).update(files)
            if remove and tag in items:
                items[tag] -= _expand(root, path.parent, remove, warnings, relative)
    return items


def compile_ownership(root: Path) -> tuple[dict[str, set[str]], dict[str, set[str]], list[str]]:
    """Explicit Compile Remove/Include per test project: ({project: removed}, {project: linked-in}, warnings).

    Meridian moves some Meridian.Tests sources into Meridian.Storage.Tests and Meridian.Execution.Tests
    through item manifests (StorageCoreTestSources.props, ExecutionTestSources.props) that one project
    removes and the other includes. Directory ownership alone would filter the wrong assembly.
    Only literal paths, globs and @(Item) references defined in imported files are evaluated.
    """
    import xml.etree.ElementTree as ET
    removed: dict[str, set[str]] = {}
    included: dict[str, set[str]] = {}
    warnings: list[str] = []
    tests = root / "tests"
    if not tests.is_dir():
        return removed, included, warnings
    for project in sorted([*tests.glob("*/*.csproj"), *tests.glob("*/*.fsproj")]):
        relative = project.relative_to(root).as_posix()
        items = manifest_items(root, project, tests, warnings)
        try:
            tree = ET.parse(project)
        except (ET.ParseError, OSError):
            continue
        for element in tree.iter():
            if element.tag.split("}")[-1] != "Compile":
                continue
            for attribute, target in (("Remove", removed), ("Include", included)):
                value = element.get(attribute)
                if not value:
                    continue
                reference = _ITEM_REFERENCE.match(value.strip())
                if reference:
                    files = set(items.get(reference.group(1), set()))
                    if reference.group(1) not in items:
                        warnings.append(f"{relative} references @({reference.group(1)}) with no definition found; "
                                        "compile ownership it implies is not evaluated.")
                else:
                    files = _expand(root, project.parent, value, warnings, relative)
                if files:
                    target.setdefault(relative, set()).update(files)
    return removed, included, warnings


def _is_test_project(root: Path, project: str, cache: dict[str, bool]) -> bool:
    if project not in cache:
        try:
            text = (root / project).read_text(encoding="utf-8", errors="replace").lower()
        except OSError:
            text = ""
        explicit_false = re.search(r"<istestproject>\s*false\s*</istestproject>", text) is not None
        cache[project] = not explicit_false and (
            "<istestproject>true" in text or "microsoft.net.test.sdk" in text or '"xunit' in text)
    return cache[project]


def test_classes(text: str, suffix: str) -> list[str]:
    """Namespace-qualified top-level test containers declared in one test file."""
    if suffix == ".fs":
        top = _FS_TOP_MODULE.search(text)
        if top:
            return [top.group(1)]
        namespace = _FS_NAMESPACE.search(text)
        prefix = namespace.group(1) + "." if namespace else ""
        return sorted({prefix + name for name in _FS_NESTED.findall(text)})
    gated = _gated()
    match = gated._NAMESPACE.search(text)
    namespace = match.group(1).rstrip(";") if match else ""
    names: list[str] = []
    top_indent: int | None = None
    for line in text.splitlines():
        class_match = gated._CLASS.match(line)
        if not class_match:
            continue
        indent = len(line) - len(line.lstrip())
        if top_indent is None or indent < top_indent:
            top_indent, names = indent, []
        if indent == top_indent:
            qualified = ".".join(part for part in (namespace, class_match.group(1)) if part)
            if qualified not in names:
                names.append(qualified)
    return names


_FS_SOURCE_MODULE = re.compile(r"^\s*module\s+(?:private\s+|internal\s+|rec\s+)?(?:[\w.]+\.)?([A-Z]\w+)\s*(?:=|$)",
                               re.MULTILINE)


def declared_names(root: Path, relative: str) -> tuple[set[str], set[str]]:
    """(searchable, too-short) names declared in a changed source file.

    Types come from the gated-tests scanner. F# modules are added because function-only modules
    (``module JournalValidation =``) declare no type, yet tests call them by module name.
    """
    gated = _gated()
    path = root / relative
    if not path.is_file() or path.suffix not in SOURCE_SUFFIXES:
        return set(), set()
    text = gated._read(path)
    pattern = gated._DECLARATION_FS if path.suffix == ".fs" else gated._DECLARATION_CS
    names = set(pattern.findall(text))
    if path.suffix == ".fs":
        names |= set(_FS_SOURCE_MODULE.findall(text))
    keep = {name for name in names if len(name) >= gated.MIN_TYPE_NAME}
    return keep, names - keep


def first_ring(root: Path, changed_paths: list[str], *, max_classes: int = DEFAULT_MAX_CLASSES,
               broad_files: int = DEFAULT_BROAD_FILES, fresh: bool = False) -> dict:
    """Plan one filtered run per test project for the classes that name a changed type."""
    if max_classes < 1 or broad_files < 1:
        raise ValueError("--max-classes and --broad-files must be positive")
    gated = _gated()
    root = root.resolve()
    changed = sorted({p.replace("\\", "/") for p in changed_paths})
    types: dict[str, str] = {}
    short: dict[str, str] = {}
    changed_tests: list[str] = []
    for path in changed:
        suffix = PurePosixPath(path).suffix
        if suffix not in SOURCE_SUFFIXES:
            continue
        if path.startswith("tests/"):
            changed_tests.append(path)
            continue
        if not path.startswith("src/"):
            continue
        searchable, too_short = declared_names(root, path)
        for name in sorted(searchable):
            types.setdefault(name, path)
        for name in sorted(too_short):
            short.setdefault(name, path)

    pattern = re.compile(r"(?<!\w)(" + "|".join(sorted(map(re.escape, types), key=len, reverse=True)) + r")(?!\w)") \
        if types else None
    hits: dict[str, set[str]] = {}  # test file -> reasons (type names, or "changed test file")
    files_per_type: dict[str, set[str]] = {name: set() for name in types}
    texts: dict[str, str] = {}
    if pattern is not None or changed_tests:
        for path in gated._test_sources(root):
            relative = gated._rel(root, path)
            in_changed = relative in changed_tests
            if pattern is None and not in_changed:
                continue
            text = gated._read(path)
            found = set(pattern.findall(text)) if pattern is not None else set()
            if found or in_changed:
                texts[relative] = text
                hits[relative] = set(found) | ({"changed test file"} if in_changed else set())
                for name in found:
                    files_per_type[name].add(relative)

    broad = {name for name, files in files_per_type.items() if len(files) > broad_files}
    untested = sorted(name for name, files in files_per_type.items() if not files)
    warnings: list[str] = []
    project_cache: dict[str, bool] = {}
    projects: dict[str, dict[str, dict]] = {}
    helpers: dict[str, set[str]] = {}
    ownership = compile_ownership(root) if hits else ({}, {}, [])
    removed, linked, ownership_warnings = ownership
    warnings.extend(dict.fromkeys(ownership_warnings))
    for relative in sorted(hits):
        reasons = hits[relative] - broad
        if not reasons:
            continue
        directory_owner = gated._owning_project(root, root / relative)
        # Compile ownership: the directory's project unless it removes the file, plus any project
        # that links it in (Meridian.Storage.Tests and Meridian.Execution.Tests compile Meridian.Tests sources).
        owners = {directory_owner} if directory_owner and relative not in removed.get(directory_owner, set()) else set()
        owners |= {project for project, files in linked.items() if relative in files}
        test_owners = sorted(p for p in owners if _is_test_project(root, p, project_cache))
        if not test_owners:
            if directory_owner and relative in removed.get(directory_owner, set()):
                warnings.append(f"{relative} is removed from {directory_owner} and no test project was found that "
                                "compiles it; select its project manually.")
            else:
                helpers.setdefault(relative, set()).update(reasons)
            continue
        classes = test_classes(texts[relative], PurePosixPath(relative).suffix)
        tests = len(_TEST_ATTRIBUTE.findall(texts[relative]))
        for project in test_owners:
            if not classes:
                warnings.append(f"{relative} names {', '.join(sorted(reasons))} but declares no class this scanner "
                                f"recognises; run {project} whole to cover it.")
            entry = projects.setdefault(project, {})
            for qualified in classes:
                item = entry.setdefault(qualified, {"qualified": qualified, "files": [], "via": [], "tests": 0})
                if relative not in item["files"]:
                    item["files"].append(relative)
                    item["tests"] += tests // max(1, len(classes))
                item["via"] = sorted(set(item["via"]) | reasons)
            if not classes:
                entry.setdefault("", {"qualified": "", "files": [relative], "via": sorted(reasons), "tests": tests})

    runs = []
    definitions = None if fresh or not projects else _plan().profile_build_definitions(root)
    for project in sorted(projects):
        classes = sorted((c for c in projects[project].values()), key=lambda c: c["qualified"])
        named = [c for c in classes if c["qualified"]]
        expression = "|".join(f"FullyQualifiedName~{c['qualified']}" for c in named)
        whole = len(named) != len(classes) or len(named) > max_classes or len(expression) > MAX_FILTER_CHARS
        argv = [*BUILDCTL, "test", "--project", project]
        # Reuse the same warm session profile recommend-validation selects, so a first ring and the
        # project-level check that follows it share incremental build outputs.
        argv += ["--fresh"] if fresh else ["--profile", _plan().iteration_profile(project, definitions)]
        if not whole:
            argv += ["--filter", expression]
        if "Wpf" in project:
            argv.append("--full-wpf-build")
            warnings.append(f"{project} needs Windows with full WPF compilation; elsewhere its first ring is not proof.")
        reason = ("unrecognised test file" if len(named) != len(classes) else
                  f"{len(named)} classes exceed --max-classes {max_classes}" if len(named) > max_classes else
                  "filter too long for one command line" if whole else "")
        runs.append({"project": project, "mode": "whole-project" if whole else "filtered",
                     "wholeProjectReason": reason or None, "classes": named,
                     "approxTests": sum(c["tests"] for c in classes), "filter": None if whole else expression,
                     "argv": argv})

    for name in sorted(broad):
        warnings.append(f"{name} ({types[name]}) is named by {len(files_per_type[name])} test files, more than "
                        f"--broad-files {broad_files}; the first ring leaves it to the project-level checks.")
    if untested:
        warnings.append("No test file names " + ", ".join(f"{n} ({types[n]})" for n in untested)
                        + "; only project-level checks reach them.")
    if short:
        warnings.append("Type names under eight characters are not searched (they match unrelated code): "
                        + ", ".join(sorted(short)) + ".")
    for helper, reasons in sorted(helpers.items()):
        warnings.append(f"Shared test helper {helper} names {', '.join(sorted(reasons))}; tests that use the helper "
                        "are not in the first ring.")
    no_types = [p for p in changed if p.startswith("src/") and PurePosixPath(p).suffix in SOURCE_SUFFIXES
                and p not in set(types.values()) | set(short.values())]
    for path in no_types:
        warnings.append(f"{path} declares no type this scanner recognises; use the project-level checks for it.")
    if not changed:
        warnings.append("No changed paths supplied or discovered; the first ring is empty.")
    elif not runs and not any(p.startswith(("src/", "tests/")) and PurePosixPath(p).suffix in SOURCE_SUFFIXES
                              for p in changed):
        warnings.append("No changed C# or F# source under src/ or tests/; the first ring does not apply.")
    return {"schemaVersion": 1, "changedPaths": changed, "types": dict(sorted(types.items())),
            "runs": runs, "broadTypes": sorted(broad), "untestedTypes": untested,
            "warnings": warnings, "policy": POLICY}


def render(result: dict, *, explain: bool = False) -> list[str]:
    lines = [result["policy"], ""]
    if not result["runs"]:
        lines.append("First ring: empty.")
    for run in result["runs"]:
        count = len(run["classes"])
        scope = (f"{count} class(es), ~{run['approxTests']} test(s)" if run["mode"] == "filtered"
                 else f"whole project ({run['wholeProjectReason']})")
        lines.append(f"{run['project']}: {scope}")
        lines.append("  " + shlex.join(run["argv"]))
        if explain:
            for item in run["classes"]:
                lines.append(f"    {item['qualified']}  <- {', '.join(item['via'])}  [{', '.join(item['files'])}]")
    lines += ["Warning: " + warning for warning in result["warnings"]]
    return lines


def add_parser(subparsers: argparse._SubParsersAction) -> None:
    parser = subparsers.add_parser(
        "first-ring", help="Filtered test runs for the classes that name a changed type (fast feedback, not proof)")
    parser.add_argument("--changed-file", action="append", default=[], help="Repository-relative changed path (repeatable)")
    parser.add_argument("--from-git", action="store_true", help="Include staged, unstaged and untracked changes")
    parser.add_argument("--base", help="Include committed changes since the merge base with REF, plus local changes")
    parser.add_argument("--max-classes", type=int, default=DEFAULT_MAX_CLASSES,
                        help=f"Run a project whole when more classes are selected (default {DEFAULT_MAX_CLASSES})")
    parser.add_argument("--broad-files", type=int, default=DEFAULT_BROAD_FILES,
                        help=f"Leave out types named by more test files than this (default {DEFAULT_BROAD_FILES})")
    parser.add_argument("--explain", action="store_true", help="Show each selected class and the changed type it names")
    parser.add_argument("--json", action="store_true", help="Emit structured JSON")
    parser.add_argument("--fresh", action="store_true",
                        help="Use fresh isolated build outputs instead of the warm session profile")
    parser.add_argument("--run", action="store_true",
                        help="Run each planned buildctl test command in turn; stops at the first failure")


def _changed(args, root: Path) -> list[str]:
    plan = _plan()
    paths = [plan.normalize_path(root, value) for value in args.changed_file]
    if args.from_git or args.base is not None or not paths:
        paths.extend(plan.collect_changed_paths(root, args.base))
    return paths


def cmd_first_ring(args: argparse.Namespace, repo_root: Path) -> int:
    try:
        paths = _changed(args, repo_root)
        result = first_ring(repo_root, paths, max_classes=args.max_classes, broad_files=args.broad_files,
                            fresh=args.fresh)
    except (OSError, ValueError, UnicodeError, subprocess.SubprocessError) as exc:
        print(f"first-ring: {exc}", file=sys.stderr)
        return 2
    if args.json:
        print(json.dumps(result, indent=2))
    else:
        print("\n".join(render(result, explain=args.explain)))
    if not args.run:
        return 0
    if not result["runs"]:
        print("first-ring: nothing to run.", file=sys.stderr)
        return 0
    not_run: list[str] = []
    for index, run in enumerate(result["runs"], 1):
        if "--full-wpf-build" in run["argv"] and not _windows():
            # A non-Windows WPF build compiles a stub with no tests: 0 of 0 would look like a pass.
            print(f"\n[first-ring {index}/{len(result['runs'])}] NOT RUN {run['project']}: WPF tests need Windows.")
            not_run.append(run["project"])
            continue
        # Run through this interpreter rather than whatever `python3` resolves to (Windows has `python`).
        argv = [sys.executable, *run["argv"][1:]]
        print(f"\n[first-ring {index}/{len(result['runs'])}] {shlex.join(run['argv'])}", flush=True)
        try:
            code = subprocess.run(argv, cwd=repo_root, check=False).returncode
        except KeyboardInterrupt:
            print("first-ring: interrupted; later projects were not run.", file=sys.stderr)
            return 130
        if code != 0:
            remaining = len(result["runs"]) - index
            print(f"first-ring: {run['project']} failed (exit {code}); {remaining} later project(s) not run.",
                  file=sys.stderr)
            return code
    ran = len(result["runs"]) - len(not_run)
    if not_run:
        print(f"\nFirst ring passed for {ran} project(s); NOT RUN on this platform: {', '.join(not_run)}.")
    else:
        print("\nFirst ring passed.", end="")
    print(" This is not the project-level proof: run "
          "`python build/python/cli/buildctl.py recommend-validation --from-git` next.")
    return 0


def _windows() -> bool:
    return os.name == "nt"
