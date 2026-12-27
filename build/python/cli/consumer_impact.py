"""Consumer impact: who outside a change names what it declares, and which review lanes that reaches.

Changing a shared contract (a DTO in ``Meridian.Contracts``, a ledger type, a Security Master record)
used to mean a manual hunt: grep the type, sort hundreds of hits into projects, remember which
projects are financial, check whether the browser has a TypeScript mirror and whether WPF consumes
it. ``first-ring`` already answers "which *tests* name this"; this module answers the source-side
question for the same change:

    python build/python/cli/buildctl.py impact --file src/Meridian.Contracts/X/Y.cs
    python build/python/cli/buildctl.py impact --from-git            # staged, unstaged and untracked
    python build/python/cli/buildctl.py impact --base origin/main --verbose

For each changed C#/F# source file it reports the owning project and subsystem (from the generated
``docs/ai/generated/repo-navigation.json``), the types the file declares now or declared before the
change, the ``src/`` projects that compile against it (reverse ``ProjectReference`` closure), and the
files in other projects, WPF XAML and the browser workstation that name each type, grouped by
subsystem. Removed type names that are still named elsewhere are listed first: those are
compile or wire breaks unless a consumer is updated in the same change. Registered C#/TypeScript
parity pairs (``build/config/contracts/type-parity-registry.json``) are named with their check.

Everything is read-only. Selection is a word-boundary text search, so reflection, DI by convention,
serialized property names and string-keyed routes are invisible to it; names shorter than eight
characters are not searched. The review hints quote the solo-developer tier table and are advice,
never a tier decision. Hosted ``Meridian CI / quality-gate`` remains the merge authority.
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
import xml.etree.ElementTree as ET
from pathlib import Path, PurePosixPath

NAVIGATION = "docs/ai/generated/repo-navigation.json"
PARITY_REGISTRY = "build/config/contracts/type-parity-registry.json"
PARITY_CHECK = "python3 build/scripts/ci/check-contract-type-parity.py"
SOURCE_SUFFIXES = {".cs", ".fs"}
CONSUMER_SUFFIXES = {".cs", ".fs", ".xaml", ".ts", ".tsx"}
SKIP_PARTS = {"bin", "obj", "node_modules", "TestResults", ".git", "artifacts", "dist", "wwwroot", "coverage"}
DEFAULT_MAX_FILES = 6
# A name referenced by more source files than this is shared vocabulary; list counts, not files.
DEFAULT_BROAD_FILES = 150
MAX_SOURCE_BYTES = 2 * 1024 * 1024
UNCATALOGUED = "uncatalogued"
# The shared contracts compile into two assemblies.
CONTRACT_PROJECTS = frozenset({"Meridian.Contracts", "Meridian.Contracts.Workflows"})
POLICY = ("Impact: source files outside the change that name a type it declares or removed, grouped by "
          "subsystem. A text heuristic: reflection, DI by convention, serialized property names and "
          "string routes are not seen. Advice for review scope, not proof of safety.")

# Subsystems whose consumers make a change financially consequential, with the tier-table row it matches
# (docs/ai/solo-developer-workflow.md#verification-tiers). Advisory only.
FINANCIAL_SUBSYSTEMS = {
    "domain-ledger-fsharp": "ledger and accounting rules",
    "accounting-operations": "ledger and accounting rules",
    "instrument-economics": "Security Master and instrument economics",
    "providers-data": "provider adapters and storage",
    "execution-risk": "order routing and pre-trade risk (Level 3 if it changes money movement or live trading)",
    "governed-reporting": "shared business logic behind governed reports",
}
WPF_PROJECT = "Meridian.Wpf"
DASHBOARD_PROJECT = "Meridian.Ui.Dashboard"


class ImpactError(Exception):
    pass


def _sibling(module_name: str, file_name: str):
    if module_name in sys.modules:
        return sys.modules[module_name]
    path = Path(__file__).resolve().with_name(file_name)
    spec = importlib.util.spec_from_file_location(module_name, path)
    if spec is None or spec.loader is None:
        raise ImportError(f"cannot load {path}")
    module = importlib.util.module_from_spec(spec)
    sys.modules[module_name] = module
    try:
        spec.loader.exec_module(module)
    except BaseException:
        sys.modules.pop(module_name, None)
        raise
    return module


def _plan():
    return _sibling("meridian_impact_validation_plan", "validation_plan.py")


def _first_ring():
    return _sibling("meridian_impact_first_ring", "first_ring.py")


_DELEGATE_CS = re.compile(r"\bdelegate\s+[^;(=){}]*?\b([A-Z]\w*)\s*(?:<[^>]*>)?\s*\(")


def declared_names(root: Path, relative: str) -> tuple[set[str], set[str]]:
    """first_ring.declared_names plus C# delegate types, which that shared scanner does not extract."""
    keep, short = _first_ring().declared_names(root, relative)
    path = root / relative
    if path.suffix == ".cs" and path.is_file():
        for name in _DELEGATE_CS.findall(_read(root, relative)):
            (keep if len(name) >= 8 else short).add(name)
    return keep, short


def _overlap():
    return _sibling("meridian_impact_pr_overlap", "pr_overlap.py")


# ---------------------------------------------------------------------------
# Repository model
# ---------------------------------------------------------------------------


def load_navigation(root: Path) -> tuple[list[dict], dict[str, str], dict[str, list[str]], list[str]]:
    """(projects [{name, path, subsystem}], subsystem titles, subsystem -> skills, warnings)."""
    warnings: list[str] = []
    path = root / NAVIGATION
    try:
        data = json.loads(path.read_text(encoding="utf-8"))
    except (OSError, ValueError) as exc:
        warnings.append(f"{NAVIGATION} unreadable ({exc.__class__.__name__}); projects are named by directory and "
                        "subsystems are unknown. Run `python build/python/cli/buildctl.py regen --fix --docs-only`.")
        data = {}
    projects = [{"name": item.get("name", ""), "path": str(item.get("path", "")).rstrip("/"),
                 "subsystem": item.get("subsystem") or UNCATALOGUED}
                for item in data.get("projectIndex", []) if item.get("name") and item.get("path")]
    titles = {item["id"]: item.get("title", item["id"]) for item in data.get("subsystems", []) if item.get("id")}
    titles.setdefault(UNCATALOGUED, "Not in a catalogued subsystem")
    skills: dict[str, list[str]] = {}
    for route in data.get("taskRoutes", []):
        skill = route.get("recommendedSkill")
        for subsystem in route.get("subsystems", []):
            if skill and skill not in skills.setdefault(subsystem, []):
                skills[subsystem].append(skill)
    return projects, titles, skills, warnings


def owning_project(path: str, projects: list[dict]) -> dict | None:
    """The catalogued project whose directory is the longest prefix of PATH."""
    best = None
    for project in projects:
        prefix = project["path"] + "/"
        if path.startswith(prefix) and (best is None or len(project["path"]) > len(best["path"])):
            best = project
    if best is None:
        parts = PurePosixPath(path).parts
        if len(parts) >= 3 and parts[0] == "src":
            return {"name": parts[1], "path": f"src/{parts[1]}", "subsystem": UNCATALOGUED}
    return best


def project_graph(root: Path) -> dict[str, set[str]]:
    """{project directory: directories of the src projects it references} for every src/*/*.{cs,fs}proj."""
    graph: dict[str, set[str]] = {}
    src = root / "src"
    if not src.is_dir():
        return graph
    for project in sorted([*src.glob("*/*.csproj"), *src.glob("*/*.fsproj")]):
        directory = project.parent.relative_to(root).as_posix()
        references = graph.setdefault(directory, set())
        try:
            tree = ET.parse(project)
        except (ET.ParseError, OSError):
            continue
        for element in tree.iter():
            if element.tag.split("}")[-1] != "ProjectReference":
                continue
            include = (element.get("Include") or "").replace("\\", "/")
            if not include or "$(" in include:
                continue
            target = (project.parent / include).resolve()
            try:
                relative = target.parent.relative_to(root.resolve()).as_posix()
            except ValueError:
                continue
            if relative.startswith("src/"):
                references.add(relative)
    return graph


def _glob_regex(pattern: str) -> re.Pattern:
    """MSBuild-style glob (``**`` spans directories, ``*`` and ``?`` do not) as a full-path regex."""
    out, i = [], 0
    while i < len(pattern):
        if pattern.startswith("**/", i):
            out.append("(?:.*/)?")
            i += 3
        elif pattern.startswith("**", i):
            out.append(".*")
            i += 2
        elif pattern[i] == "*":
            out.append("[^/]*")
            i += 1
        elif pattern[i] == "?":
            out.append("[^/]")
            i += 1
        else:
            out.append(re.escape(pattern[i]))
            i += 1
    return re.compile("".join(out) + r"\Z")


def link_patterns(root: Path) -> list[tuple[re.Pattern, str]]:
    """(repository-relative include pattern, compiling project directory) for every linked Compile Include.

    Matching a pattern does not need the file to exist, so a deleted linked file keeps the project that
    compiled it (expanding the glob against today's tree would no longer find it)."""
    patterns: list[tuple[re.Pattern, str]] = []
    src = root / "src"
    if not src.is_dir():
        return patterns
    resolved_root = root.resolve()
    for project in sorted([*src.glob("*/*.csproj"), *src.glob("*/*.fsproj")]):
        directory = project.parent.relative_to(root).as_posix()
        try:
            tree = ET.parse(project)
        except (ET.ParseError, OSError):
            continue
        for element in tree.iter():
            include = element.get("Include") if element.tag.split("}")[-1] == "Compile" else None
            if not include:
                continue
            for raw in (part.strip().replace("\\", "/") for part in include.split(";")):
                if not raw.startswith("..") or "$(" in raw or "@(" in raw:
                    continue
                parts = raw.split("/")
                static = next((i for i, part in enumerate(parts) if any(c in part for c in "*?[")), len(parts))
                try:
                    anchor = (project.parent / "/".join(parts[:static])).resolve().relative_to(resolved_root)
                except (OSError, ValueError):
                    continue
                if anchor.as_posix().startswith(directory + "/"):
                    continue
                full = "/".join([anchor.as_posix(), *parts[static:]]) if static < len(parts) else anchor.as_posix()
                patterns.append((_glob_regex(full), directory))
    return patterns


def compile_overrides(root: Path) -> tuple[dict[str, str], set[str], list[str]]:
    """({file: project directory that compiles it via a linked Compile Include}, {files removed from their
    directory's project}, warnings). Meridian.Storage.Accounting compiles src/Meridian.Storage/Ledger/** and
    other folders that Meridian.Storage removes, so directory ownership alone names the wrong project.
    Meridian.Contracts and Meridian.Contracts.Workflows share an imported @(Item) list for the same purpose."""
    ring = _first_ring()
    linked: dict[str, str] = {}
    removed: set[str] = set()
    warnings: list[str] = []
    src = root / "src"
    if not src.is_dir():
        return linked, removed, warnings
    for project in sorted([*src.glob("*/*.csproj"), *src.glob("*/*.fsproj")]):
        directory = project.parent.relative_to(root).as_posix()
        try:
            tree = ET.parse(project)
        except (ET.ParseError, OSError):
            continue
        relative = project.relative_to(root).as_posix()
        items: dict[str, set[str]] | None = None

        def expand(spec: str) -> set[str]:
            nonlocal items
            reference = ring._ITEM_REFERENCE.match(spec.strip())
            if reference is None:
                return ring._expand(root, project.parent, spec, warnings, relative)
            if items is None:
                items = ring.manifest_items(root, project, src, warnings)
            if reference.group(1) not in items:
                warnings.append(f"{relative} references @({reference.group(1)}) with no definition found; "
                                "compile ownership it implies is not evaluated.")
            return items.get(reference.group(1), set())

        for element in tree.iter():
            if element.tag.split("}")[-1] != "Compile":
                continue
            if element.get("Remove"):
                removed |= expand(element.get("Remove"))
            include = element.get("Include")
            if include and include.startswith(("..", "$(", "@(")):
                for file in expand(include):
                    if not file.startswith(directory + "/"):
                        linked[file] = directory
    return linked, removed, warnings


class Ownership:
    """Which project compiles a file: linked Compile Include first, then the nearest project directory."""

    def __init__(self, root: Path, projects: list[dict], graph: dict[str, set[str]]):
        self.projects = list(projects)
        known = {project["path"] for project in self.projects}
        for directory in graph:
            if directory not in known:
                self.projects.append({"name": PurePosixPath(directory).name, "path": directory,
                                      "subsystem": UNCATALOGUED})
        self.by_path = {project["path"]: project for project in self.projects}
        self.linked, self.removed, self.warnings = compile_overrides(root)
        self.root = root
        self.patterns: list[tuple[re.Pattern, str]] | None = None
        self._declared: dict[str, set[str]] | None = None

    def declared_by(self, directory: str) -> set[str]:
        """Every type and F# module name the project in DIRECTORY compiles, linked inputs included (cached)."""
        if self._declared is None:
            self._declared = {}
            for relative in source_files(self.root):
                if PurePosixPath(relative).suffix not in SOURCE_SUFFIXES or \
                        (relative in self.removed and relative not in self.linked):
                    continue
                owner = self.of(relative)
                if owner is not None:
                    keep, short = declared_names(self.root, relative)
                    self._declared.setdefault(owner["path"], set()).update(keep | short)
        return self._declared.get(directory, set())

    def of(self, path: str) -> dict | None:
        if path in self.linked:
            return self.by_path.get(self.linked[path])
        if not (self.root / path).exists():
            if self.patterns is None:
                self.patterns = link_patterns(self.root)
            for pattern, directory in self.patterns:
                if pattern.match(path):
                    return self.by_path.get(directory)
        return owning_project(path, self.projects)


def dependents(graph: dict[str, set[str]], start: str) -> set[str]:
    """Projects that reference START directly or transitively (START excluded)."""
    reverse: dict[str, set[str]] = {}
    for project, references in graph.items():
        for reference in references:
            reverse.setdefault(reference, set()).add(project)
    seen: set[str] = set()
    pending = [start]
    while pending:
        for parent in reverse.get(pending.pop(), set()):
            if parent not in seen and parent != start:
                seen.add(parent)
                pending.append(parent)
    return seen


def source_files(root: Path) -> list[str]:
    found: list[str] = []
    src = root / "src"
    for directory, children, files in os.walk(src, followlinks=False):
        children[:] = sorted(child for child in children if child not in SKIP_PARTS and not child.startswith("."))
        base = Path(directory)
        for name in files:
            if Path(name).suffix in CONSUMER_SUFFIXES and not name.endswith(".d.ts"):
                found.append((base / name).relative_to(root).as_posix())
    return sorted(found)


def _read(root: Path, relative: str) -> str:
    path = root / relative
    try:
        if path.stat().st_size > MAX_SOURCE_BYTES:
            return ""
        return path.read_text(encoding="utf-8", errors="replace")
    except OSError:
        return ""


def find_consumers(root: Path, names: set[str], exclude: set[str]) -> dict[str, list[str]]:
    """{name: [src files outside EXCLUDE that name it as a whole word]}."""
    hits: dict[str, list[str]] = {name: [] for name in names}
    if not names:
        return hits
    pattern = re.compile(r"(?<![\w$])(" + "|".join(re.escape(n) for n in sorted(names, key=len, reverse=True)) +
                         r")(?![\w$])")
    for relative in source_files(root):
        if relative in exclude:
            continue
        found = set(pattern.findall(_read(root, relative)))
        for name in found:
            hits[name].append(relative)
    return hits


def parity_pairs(root: Path) -> dict[str, list[dict]]:
    try:
        data = json.loads((root / PARITY_REGISTRY).read_text(encoding="utf-8"))
    except (OSError, ValueError):
        return {}
    pairs: dict[str, list[dict]] = {}
    for status, key in (("enforced", "pairs"), ("known divergence", "known_divergences")):
        for item in data.get(key, []) or []:
            record = item.get("csharp_record")
            if record:
                pairs.setdefault(record, []).append({"status": status, "typescript": item.get("typescript_file"),
                                                     "typescriptType": item.get("typescript_interface")})
    return pairs


# ---------------------------------------------------------------------------
# Change model
# ---------------------------------------------------------------------------


def _git(root: Path, *arguments: str) -> subprocess.CompletedProcess:
    return subprocess.run(["git", *arguments], cwd=root, capture_output=True, text=True, encoding="utf-8",
                          errors="replace", check=False)


def _reference(root: Path, base: str | None) -> str | None:
    """Commit the change is compared with: the merge base with BASE, else HEAD; None without a commit."""
    reference = "HEAD"
    if base is not None:
        merge_base = _git(root, "merge-base", "HEAD", base)
        if merge_base.returncode != 0:
            raise ImpactError(f"cannot resolve base {base!r}: {merge_base.stderr.strip()}")
        reference = merge_base.stdout.strip()
    return reference if _git(root, "rev-parse", "--verify", "-q", f"{reference}^{{commit}}").returncode == 0 else None


def listed_patterns(root: Path, reference: str) -> list[tuple[re.Pattern, str]]:
    """Like `link_patterns`, for files linked through an imported @(Item) list as it was at REFERENCE.

    A listed file is taken off its list when it is deleted, so today's list no longer names its owner."""
    patterns: list[tuple[re.Pattern, str]] = []
    item_reference = _first_ring()._ITEM_REFERENCE
    for project in sorted([*(root / "src").glob("*/*.csproj"), *(root / "src").glob("*/*.fsproj")]):
        try:
            elements = [(element.tag.split("}")[-1], element) for element in ET.parse(project).iter()]
        except (ET.ParseError, OSError):
            continue
        wanted = {match.group(1) for tag, element in elements if tag == "Compile"
                  if (match := item_reference.match((element.get("Include") or "").strip()))}
        for tag, element in elements if wanted else ():
            if tag != "Import":
                continue
            target = (project.parent / (element.get("Project") or "").replace("\\", "/")).resolve()
            if not target.is_relative_to(root.resolve()):
                continue
            listing = target.relative_to(root.resolve())
            shown = _git(root, "show", f"{reference}:{listing.as_posix()}")
            try:
                entries = ET.fromstring(shown.stdout).iter() if shown.returncode == 0 else ()
            except ET.ParseError:
                continue
            for entry in entries:
                include = (entry.get("Include") or "").replace("\\", "/")
                include = include.removeprefix("$(MSBuildThisFileDirectory)")
                if entry.tag.split("}")[-1] in wanted and include and "$(" not in include and not include.startswith(".."):
                    patterns.append((_glob_regex(f"{listing.parent.as_posix()}/{include}"),
                                     project.parent.relative_to(root).as_posix()))
    return patterns


def removed_types(root: Path, paths: list[str], base: str | None) -> dict[str, list[str]]:
    """{changed src/ source: types its diff stops declaring} (the diff parser is shared with `pr-overlap`).

    Per file, so each removed name keeps the project it was removed from. The caller drops names that
    project still declares; a same-named type elsewhere, even one edited in the same change, does not count."""
    sources = [path for path in paths if PurePosixPath(path).suffix in SOURCE_SUFFIXES and path.startswith("src/")]
    if not sources:
        return {}
    reference = _reference(root, base)
    if reference is None:
        return {}
    removed: dict[str, list[str]] = {}
    overlap = _overlap()
    for source in sources:
        diff = _git(root, "diff", "--no-color", "--no-ext-diff", "-U0", reference, "--", source)
        if diff.returncode == 0 and diff.stdout:
            names = set(overlap.removed_names(diff.stdout)["types"])
            if source.endswith(".fs"):
                # Function-only modules declare no type, yet callers name them (first_ring.declared_names).
                module = _first_ring()._FS_SOURCE_MODULE
                lines = [line for line in diff.stdout.splitlines() if line[:1] in "+-" and line[:3] not in ("+++", "---")]
                gone_modules = {m for line in lines if line[0] == "-" for m in module.findall(line[1:])}
                kept_modules = {m for line in lines if line[0] == "+" for m in module.findall(line[1:])}
                names |= gone_modules - kept_modules
            if source.endswith(".cs"):
                lines = [line for line in diff.stdout.splitlines() if line[:1] in "+-" and line[:3] not in ("+++", "---")]
                gone_delegates = {d for line in lines if line[0] == "-" for d in _DELEGATE_CS.findall(line[1:])}
                kept_delegates = {d for line in lines if line[0] == "+" for d in _DELEGATE_CS.findall(line[1:])}
                names |= gone_delegates - kept_delegates
            if names:
                removed[source] = sorted(names)
    return removed


def still_declared_in(root: Path, names: list[str], directories: list[str], ownership: "Ownership") -> set[str]:
    """Names some compilation input of the projects in DIRECTORIES still declares.

    A moved declaration or a surviving partial is not a removal. Inputs are the files those projects
    compile, linked files included (Meridian.Storage.Accounting compiles src/Meridian.Storage/Ledger/**).
    A same-named type in an unrelated project does not stand in for the removed one, so `pr-overlap`'s
    repository-wide check is too generous here."""
    if not names or not directories:
        return set()
    return set(names) & set().union(*(ownership.declared_by(directory) for directory in directories))


def analyse(root: Path, paths: list[str], *, base: str | None = None, max_files: int = DEFAULT_MAX_FILES,
            broad_files: int = DEFAULT_BROAD_FILES, from_git: bool = False,
            explicit_files: list[str] | None = None) -> dict:
    """Impact of PATHS. FROM_GIT and EXPLICIT_FILES (the --file values) only shape the printed next commands."""
    if max_files < 1 or broad_files < 1:
        raise ValueError("--max-files and --broad-files must be positive")
    projects, titles, skills, warnings = load_navigation(root)
    graph = project_graph(root)
    ownership = Ownership(root, projects, graph)
    removed_by_file = removed_types(root, paths, base)
    if any(path.startswith("src/") and not (root / path).exists() for path in paths):
        reference = _reference(root, base)
        ownership.patterns = link_patterns(root) + (listed_patterns(root, reference) if reference else [])

    changed: list[dict] = []
    names: set[str] = {name for found in removed_by_file.values() for name in found}
    short: set[str] = set()
    changed_sources = [path for path in paths if PurePosixPath(path).suffix in SOURCE_SUFFIXES
                       and path.startswith("src/")]
    for path in changed_sources:
        owner = ownership.of(path)
        keep, too_short = declared_names(root, path)
        names |= keep
        short |= too_short
        changed.append({"path": path, "project": owner["name"] if owner else None,
                        "projectPath": owner["path"] if owner else None,
                        "subsystem": owner["subsystem"] if owner else UNCATALOGUED,
                        "declares": sorted(keep), "exists": (root / path).is_file()})
    other = [path for path in paths if path not in changed_sources]
    if other and not changed_sources:
        warnings.append("No changed C#/F# file under src/; impact covers source types only "
                        "(use `recommend-validation` for docs, scripts, SQL and browser-only changes).")
    owner_directories = sorted({item["projectPath"] for item in changed if item["projectPath"]})
    project_of = {item["path"]: item["projectPath"] for item in changed}
    # {removed name: projects it was removed from}; a name another file in the change still declares moved.
    removed_from: dict[str, set[str]] = {}
    for path, found in removed_by_file.items():
        for name in found:
            if project_of.get(path):
                removed_from.setdefault(name, set()).add(project_of[path])
    moved = {name for name in removed_from
             if any(name in item["declares"] and item["projectPath"] in removed_from[name] for item in changed)}
    gone = sorted(name for name, owners in removed_from.items()
                  if name not in short and name not in moved
                  and name not in still_declared_in(root, [name], sorted(owners), ownership))

    hits = find_consumers(root, names, set(changed_sources))
    declaring: dict[str, set[str]] = {}
    for item in changed:
        for name in item["declares"]:
            declaring.setdefault(name, set()).add(item["projectPath"] or "")
    for name in gone:
        declaring.setdefault(name, set())
    # Removed from a changed file but still declared elsewhere in its project (a surviving partial):
    # the type lives on in that project, so keep its owner for same-project and reference filtering.
    for name, owners in removed_from.items():
        if name not in gone:
            declaring.setdefault(name, set()).update(owners)

    reach_by_owner = {owner: dependents(graph, owner) | {owner} for owner in owner_directories}
    ring: set[str] = set().union(*reach_by_owner.values()) - set(owner_directories) if owner_directories else set()
    compile_ring: dict[str, list[str]] = {}
    for directory in sorted(ring):
        owner = ownership.by_path.get(directory)
        subsystem = owner["subsystem"] if owner else UNCATALOGUED
        compile_ring.setdefault(subsystem, []).append(PurePosixPath(directory).name)

    pairs = parity_pairs(root)
    types: list[dict] = []
    subsystem_files: dict[str, set[str]] = {}
    subsystem_projects: dict[str, set[str]] = {}
    for name in sorted(names):
        files = hits.get(name, [])
        removed_name = name in gone
        own = {p for p in declaring.get(name, set()) if p}
        # Same-project uses of a removed type break too; for a kept type they are the project's own business.
        outside = files if removed_name else [f for f in files if (ownership.of(f) or {}).get("path") not in own]
        # A .NET project that cannot see the declaring project names a different type of the same name.
        seen_from = removed_from.get(name, set()) if removed_name else own
        reach = set().union(*(reach_by_owner.get(p, {p}) for p in seen_from)) if seen_from else set()
        by_project: dict[str, list[str]] = {}
        name_only: dict[str, list[str]] = {}
        for file in outside:
            if file in ownership.removed and file not in ownership.linked:
                continue  # removed from its project's compilation and linked nowhere: not compiled at all
            owner = ownership.of(file)
            key = owner["name"] if owner else "(other)"
            dotnet = owner is not None and owner["path"] in graph
            if reach and dotnet and owner["path"] not in reach:
                name_only.setdefault(key, []).append(file)
                continue
            by_project.setdefault(key, []).append(file)
            subsystem = owner["subsystem"] if owner else UNCATALOGUED
            subsystem_files.setdefault(subsystem, set()).add(file)
            subsystem_projects.setdefault(subsystem, set()).add(key)
        consumers = [f for found in by_project.values() for f in found]
        types.append({
            "name": name,
            "removed": removed_name,
            "broad": len(consumers) > broad_files,
            "sameProjectFiles": len(files) - len(outside),
            "consumers": {project: sorted(found) for project, found in sorted(by_project.items())},
            "nameOnly": {project: sorted(found) for project, found in sorted(name_only.items())},
            "wpf": sorted(f for f in consumers if f.startswith("src/Meridian.Wpf/")),
            "browser": sorted(f for f in consumers if f.startswith("src/Meridian.Ui/dashboard/")),
            "parity": pairs.get(name, []),
        })

    owning_subsystems = {item["subsystem"] for item in changed}
    reached = owning_subsystems | set(subsystem_files)
    lanes = []
    for subsystem in sorted(reached):
        lanes.append({
            "subsystem": subsystem,
            "title": titles.get(subsystem, subsystem),
            "owning": subsystem in owning_subsystems,
            "consumerFiles": len(subsystem_files.get(subsystem, set())),
            "projects": sorted(subsystem_projects.get(subsystem, set())),
            "skills": skills.get(subsystem, []),
            "financial": FINANCIAL_SUBSYSTEMS.get(subsystem),
        })

    hints: list[str] = []
    financial = [lane for lane in lanes if lane["financial"] and (lane["owning"] or lane["consumerFiles"])]
    for lane in financial:
        where = "owns the change" if lane["owning"] else f"{lane['consumerFiles']} consumer file(s)"
        hints.append(f"Level 2 row \"{lane['financial']}\": {lane['title']} ({where}).")
    consumer_subsystems = {lane["subsystem"] for lane in lanes if lane["consumerFiles"]} - {UNCATALOGUED}
    if any(item["project"] in CONTRACT_PROJECTS for item in changed) and consumer_subsystems:
        hints.append(f"Level 2 row \"shared domain contracts\": contracts consumed by "
                     f"{len(consumer_subsystems)} subsystem(s).")
    if gone and any(any(t["consumers"].values()) for t in types if t["removed"]):
        hints.append("Rule 13: the change removes names still used here; merge current main, rerun "
                     "`buildctl pr-overlap` for open-PR uses, and get a green run immediately before merging.")
    if any(t["wpf"] for t in types):
        hints.append("WPF consumers: compile with `--full-wpf-build` and run tests/Meridian.Wpf.Tests on Windows; "
                     "a Linux build compiles a stub and proves nothing about WPF.")
    if any(t["browser"] or t["parity"] for t in types):
        hints.append(f"Browser consumers or a registered TypeScript mirror: run `{PARITY_CHECK}` and the "
                     "dashboard tests that import the mirror.")

    explicit = [arg for path in (explicit_files if explicit_files is not None else paths) for arg in ("--changed-file", path)]
    if base is not None:
        selector = gated = [*explicit, "--base", base]
    elif from_git:
        # gated-tests has no --from-git; --base HEAD is "local changes only" there.
        selector, gated = [*explicit, "--from-git"], [*explicit, "--base", "HEAD"]
    else:
        selector = gated = explicit
    buildctl = ["python3", "build/python/cli/buildctl.py"]
    next_steps = [
        shlex.join([*buildctl, "first-ring", *selector, "--explain"]),
        shlex.join([*buildctl, "recommend-validation", *selector]),
        shlex.join([*buildctl, "gated-tests", *gated]),
    ]
    return {
        "policy": POLICY,
        "base": base,
        "paths": paths,
        "changed": changed,
        "ignoredShortNames": sorted(short),
        "types": types,
        "compileRing": compile_ring,
        "lanes": lanes,
        "reviewHints": hints,
        "next": next_steps,
        "warnings": warnings,
    }


# ---------------------------------------------------------------------------
# Rendering
# ---------------------------------------------------------------------------


def _limit(items: list[str], count: int, verbose: bool) -> tuple[list[str], int]:
    return (items, 0) if verbose or len(items) <= count else (items[:count], len(items) - count)


def render(result: dict, *, max_files: int = DEFAULT_MAX_FILES, verbose: bool = False) -> list[str]:
    lines = [result["policy"], ""]
    if not result["changed"] and not any(t["removed"] for t in result["types"]):
        lines.append("No changed C#/F# source under src/.")
    for item in result["changed"]:
        state = "" if item["exists"] else " (deleted)"
        lines.append(f"Changed {item['path']}{state}")
        lines.append(f"  project:   {item['project'] or '(none)'}  [{item['subsystem']}]")
        lines.append(f"  declares:  {', '.join(item['declares']) or '(no searchable type names)'}")
    if result["ignoredShortNames"]:
        lines.append(f"  not searched (shorter than 8 characters): {', '.join(result['ignoredShortNames'])}")

    removed = [t for t in result["types"] if t["removed"]]
    if removed:
        lines += ["", "Removed or renamed types (no longer declared in the owning project):"]
        for item in removed:
            total = sum(len(v) for v in item["consumers"].values())
            state = f"still named by {total} file(s) — a break unless updated in this change" if total \
                else "no remaining references"
            lines.append(f"  {item['name']}: {state}")
            for project, files in item["consumers"].items():
                shown, more = _limit(files, max_files, verbose)
                lines.append(f"    {project}: " + ", ".join(shown) + (f" (+{more} more)" if more else ""))

    lines += ["", "Consumers outside the declaring project:"]
    shown_any = False
    for item in result["types"]:
        if item["removed"]:
            continue
        total = sum(len(v) for v in item["consumers"].values())
        if not total and not item["parity"] and not item["nameOnly"]:
            continue
        shown_any = True
        tag = " (broad: shared vocabulary type)" if item["broad"] else ""
        lines.append(f"  {item['name']}: {total} file(s) in {len(item['consumers'])} project(s){tag}")
        for project, files in item["consumers"].items():
            if item["broad"] and not verbose:
                lines.append(f"    {project}: {len(files)} file(s)")
                continue
            shown, more = _limit(files, max_files, verbose)
            lines.append(f"    {project}: " + ", ".join(shown) + (f" (+{more} more)" if more else ""))
        if item["nameOnly"]:
            count = sum(len(v) for v in item["nameOnly"].values())
            lines.append(f"    same name, no project reference (likely a different type): {count} file(s) in "
                         + ", ".join(item["nameOnly"]))
        for pair in item["parity"]:
            lines.append(f"    TypeScript mirror ({pair['status']}): {pair['typescript']} "
                         f"{pair.get('typescriptType') or ''}".rstrip())
    if not shown_any:
        lines.append("  none found by name")

    if result["compileRing"]:
        total = sum(len(v) for v in result["compileRing"].values())
        lines += ["", f"Compile ring: {total} src project(s) reference the changed project(s) transitively"]
        for subsystem, names in sorted(result["compileRing"].items()):
            shown, more = _limit(sorted(names), 8, verbose)
            lines.append(f"  [{subsystem}] " + ", ".join(shown) + (f" (+{more} more)" if more else ""))

    if result["lanes"]:
        lines += ["", "Review lanes reached:"]
        for lane in result["lanes"]:
            role = "owner" if lane["owning"] else f"{lane['consumerFiles']} consumer file(s)"
            skills = f"  skill: {', '.join(lane['skills'])}" if lane["skills"] else ""
            money = "  [financial]" if lane["financial"] else ""
            lines.append(f"  {lane['title']} ({lane['subsystem']}): {role}{money}{skills}")
    if result["reviewHints"]:
        lines += ["", "Review hints (advice from docs/ai/solo-developer-workflow.md; you set the tier):"]
        lines += [f"  - {hint}" for hint in result["reviewHints"]]
    lines += ["", "Next:"] + [f"  {command}" for command in result["next"]]
    lines += ["Warning: " + warning for warning in result["warnings"]]
    return lines


def render_history(root: Path, paths: list[str]) -> list[str]:
    lines: list[str] = []
    for path in paths[:5]:
        log = _git(root, "log", "--oneline", "-5", "--", path)
        if log.returncode == 0 and log.stdout.strip():
            lines.append(f"Recent commits touching {path}:")
            lines += [f"  {line}" for line in log.stdout.strip().splitlines()]
    return lines


# ---------------------------------------------------------------------------
# CLI
# ---------------------------------------------------------------------------


def add_parser(subparsers: argparse._SubParsersAction) -> None:
    parser = subparsers.add_parser(
        "impact", help="Source consumers, compile ring and review lanes reached by a change (read-only heuristic)")
    parser.add_argument("--file", "--changed-file", dest="files", action="append", default=[],
                        help="Repository-relative changed path (repeatable)")
    parser.add_argument("--from-git", action="store_true", help="Include staged, unstaged and untracked changes")
    parser.add_argument("--base", help="Include committed changes since the merge base with REF, plus local changes")
    parser.add_argument("--max-files", type=int, default=DEFAULT_MAX_FILES,
                        help=f"Files listed per project before summarising (default {DEFAULT_MAX_FILES})")
    parser.add_argument("--broad-files", type=int, default=DEFAULT_BROAD_FILES,
                        help=f"Summarise names referenced by more files than this (default {DEFAULT_BROAD_FILES})")
    parser.add_argument("--verbose", action="store_true", help="List every consumer file")
    parser.add_argument("--history", action="store_true", help="Also show recent commits for each changed path")
    parser.add_argument("--json", action="store_true", help="Emit structured JSON")


def cmd_impact(args: argparse.Namespace, repo_root: Path) -> int:
    try:
        plan = _plan()
        explicit = [plan.normalize_path(repo_root, value) for value in args.files]
        from_git = args.from_git or (args.base is None and not explicit)
        paths = list(explicit)
        if from_git or args.base is not None:
            paths.extend(plan.collect_changed_paths(repo_root, args.base))
        paths = sorted(set(paths))
        result = analyse(repo_root, paths, base=args.base, max_files=args.max_files, broad_files=args.broad_files,
                         from_git=from_git and args.base is None, explicit_files=explicit)
    except (ImpactError, OSError, ValueError, UnicodeError, subprocess.SubprocessError) as exc:
        print(f"impact: {exc}", file=sys.stderr)
        return 2
    if args.json:
        print(json.dumps(result, indent=2))
        return 0
    lines = render(result, max_files=args.max_files, verbose=args.verbose)
    if args.history:
        lines += [""] + render_history(repo_root, paths)
    print("\n".join(lines))
    return 0
